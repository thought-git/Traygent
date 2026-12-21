use dock_protocol::{
    MAX_HOOK_STDIN_BYTES, MAX_JSON_DEPTH, MAX_SUMMARY_BYTES, NormalizedTool, QuestionItem,
    ToolCategory, validate_json_depth,
};
use serde_json::Value;

use crate::AdapterError;

pub fn parse_bounded_json(input: &[u8]) -> Result<Value, AdapterError> {
    if input.len() > MAX_HOOK_STDIN_BYTES {
        return Err(AdapterError::InputTooLarge);
    }
    let text = std::str::from_utf8(input).map_err(|_| AdapterError::InvalidUtf8)?;
    validate_json_depth(text.as_bytes(), MAX_JSON_DEPTH).map_err(|_| AdapterError::JsonTooDeep)?;
    serde_json::from_str(text).map_err(|_| AdapterError::InvalidJson)
}

pub fn project_label_from_path(path: &str) -> Option<String> {
    let trimmed = path.trim().trim_end_matches(['\\', '/']);
    if trimmed.is_empty() {
        return None;
    }
    let base = trimmed.rsplit(['\\', '/']).next().unwrap_or(trimmed).trim();
    if base.is_empty() {
        None
    } else {
        Some(truncate_safe(base, 80))
    }
}

pub fn classify_tool_name(name: &str) -> (ToolCategory, bool) {
    let lower = name.trim().to_ascii_lowercase();
    let is_mcp =
        lower.starts_with("mcp_") || lower.starts_with("mcp:") || lower.contains("call_mcp_tool");
    if is_mcp {
        return (ToolCategory::Mcp, true);
    }

    match lower.as_str() {
        "read_file" | "view_file" | "view_file_outline" | "view_code_item" | "list_dir"
        | "read" | "ls" | "cat" | "file_read" => (ToolCategory::Read, false),
        "grep_search" | "find_by_name" | "search" | "glob" | "grep" | "ripgrep" | "search_web" => {
            (ToolCategory::Search, false)
        }
        "run_command" | "shell" | "bash" | "exec" | "exec_command" | "powershell" | "pwsh"
        | "terminal" | "command" => (ToolCategory::Command, false),
        "edit_file"
        | "write_file"
        | "write_to_file"
        | "replace_file_content"
        | "multi_replace_file_content"
        | "apply_patch"
        | "patch"
        | "write"
        | "edit" => (ToolCategory::FileWrite, false),
        "delete_file" | "remove_file" | "rm" => (ToolCategory::FileDelete, false),
        "ask_question"
        | "ask_user"
        | "ask_user_question"
        | "askuserquestion"
        | "ask_custom_permission"
        | "request_user_input"
        | "request_user_input_async" => (ToolCategory::Question, false),
        _ => (ToolCategory::Unknown, false),
    }
}

/// Extract whitelisted tool metadata from arbitrary args JSON without copying raw secrets.
pub fn extract_tool(name: &str, args: Option<&Value>) -> NormalizedTool {
    let (category, is_mcp) = classify_tool_name(name);
    let mut oversized = false;
    let mut args_valid = true;

    let Some(args_val) = args else {
        return NormalizedTool {
            name: truncate_safe(name, 128),
            category,
            command: None,
            target_paths: Vec::new(),
            questions: Vec::new(),
            summary: Some(truncate_safe(name, 128)),
            is_mcp,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        };
    };

    let Some(obj) = args_val.as_object() else {
        args_valid = false;
        return NormalizedTool {
            name: truncate_safe(name, 128),
            category,
            command: None,
            target_paths: Vec::new(),
            questions: Vec::new(),
            summary: None,
            is_mcp,
            bypass_sandbox: false,
            oversized: false,
            args_valid,
        };
    };

    let command = pick_first_string(
        obj,
        &["CommandLine", "command", "cmd", "script", "shell_command"],
    )
    .map(|raw| {
        if raw.len() > MAX_SUMMARY_BYTES {
            oversized = true;
            redact_secrets(&truncate_safe(raw, MAX_SUMMARY_BYTES))
        } else {
            redact_secrets(raw)
        }
    });

    let mut target_paths = Vec::new();
    for key in [
        "Path",
        "path",
        "TargetFile",
        "file_path",
        "filePath",
        "AbsolutePath",
        "DirectoryPath",
        "SearchPath",
        "cwd",
        "Cwd",
    ] {
        if let Some(s) = obj.get(key).and_then(Value::as_str) {
            if s.len() > 2048 {
                oversized = true;
            }
            target_paths.push(truncate_safe(s, 512));
        }
    }
    if let Some(arr) = obj.get("paths").and_then(Value::as_array) {
        if arr.len() > 64 {
            oversized = true;
        }
        for item in arr.iter().take(32) {
            if let Some(s) = item.as_str() {
                target_paths.push(truncate_safe(s, 512));
            }
        }
    }

    // Detect unusually large content/edits that cannot be safely reviewed in a truncated summary.
    for key in ["Content", "content", "Replacement", "patch", "diff"] {
        if let Some(s) = obj.get(key).and_then(Value::as_str)
            && s.len() > 64 * 1024
        {
            oversized = true;
        }
    }

    let bypass_sandbox = obj
        .get("BypassSandbox")
        .or_else(|| obj.get("bypassSandbox"))
        .or_else(|| obj.get("bypass_sandbox"))
        .and_then(Value::as_bool)
        .unwrap_or(false);

    let questions = if category == ToolCategory::Question {
        extract_questions(obj)
    } else {
        Vec::new()
    };

    let summary = if let Some(cmd) = &command {
        Some(truncate_safe(cmd, 512))
    } else if let Some(first_q) = questions.first() {
        Some(truncate_safe(&first_q.question, 512))
    } else if !target_paths.is_empty() {
        Some(truncate_safe(&target_paths.join(", "), 512))
    } else if let Some(q) = pick_first_string(obj, &["question", "Prompt", "prompt", "Query"]) {
        Some(redact_secrets(&truncate_safe(q, 512)))
    } else {
        Some(truncate_safe(name, 128))
    };

    NormalizedTool {
        name: truncate_safe(name, 128),
        category,
        command,
        target_paths,
        questions,
        summary,
        is_mcp,
        bypass_sandbox,
        oversized,
        args_valid,
    }
}

fn extract_questions(obj: &serde_json::Map<String, Value>) -> Vec<QuestionItem> {
    let mut out = Vec::new();
    let parsed_str_arr: Option<Value> = obj
        .get("questions")
        .or_else(|| obj.get("Questions"))
        .and_then(|v| match v {
            Value::Array(_) => None,
            Value::String(s) => serde_json::from_str::<Value>(s).ok(),
            _ => None,
        });

    let arr = obj
        .get("questions")
        .or_else(|| obj.get("Questions"))
        .and_then(Value::as_array)
        .or_else(|| parsed_str_arr.as_ref().and_then(Value::as_array));

    if let Some(items) = arr {
        for item in items.iter().take(8) {
            if let Some(qobj) = item.as_object() {
                let qtext = pick_first_string(qobj, &["question", "Question", "prompt", "title"])
                    .unwrap_or_default()
                    .trim();
                if qtext.is_empty() {
                    continue;
                }
                let is_multi_select = qobj
                    .get("is_multi_select")
                    .or_else(|| qobj.get("isMultiSelect"))
                    .or_else(|| qobj.get("multi_select"))
                    .or_else(|| qobj.get("multiSelect"))
                    .and_then(Value::as_bool)
                    .unwrap_or(false);
                let mut options = Vec::new();
                if let Some(opt_arr) = qobj
                    .get("options")
                    .or_else(|| qobj.get("Options"))
                    .and_then(Value::as_array)
                {
                    for opt in opt_arr.iter().take(12) {
                        let opt_str = opt.as_str().or_else(|| {
                            opt.as_object().and_then(|o| {
                                pick_first_string(o, &["label", "text", "value", "title"])
                            })
                        });
                        if let Some(s) = opt_str {
                            let trimmed = s.trim();
                            if !trimmed.is_empty() {
                                options.push(redact_secrets(&truncate_safe(trimmed, 256)));
                            }
                        }
                    }
                }
                out.push(QuestionItem {
                    question: redact_secrets(&truncate_safe(qtext, 512)),
                    options,
                    is_multi_select,
                });
            }
        }
    }

    if out.is_empty()
        && let Some(qtext) = pick_first_string(obj, &["question", "Question", "prompt", "Prompt"])
    {
        let trimmed = qtext.trim();
        if !trimmed.is_empty() {
            let mut options = Vec::new();
            if let Some(opt_arr) = obj
                .get("options")
                .or_else(|| obj.get("Options"))
                .and_then(Value::as_array)
            {
                for opt in opt_arr.iter().take(12) {
                    if let Some(s) = opt.as_str().map(str::trim).filter(|s| !s.is_empty()) {
                        options.push(redact_secrets(&truncate_safe(s, 256)));
                    }
                }
            }
            out.push(QuestionItem {
                question: redact_secrets(&truncate_safe(trimmed, 512)),
                options,
                is_multi_select: false,
            });
        }
    }

    out
}

fn pick_first_string<'a>(
    obj: &'a serde_json::Map<String, Value>,
    keys: &[&str],
) -> Option<&'a str> {
    for k in keys {
        if let Some(s) = obj.get(*k).and_then(Value::as_str) {
            return Some(s);
        }
    }
    None
}

pub fn truncate_safe(s: &str, max_bytes: usize) -> String {
    if s.len() <= max_bytes {
        return s.to_string();
    }
    let mut end = max_bytes;
    while end > 0 && !s.is_char_boundary(end) {
        end -= 1;
    }
    s[..end].to_string()
}

/// Redact common token/password patterns before placing strings in display summaries.
pub fn redact_secrets(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for part in input.split_inclusive(char::is_whitespace) {
        let trimmed = part.trim_end();
        let trailing = &part[trimmed.len()..];
        let lower = trimmed.to_ascii_lowercase();

        if lower.starts_with("sk-")
            || lower.starts_with("ghp_")
            || lower.starts_with("gho_")
            || lower.starts_with("akia")
        {
            out.push_str("[REDACTED]");
            out.push_str(trailing);
            continue;
        }

        if let Some((k, _v)) = trimmed.split_once('=') {
            let kl = k.to_ascii_lowercase();
            if kl.contains("token")
                || kl.contains("secret")
                || kl.contains("password")
                || kl.contains("passwd")
                || kl.contains("api_key")
                || kl.contains("apikey")
            {
                out.push_str(k);
                out.push_str("=[REDACTED]");
                out.push_str(trailing);
                continue;
            }
        }

        out.push_str(part);
    }
    out
}
