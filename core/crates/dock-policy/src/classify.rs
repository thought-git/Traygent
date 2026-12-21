use dock_protocol::{NormalizedEvent, RiskCode, RiskInfo, RiskLevel, ToolCategory};

pub fn classify_risk(event: &NormalizedEvent) -> RiskInfo {
    let Some(tool) = &event.tool else {
        return RiskInfo {
            level: RiskLevel::Low,
            codes: Vec::new(),
            requires_review: false,
        };
    };

    let mut codes = Vec::new();
    let mut hard_deny = false;

    if !tool.args_valid {
        codes.push(RiskCode::MalformedArgs);
    }
    if tool.oversized {
        codes.push(RiskCode::OversizedPayload);
    }
    if tool.is_mcp {
        codes.push(RiskCode::UnknownMcpTool);
    }
    if tool.category == ToolCategory::FileDelete {
        codes.push(RiskCode::DestructiveOperation);
    }

    if let Some(cmd) = &tool.command {
        let lower = cmd.to_ascii_lowercase();
        if is_hard_denied_command(&lower) {
            hard_deny = true;
            codes.push(RiskCode::HardDeniedCommand);
            codes.push(RiskCode::DestructiveOperation);
        } else if is_destructive_command(&lower) {
            codes.push(RiskCode::DestructiveOperation);
        }
        if contains_sensitive_token(&lower) {
            codes.push(RiskCode::SensitivePath);
        }
    }

    let workspace_norm = event
        .workspace_root
        .as_deref()
        .or(event.cwd.as_deref())
        .map(normalize_path_for_prefix);

    for p in &tool.target_paths {
        if is_unc_path(p) {
            push_unique(&mut codes, RiskCode::UncNetworkPath);
        }
        if contains_sensitive_token(&p.to_ascii_lowercase()) {
            push_unique(&mut codes, RiskCode::SensitivePath);
        }
        if let Some(ws) = &workspace_norm
            && is_outside_workspace(p, ws)
        {
            push_unique(&mut codes, RiskCode::OutsideWorkspace);
        }
    }

    if hard_deny {
        return RiskInfo {
            level: RiskLevel::HardDeny,
            codes,
            requires_review: true,
        };
    }

    let is_high = codes.iter().any(|c| {
        matches!(
            c,
            RiskCode::DestructiveOperation
                | RiskCode::OutsideWorkspace
                | RiskCode::SensitivePath
                | RiskCode::UncNetworkPath
                | RiskCode::OversizedPayload
                | RiskCode::MalformedArgs
        )
    });

    if is_high {
        return RiskInfo {
            level: RiskLevel::High,
            codes,
            requires_review: true,
        };
    }

    if matches!(tool.category, ToolCategory::Read | ToolCategory::Search)
        && !tool.is_mcp
        && tool.args_valid
        && !tool.oversized
    {
        return RiskInfo {
            level: RiskLevel::Low,
            codes,
            requires_review: false,
        };
    }

    RiskInfo {
        level: RiskLevel::Normal,
        codes,
        requires_review: false,
    }
}

fn push_unique(list: &mut Vec<RiskCode>, code: RiskCode) {
    if !list.contains(&code) {
        list.push(code);
    }
}

fn is_hard_denied_command(lower: &str) -> bool {
    let trimmed = lower.trim();
    trimmed.contains("rm -rf / ")
        || trimmed.ends_with("rm -rf /")
        || trimmed.contains("rm -rf /*")
        || trimmed.contains("rm -fr /")
        || trimmed.contains("format c:")
        || trimmed.contains("diskpart")
        || trimmed.contains("del /s /q c:\\")
        || trimmed.contains("rd /s /q c:\\")
}

fn is_destructive_command(lower: &str) -> bool {
    let patterns = [
        "rm -rf",
        "rm -fr",
        "rm -r ",
        "rmdir /s",
        "rd /s",
        "del /s",
        "del /f",
        "erase /s",
        "git push --force",
        "git push -f",
        "git reset --hard",
        "git clean -fd",
        "git clean -xfd",
        "drop table",
        "drop database",
        "truncate table",
        "reg delete",
        "bcdedit",
        "cipher /w",
    ];
    if patterns.iter().any(|p| lower.contains(p)) {
        return true;
    }
    lower.contains("remove-item") && (lower.contains("-recurse") || lower.contains("-force"))
}

fn contains_sensitive_token(lower: &str) -> bool {
    let normalized = lower.replace('/', "\\");
    let patterns = [
        "\\.ssh\\",
        "\\.aws\\",
        "\\.gnupg\\",
        "id_rsa",
        "id_ed25519",
        "auth.json",
        "\\.env",
        "credentials",
        "secrets",
        "\\windows\\system32",
        "\\etc\\shadow",
        "\\etc\\passwd",
    ];
    patterns.iter().any(|p| normalized.contains(p))
}

fn is_unc_path(path: &str) -> bool {
    let trimmed = path.trim();
    trimmed.starts_with("\\\\") || trimmed.starts_with("//")
}

fn normalize_path_for_prefix(path: &str) -> String {
    let mut s = path.trim().replace('/', "\\").to_ascii_lowercase();
    while s.ends_with('\\') && s.len() > 3 {
        s.pop();
    }
    s
}

fn is_outside_workspace(path: &str, workspace_norm: &str) -> bool {
    let raw = path.trim();
    if raw.is_empty() {
        return false;
    }
    if is_unc_path(raw) {
        return true;
    }
    let replaced = raw.replace('/', "\\");
    // Explicit parent traversal segments are treated conservatively as outside workspace.
    if replaced.split('\\').any(|seg| seg == "..") {
        return true;
    }

    let is_abs_windows = replaced.len() >= 3
        && replaced.as_bytes()[0].is_ascii_alphabetic()
        && replaced.as_bytes()[1] == b':'
        && replaced.as_bytes()[2] == b'\\';
    let is_abs_unix = raw.starts_with('/');

    if !is_abs_windows && !is_abs_unix {
        // Relative path without `..` stays inside workspace.
        return false;
    }

    let norm = normalize_path_for_prefix(&replaced);
    if norm == workspace_norm {
        return false;
    }
    let prefix = if workspace_norm.ends_with('\\') {
        workspace_norm.to_string()
    } else {
        format!("{workspace_norm}\\")
    };
    !norm.starts_with(&prefix)
}
