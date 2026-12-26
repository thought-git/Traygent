use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{SystemTime, UNIX_EPOCH};

use dock_protocol::{
    CORE_VERSION, ComponentKind, ComponentManifest, ComponentPointer, PROTOCOL_VERSION,
    RegistryComponentEntry, RegistryIndex, resolve_data_root,
};
use serde::Serialize;

use crate::agents::user_home;
use crate::hooks_config::{
    merge_codex_hooks, remove_codex_hooks, render_antigravity_hooks_json,
    render_antigravity_plugin_json, write_with_backup,
};

#[derive(Debug, Clone, Serialize)]
pub struct ValidationReport {
    pub ok: bool,
    pub kind: Option<ComponentKind>,
    pub id: Option<String>,
    pub version: Option<String>,
    pub display_name: Option<String>,
    pub errors: Vec<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct PackResult {
    pub ok: bool,
    pub kind: ComponentKind,
    pub id: String,
    pub version: String,
    pub output_path: String,
    pub sha256: String,
    pub size_bytes: u64,
}

#[derive(Debug, Clone, Serialize)]
pub struct InstallResult {
    pub ok: bool,
    pub kind: ComponentKind,
    pub id: String,
    pub display_name: String,
    pub active_version: String,
    pub previous_version: Option<String>,
    pub sha256: Option<String>,
    pub install_dir: String,
    pub host_actions: Vec<String>,
    pub post_install_notice: std::collections::HashMap<String, String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct InstalledComponentInfo {
    pub kind: ComponentKind,
    pub id: String,
    pub display_name: String,
    pub active_version: String,
    pub previous_version: Option<String>,
    pub can_rollback: bool,
    pub trust_tier: dock_protocol::TrustTier,
    pub author: String,
    pub sha256: Option<String>,
    pub enabled: bool,
    pub install_dir: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct ActionResult {
    pub ok: bool,
    pub message: String,
    pub host_actions: Vec<String>,
}

/// Pure-Rust FIPS 180-4 SHA-256 (zero external crate dependencies).
pub fn sha256_bytes(data: &[u8]) -> String {
    const K: [u32; 64] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4,
        0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe,
        0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f,
        0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7,
        0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967, 0x27b70a85, 0x2e1b2138, 0x4d2c6dfc,
        0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b,
        0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070, 0x19a4c116,
        0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7,
        0xc67178f2,
    ];

    let mut h: [u32; 8] = [
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab,
        0x5be0cd19,
    ];

    let bit_len = (data.len() as u64).wrapping_mul(8);
    let mut padded = Vec::with_capacity(data.len() + 72);
    padded.extend_from_slice(data);
    padded.push(0x80);
    while (padded.len() % 64) != 56 {
        padded.push(0);
    }
    padded.extend_from_slice(&bit_len.to_be_bytes());

    let mut w = [0u32; 64];
    for chunk in padded.chunks_exact(64) {
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                chunk[i * 4],
                chunk[i * 4 + 1],
                chunk[i * 4 + 2],
                chunk[i * 4 + 3],
            ]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16]
                .wrapping_add(s0)
                .wrapping_add(w[i - 7])
                .wrapping_add(s1);
        }

        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut hh] = h;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ ((!e) & g);
            let temp1 = hh
                .wrapping_add(s1)
                .wrapping_add(ch)
                .wrapping_add(K[i])
                .wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let temp2 = s0.wrapping_add(maj);

            hh = g;
            g = f;
            f = e;
            e = d.wrapping_add(temp1);
            d = c;
            c = b;
            b = a;
            a = temp1.wrapping_add(temp2);
        }

        h[0] = h[0].wrapping_add(a);
        h[1] = h[1].wrapping_add(b);
        h[2] = h[2].wrapping_add(c);
        h[3] = h[3].wrapping_add(d);
        h[4] = h[4].wrapping_add(e);
        h[5] = h[5].wrapping_add(f);
        h[6] = h[6].wrapping_add(g);
        h[7] = h[7].wrapping_add(hh);
    }

    let mut out = String::with_capacity(64);
    for word in h {
        use std::fmt::Write;
        let _ = write!(&mut out, "{word:08x}");
    }
    out
}

pub fn sha256_file(path: &Path) -> std::io::Result<String> {
    let mut f = fs::File::open(path)?;
    let mut buf = Vec::new();
    f.read_to_end(&mut buf)?;
    Ok(sha256_bytes(&buf))
}

fn parse_semver(s: &str) -> Option<(u64, u64, u64)> {
    let clean = s.trim().trim_start_matches('v').split('-').next()?;
    let mut parts = clean.split('.');
    let major = parts.next()?.parse().ok()?;
    let minor = parts.next().unwrap_or("0").parse().ok()?;
    let patch = parts.next().unwrap_or("0").parse().ok()?;
    Some((major, minor, patch))
}

pub fn is_core_version_compatible(min_core: Option<&str>, core_ver: &str) -> Result<(), String> {
    let Some(min_str) = min_core.map(str::trim).filter(|s| !s.is_empty()) else {
        return Ok(());
    };
    let req = parse_semver(min_str)
        .ok_or_else(|| format!("invalid min_core_version '{min_str}'"))?;
    let cur = parse_semver(core_ver)
        .ok_or_else(|| format!("invalid CORE_VERSION '{core_ver}'"))?;
    if cur < req {
        return Err(format!(
            "component requires Traygent Core >= {min_str}, current core is {core_ver}"
        ));
    }
    Ok(())
}

pub fn parse_component_kind(s: &str) -> Option<ComponentKind> {
    match s.trim().to_ascii_lowercase().as_str() {
        "agent-adapter" | "agent_adapter" | "agent" => Some(ComponentKind::AgentAdapter),
        "locale-pack" | "locale_pack" | "locale" => Some(ComponentKind::LocalePack),
        "theme-pack" | "theme_pack" | "theme" => Some(ComponentKind::ThemePack),
        "extension-pack" | "extension_pack" | "extension" => Some(ComponentKind::ExtensionPack),
        _ => None,
    }
}

fn now_unix_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

fn zip_directory(src_dir: &Path, dst_zip: &Path) -> Result<(), String> {
    if let Some(parent) = dst_zip.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("create output dir failed: {e}"))?;
    }
    if dst_zip.exists() {
        fs::remove_file(dst_zip).map_err(|e| format!("remove existing archive failed: {e}"))?;
    }
    let src_str = src_dir.display().to_string().replace('\'', "''");
    let dst_str = dst_zip.display().to_string().replace('\'', "''");
    let script = format!(
        "Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::CreateFromDirectory('{src_str}', '{dst_str}', [System.IO.Compression.CompressionLevel]::Optimal, $false)"
    );
    let out = Command::new("powershell.exe")
        .args(["-NoProfile", "-NonInteractive", "-Command", &script])
        .output()
        .map_err(|e| format!("failed to invoke zip helper: {e}"))?;
    if !out.status.success() {
        return Err(format!(
            "zip pack failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }
    Ok(())
}

fn unzip_archive(src_zip: &Path, dst_dir: &Path) -> Result<(), String> {
    fs::create_dir_all(dst_dir).map_err(|e| format!("create extract dir failed: {e}"))?;
    let src_str = src_zip.display().to_string().replace('\'', "''");
    let dst_str = dst_dir.display().to_string().replace('\'', "''");
    let script = format!(
        "Add-Type -AssemblyName System.IO.Compression.FileSystem; [System.IO.Compression.ZipFile]::ExtractToDirectory('{src_str}', '{dst_str}')"
    );
    let out = Command::new("powershell.exe")
        .args(["-NoProfile", "-NonInteractive", "-Command", &script])
        .output()
        .map_err(|e| format!("failed to invoke unzip helper: {e}"))?;
    if !out.status.success() {
        return Err(format!(
            "zip extract failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }
    Ok(())
}

fn copy_dir_recursive(src: &Path, dst: &Path) -> std::io::Result<()> {
    fs::create_dir_all(dst)?;
    for entry in fs::read_dir(src)? {
        let entry = entry?;
        let ty = entry.file_type()?;
        let to = dst.join(entry.file_name());
        if ty.is_dir() {
            copy_dir_recursive(&entry.path(), &to)?;
        } else {
            fs::copy(entry.path(), to)?;
        }
    }
    Ok(())
}

fn temp_staging_dir(data_root: &Path, prefix: &str) -> Result<PathBuf, String> {
    let dir = data_root
        .join("staging")
        .join(format!("{prefix}-{}-{}", std::process::id(), now_unix_ms()));
    fs::create_dir_all(&dir).map_err(|e| format!("create staging dir failed: {e}"))?;
    Ok(dir)
}

fn load_and_validate_dir(dir: &Path) -> Result<ComponentManifest, Vec<String>> {
    let manifest_path = dir.join("manifest.json");
    let raw = fs::read_to_string(&manifest_path)
        .map_err(|e| vec![format!("missing or unreadable manifest.json: {e}")])?;
    let manifest: ComponentManifest = serde_json::from_str(&raw)
        .map_err(|e| vec![format!("invalid manifest.json syntax: {e}")])?;

    let mut errors = Vec::new();
    if let Err(e) = manifest.validate() {
        errors.push(e);
    }
    if let Err(e) = is_core_version_compatible(manifest.min_core_version.as_deref(), CORE_VERSION) {
        errors.push(e);
    }

    match manifest.kind {
        ComponentKind::AgentAdapter => {
            if let Some(bridge) = &manifest.bridge
                && let Some(entry) = &bridge.entry
            {
                let target = dir.join(entry);
                if !target.exists() {
                    errors.push(format!("declared bridge.entry missing: {entry}"));
                }
            }
        }
        ComponentKind::LocalePack => {
            if let Some(loc) = &manifest.locale {
                let strings_path = dir.join(&loc.strings_file);
                match fs::read_to_string(&strings_path) {
                    Ok(content) => {
                        if serde_json::from_str::<std::collections::HashMap<String, String>>(
                            &content,
                        )
                        .is_err()
                        {
                            errors.push(format!(
                                "locale strings file '{}' is not a flat string JSON object",
                                loc.strings_file
                            ));
                        }
                    }
                    Err(e) => errors.push(format!(
                        "missing locale strings file '{}': {e}",
                        loc.strings_file
                    )),
                }
            }
        }
        ComponentKind::ThemePack => {
            if let Some(th) = &manifest.theme {
                let theme_path = dir.join(&th.theme_file);
                match fs::read_to_string(&theme_path) {
                    Ok(content) => match serde_json::from_str::<serde_json::Value>(&content) {
                        Ok(val) if val.is_object() => {
                            let obj = val.as_object().unwrap();
                            for img_field in ["background_image", "header_banner_image"] {
                                if let Some(rel) = obj.get(img_field).and_then(|v| v.as_str()) {
                                    let trimmed = rel.trim();
                                    if !trimmed.is_empty() {
                                        if trimmed.starts_with('/')
                                            || trimmed.starts_with('\\')
                                            || trimmed.split(['/', '\\']).any(|s| s == "..")
                                            || (trimmed.len() >= 2 && trimmed.as_bytes()[1] == b':')
                                        {
                                            errors.push(format!(
                                                "unsafe relative path in theme.{img_field}: '{trimmed}'"
                                            ));
                                        } else {
                                            let img_path = dir.join(trimmed);
                                            let ext_ok = img_path
                                                .extension()
                                                .and_then(|e| e.to_str())
                                                .is_some_and(|e| {
                                                    matches!(
                                                        e.to_ascii_lowercase().as_str(),
                                                        "png" | "jpg" | "jpeg" | "webp"
                                                    )
                                                });
                                            if !ext_ok {
                                                errors.push(format!(
                                                    "theme.{img_field} must be .png/.jpg/.jpeg/.webp: '{trimmed}'"
                                                ));
                                            } else if !img_path.exists() {
                                                errors.push(format!(
                                                    "declared theme.{img_field} missing: '{trimmed}'"
                                                ));
                                            } else if let Ok(meta) = fs::metadata(&img_path) {
                                                if meta.len() > 8 * 1024 * 1024 {
                                                    errors.push(format!(
                                                        "theme.{img_field} exceeds 8 MiB limit: '{trimmed}'"
                                                    ));
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            if let Some(op) = obj.get("background_image_opacity") {
                                if !op
                                    .as_f64()
                                    .is_some_and(|v| (0.0..=1.0).contains(&v))
                                {
                                    errors.push(
                                        "theme.background_image_opacity must be a number between 0.0 and 1.0"
                                            .into(),
                                    );
                                }
                            }
                        }
                        _ => errors.push(format!(
                            "theme file '{}' must be a valid JSON object",
                            th.theme_file
                        )),
                    },
                    Err(e) => errors.push(format!(
                        "missing theme file '{}': {e}",
                        th.theme_file
                    )),
                }
            }
        }
        ComponentKind::ExtensionPack => {
            if let Some(ext) = &manifest.extension {
                if let Some(entry) = &ext.entry {
                    if !dir.join(entry).exists() {
                        errors.push(format!("declared extension.entry missing: {entry}"));
                    }
                }
                if let Some(cfg) = &ext.config_file {
                    if !dir.join(cfg).exists() {
                        errors.push(format!("declared extension.config_file missing: {cfg}"));
                    }
                }
            }
        }
    }

    if errors.is_empty() {
        Ok(manifest)
    } else {
        Err(errors)
    }
}

pub fn validate_package(source: &Path, data_root: Option<&Path>) -> ValidationReport {
    let root = data_root.map(PathBuf::from).unwrap_or_else(resolve_data_root);
    let (inspect_dir, cleanup) = if source.is_dir() {
        (source.to_path_buf(), None)
    } else if source.is_file() {
        match temp_staging_dir(&root, "validate") {
            Ok(stage) => {
                if let Err(e) = unzip_archive(source, &stage) {
                    let _ = fs::remove_dir_all(&stage);
                    return ValidationReport {
                        ok: false,
                        kind: None,
                        id: None,
                        version: None,
                        display_name: None,
                        errors: vec![e],
                    };
                }
                (stage.clone(), Some(stage))
            }
            Err(e) => {
                return ValidationReport {
                    ok: false,
                    kind: None,
                    id: None,
                    version: None,
                    display_name: None,
                    errors: vec![e],
                };
            }
        }
    } else {
        return ValidationReport {
            ok: false,
            kind: None,
            id: None,
            version: None,
            display_name: None,
            errors: vec![format!("source path not found: {}", source.display())],
        };
    };

    let result = match load_and_validate_dir(&inspect_dir) {
        Ok(m) => ValidationReport {
            ok: true,
            kind: Some(m.kind),
            id: Some(m.id),
            version: Some(m.version),
            display_name: Some(m.display_name),
            errors: Vec::new(),
        },
        Err(errors) => ValidationReport {
            ok: false,
            kind: None,
            id: None,
            version: None,
            display_name: None,
            errors,
        },
    };

    if let Some(c) = cleanup {
        let _ = fs::remove_dir_all(c);
    }
    result
}

pub fn pack_component(source_dir: &Path, out_path: &Path) -> Result<PackResult, String> {
    if !source_dir.is_dir() {
        return Err(format!("source directory not found: {}", source_dir.display()));
    }
    let manifest = load_and_validate_dir(source_dir).map_err(|errs| errs.join("; "))?;
    zip_directory(source_dir, out_path)?;
    let sha256 = sha256_file(out_path).map_err(|e| format!("sha256 failed: {e}"))?;
    let size_bytes = fs::metadata(out_path).map(|m| m.len()).unwrap_or(0);

    Ok(PackResult {
        ok: true,
        kind: manifest.kind,
        id: manifest.id,
        version: manifest.version,
        output_path: out_path.display().to_string(),
        sha256,
        size_bytes,
    })
}

pub fn install_component(
    source: &Path,
    expected_sha256: Option<&str>,
    data_root: Option<&Path>,
    skip_host_config: bool,
) -> Result<InstallResult, String> {
    let root = data_root.map(PathBuf::from).unwrap_or_else(resolve_data_root);
    let mut actual_sha: Option<String> = None;

    let (staged_dir, cleanup_stage) = if source.is_file() {
        let computed = sha256_file(source).map_err(|e| format!("hash archive failed: {e}"))?;
        if let Some(exp) = expected_sha256
            && !computed.eq_ignore_ascii_case(exp.trim())
        {
            return Err(format!(
                "SHA-256 mismatch: expected {}, got {computed}",
                exp.trim()
            ));
        }
        actual_sha = Some(computed);
        let stage = temp_staging_dir(&root, "install")?;
        if let Err(e) = unzip_archive(source, &stage) {
            let _ = fs::remove_dir_all(&stage);
            return Err(e);
        }
        (stage.clone(), Some(stage))
    } else if source.is_dir() {
        (source.to_path_buf(), None)
    } else {
        return Err(format!("component source not found: {}", source.display()));
    };

    let manifest = match load_and_validate_dir(&staged_dir) {
        Ok(m) => m,
        Err(errs) => {
            if let Some(c) = cleanup_stage {
                let _ = fs::remove_dir_all(c);
            }
            return Err(format!("component validation failed: {}", errs.join("; ")));
        }
    };

    let comp_base = root
        .join("components")
        .join(manifest.kind.dir_name())
        .join(&manifest.id);
    let version_dir = comp_base.join(&manifest.version);

    // Read existing pointer to preserve previous_version for one-click rollback.
    let ptr_path = comp_base.join("current.json");
    let prev_ptr = fs::read_to_string(&ptr_path)
        .ok()
        .and_then(|s| serde_json::from_str::<ComponentPointer>(&s).ok());
    let previous_version = prev_ptr.as_ref().and_then(|p| {
        if p.active_version != manifest.version {
            Some(p.active_version.clone())
        } else {
            p.previous_version.clone()
        }
    });

    if version_dir.exists() {
        // If the host process is running and locks an existing directory handle, ignore removal error
        // and fall back to in-place file overwrite below.
        let _ = fs::remove_dir_all(&version_dir);
    }
    copy_dir_recursive(&staged_dir, &version_dir)
        .map_err(|e| format!("failed to copy component files: {e}"))?;

    if let Some(c) = cleanup_stage {
        let _ = fs::remove_dir_all(c);
    }

    let mut host_actions = Vec::new();
    if !skip_host_config && manifest.kind == ComponentKind::AgentAdapter {
        if let Err(e) = apply_host_bridge(&manifest, &version_dir, &mut host_actions) {
            // Rollback newly copied directory if this was a brand-new version and host wiring failed.
            if prev_ptr
                .as_ref()
                .is_none_or(|p| p.active_version != manifest.version)
            {
                let _ = fs::remove_dir_all(&version_dir);
            }
            return Err(format!("host bridge activation failed (rolled back): {e}"));
        }
    }

    let ptr = ComponentPointer {
        active_version: manifest.version.clone(),
        previous_version: previous_version.clone(),
        trust_tier: manifest.trust_tier,
        sha256: actual_sha.clone(),
        installed_at_unix_ms: now_unix_ms(),
        enabled: true,
    };
    let ptr_json = serde_json::to_string_pretty(&ptr).unwrap();
    write_atomic(&ptr_path, &ptr_json).map_err(|e| format!("write current.json failed: {e}"))?;

    let post_install_notice = manifest
        .bridge
        .as_ref()
        .map(|b| b.post_install_notice.clone())
        .unwrap_or_default();

    Ok(InstallResult {
        ok: true,
        kind: manifest.kind,
        id: manifest.id,
        display_name: manifest.display_name,
        active_version: manifest.version,
        previous_version,
        sha256: actual_sha,
        install_dir: version_dir.display().to_string(),
        host_actions,
        post_install_notice,
    })
}

pub fn rollback_component(
    kind: ComponentKind,
    id: &str,
    data_root: Option<&Path>,
    skip_host_config: bool,
) -> Result<ActionResult, String> {
    let root = data_root.map(PathBuf::from).unwrap_or_else(resolve_data_root);
    let comp_base = root.join("components").join(kind.dir_name()).join(id);
    let ptr_path = comp_base.join("current.json");
    let raw = fs::read_to_string(&ptr_path)
        .map_err(|e| format!("component {id} not installed: {e}"))?;
    let mut ptr: ComponentPointer =
        serde_json::from_str(&raw).map_err(|e| format!("invalid current.json: {e}"))?;

    let prev = ptr
        .previous_version
        .clone()
        .ok_or_else(|| format!("component {id} has no previous version to roll back to"))?;
    let target_dir = comp_base.join(&prev);
    if !target_dir.exists() {
        return Err(format!(
            "previous version directory missing: {}",
            target_dir.display()
        ));
    }
    let manifest = load_and_validate_dir(&target_dir)
        .map_err(|errs| format!("previous version invalid: {}", errs.join("; ")))?;

    let mut host_actions = Vec::new();
    if !skip_host_config && kind == ComponentKind::AgentAdapter {
        apply_host_bridge(&manifest, &target_dir, &mut host_actions)?;
    }

    let old_active = ptr.active_version.clone();
    ptr.active_version = prev.clone();
    ptr.previous_version = Some(old_active.clone());
    ptr.installed_at_unix_ms = now_unix_ms();
    write_atomic(&ptr_path, &serde_json::to_string_pretty(&ptr).unwrap())
        .map_err(|e| format!("write current.json failed: {e}"))?;

    Ok(ActionResult {
        ok: true,
        message: format!("rolled back {id} from {old_active} to {prev}"),
        host_actions,
    })
}

pub fn uninstall_component(
    kind: ComponentKind,
    id: &str,
    data_root: Option<&Path>,
    skip_host_config: bool,
) -> Result<ActionResult, String> {
    let root = data_root.map(PathBuf::from).unwrap_or_else(resolve_data_root);
    let comp_base = root.join("components").join(kind.dir_name()).join(id);
    if !comp_base.exists() {
        return Err(format!("component {id} is not installed"));
    }

    let mut host_actions = Vec::new();
    if !skip_host_config && kind == ComponentKind::AgentAdapter {
        if let Ok(raw) = fs::read_to_string(comp_base.join("current.json"))
            && let Ok(ptr) = serde_json::from_str::<ComponentPointer>(&raw)
            && let Ok(m_raw) = fs::read_to_string(comp_base.join(&ptr.active_version).join("manifest.json"))
            && let Ok(manifest) = serde_json::from_str::<ComponentManifest>(&m_raw)
        {
            remove_host_bridge(&manifest, &mut host_actions)?;
        }
    }

    fs::remove_dir_all(&comp_base).map_err(|e| format!("remove component dir failed: {e}"))?;
    Ok(ActionResult {
        ok: true,
        message: format!("uninstalled {id}"),
        host_actions,
    })
}

pub fn list_installed_components(data_root: Option<&Path>) -> Vec<InstalledComponentInfo> {
    let root = data_root.map(PathBuf::from).unwrap_or_else(resolve_data_root);
    let mut out = Vec::new();
    for kind in [
        ComponentKind::AgentAdapter,
        ComponentKind::LocalePack,
        ComponentKind::ThemePack,
        ComponentKind::ExtensionPack,
    ] {
        let base = root.join("components").join(kind.dir_name());
        let Ok(entries) = fs::read_dir(&base) else {
            continue;
        };
        for entry in entries.flatten() {
            let comp_dir = entry.path();
            if !comp_dir.is_dir() {
                continue;
            }
            let Ok(raw_ptr) = fs::read_to_string(comp_dir.join("current.json")) else {
                continue;
            };
            let Ok(ptr) = serde_json::from_str::<ComponentPointer>(&raw_ptr) else {
                continue;
            };
            let ver_dir = comp_dir.join(&ptr.active_version);
            let Ok(raw_m) = fs::read_to_string(ver_dir.join("manifest.json")) else {
                continue;
            };
            let Ok(m) = serde_json::from_str::<ComponentManifest>(&raw_m) else {
                continue;
            };
            let can_rollback = ptr
                .previous_version
                .as_deref()
                .is_some_and(|pv| comp_dir.join(pv).join("manifest.json").exists());

            out.push(InstalledComponentInfo {
                kind,
                id: m.id,
                display_name: m.display_name,
                active_version: ptr.active_version,
                previous_version: ptr.previous_version,
                can_rollback,
                trust_tier: ptr.trust_tier,
                author: m.author,
                sha256: ptr.sha256,
                enabled: ptr.enabled,
                install_dir: ver_dir.display().to_string(),
            });
        }
    }
    out.sort_by(|a, b| a.display_name.to_lowercase().cmp(&b.display_name.to_lowercase()));
    out
}

pub fn build_registry_index(
    dist_dir: &Path,
    base_url: &str,
    out_path: &Path,
    data_root: Option<&Path>,
) -> Result<RegistryIndex, String> {
    let root = data_root.map(PathBuf::from).unwrap_or_else(resolve_data_root);
    let entries = fs::read_dir(dist_dir)
        .map_err(|e| format!("read dist dir failed: {e}"))?;
    let mut components = Vec::new();
    let trimmed_base = base_url.trim_end_matches('/');

    for entry in entries.flatten() {
        let path = entry.path();
        if path.extension().and_then(|e| e.to_str()) != Some("tgcomp") {
            continue;
        }
        let stage = temp_staging_dir(&root, "reg")?;
        let extract_res = unzip_archive(&path, &stage);
        if let Err(e) = extract_res {
            let _ = fs::remove_dir_all(&stage);
            return Err(e);
        }
        let manifest = match load_and_validate_dir(&stage) {
            Ok(m) => m,
            Err(errs) => {
                let _ = fs::remove_dir_all(&stage);
                return Err(format!(
                    "{} invalid: {}",
                    path.display(),
                    errs.join("; ")
                ));
            }
        };
        let _ = fs::remove_dir_all(&stage);

        let sha256 = sha256_file(&path).map_err(|e| format!("hash failed: {e}"))?;
        let size_bytes = fs::metadata(&path).map(|m| m.len()).unwrap_or(0);
        let file_name = path.file_name().unwrap_or_default().to_string_lossy();
        let download_url = if trimmed_base.is_empty() {
            file_name.to_string()
        } else {
            format!("{trimmed_base}/{file_name}")
        };

        let mut summary = std::collections::HashMap::new();
        if let Some(desc) = manifest.description {
            summary.insert("en-US".into(), desc);
        }

        components.push(RegistryComponentEntry {
            kind: manifest.kind,
            id: manifest.id,
            display_name: manifest.display_name,
            version: manifest.version,
            author: manifest.author,
            trust_tier: manifest.trust_tier,
            min_core_version: manifest.min_core_version,
            protocol_version: manifest.protocol_version.or(Some(PROTOCOL_VERSION)),
            summary: if summary.is_empty() {
                None
            } else {
                Some(summary)
            },
            download_url,
            sha256,
            size_bytes,
        });
    }

    components.sort_by(|a, b| a.id.cmp(&b.id));
    let index = RegistryIndex {
        schema_version: 1,
        updated_at: format!("unix:{}", now_unix_ms() / 1000),
        components,
    };
    let json = serde_json::to_string_pretty(&index).unwrap();
    write_atomic(out_path, &json).map_err(|e| format!("write registry.json failed: {e}"))?;
    Ok(index)
}

fn apply_host_bridge(
    manifest: &ComponentManifest,
    version_dir: &Path,
    actions: &mut Vec<String>,
) -> Result<(), String> {
    let Some(bridge) = &manifest.bridge else {
        return Ok(());
    };
    let Some(home) = user_home() else {
        return Err("USERPROFILE not set".into());
    };
    let strategy = bridge.install_strategy.as_deref().unwrap_or("");
    let entry_path = bridge
        .entry
        .as_deref()
        .map(|rel| version_dir.join(rel));

    match strategy {
        "antigravity_plugin" => {
            let exe = entry_path.ok_or("antigravity_plugin requires bridge.entry")?;
            let dir = home
                .join(".gemini")
                .join("config")
                .join("plugins")
                .join("traygent");
            write_with_backup(
                &dir.join("plugin.json"),
                &serde_json::to_string_pretty(&render_antigravity_plugin_json()).unwrap(),
            )
            .map_err(|e| e.to_string())?;
            write_with_backup(
                &dir.join("hooks.json"),
                &serde_json::to_string_pretty(&render_antigravity_hooks_json(&exe)).unwrap(),
            )
            .map_err(|e| e.to_string())?;
            actions.push(format!("wired Antigravity plugin -> {}", exe.display()));
        }
        "merge_codex_hooks" => {
            let exe = entry_path.ok_or("merge_codex_hooks requires bridge.entry")?;
            let path = home.join(".codex").join("hooks.json");
            let existing = fs::read_to_string(&path)
                .ok()
                .and_then(|s| serde_json::from_str::<serde_json::Value>(&s).ok());
            let merged = merge_codex_hooks(existing.as_ref(), &exe);
            write_with_backup(&path, &serde_json::to_string_pretty(&merged).unwrap())
                .map_err(|e| e.to_string())?;
            actions.push(format!("merged Codex hooks.json -> {}", exe.display()));
        }
        "dsh_cordis_plugin" => {
            let plugin_dir = entry_path.ok_or("dsh_cordis_plugin requires bridge.entry")?;
            write_dsh_runtime_hint(&plugin_dir, actions);
            let mut linked_via_cli = false;
            if let Some(dsh_cmd) = crate::agents::resolve_dsh_cmd() {
                let link_arg = format!("link:{}", plugin_dir.display());
                if let Ok(out) = run_dsh_plugin_cmd(&dsh_cmd, &["plugin", "--profile", "desktop", "add", &link_arg])
                    && out.status.success()
                {
                    ensure_dsh_desktop_bundle(&home, "dsh-traygent", true, actions)?;
                    actions.push(format!(
                        "linked DeepSeek Harness plugin via {} -> {}",
                        dsh_cmd.display(),
                        plugin_dir.display()
                    ));
                    linked_via_cli = true;
                }
            }
            if !linked_via_cli {
                // When DeepSeek Harness Desktop is currently running, `dsh plugin add` can fail due to
                // profile lock/EBUSY. Fall back to declarative desktop package.json linking so install
                // succeeds immediately and activates cleanly on next DeepSeek Harness restart.
                if link_dsh_desktop_package_json(&home, "dsh-traygent", &plugin_dir, actions)? {
                    actions.push(format!(
                        "linked DeepSeek Harness plugin declaratively -> {} (restart DeepSeek Harness to activate)",
                        plugin_dir.display()
                    ));
                } else {
                    actions.push(format!(
                        "DeepSeek Harness desktop profile not found; plugin unpacked at {}",
                        plugin_dir.display()
                    ));
                }
            }
        }
        _ => {
            actions.push("custom component installed (no built-in host strategy)".into());
        }
    }
    Ok(())
}

fn remove_host_bridge(manifest: &ComponentManifest, actions: &mut Vec<String>) -> Result<(), String> {
    let Some(bridge) = &manifest.bridge else {
        return Ok(());
    };
    let Some(home) = user_home() else {
        return Ok(());
    };
    match bridge.install_strategy.as_deref().unwrap_or("") {
        "antigravity_plugin" => {
            let dir = home
                .join(".gemini")
                .join("config")
                .join("plugins")
                .join("traygent");
            if dir.exists() {
                fs::remove_dir_all(&dir).map_err(|e| e.to_string())?;
                actions.push(format!("removed {}", dir.display()));
            }
        }
        "merge_codex_hooks" => {
            let path = home.join(".codex").join("hooks.json");
            if let Ok(raw) = fs::read_to_string(&path)
                && let Ok(val) = serde_json::from_str::<serde_json::Value>(&raw)
            {
                let cleaned = remove_codex_hooks(&val);
                write_with_backup(&path, &serde_json::to_string_pretty(&cleaned).unwrap())
                    .map_err(|e| e.to_string())?;
                actions.push(format!("cleaned Traygent entries from {}", path.display()));
            }
        }
        "dsh_cordis_plugin" => {
            if let Some(dsh_cmd) = crate::agents::resolve_dsh_cmd() {
                let _ = run_dsh_plugin_cmd(&dsh_cmd, &["plugin", "--profile", "desktop", "remove", "dsh-traygent"]);
                actions.push("removed dsh-traygent from DeepSeek Harness desktop profile".into());
            }
            let _ = ensure_dsh_desktop_bundle(&home, "dsh-traygent", false, actions);
        }
        _ => {}
    }
    Ok(())
}

fn run_dsh_plugin_cmd(dsh_cmd: &Path, args: &[&str]) -> Result<std::process::Output, String> {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let mut cmdline = format!("\"{}\"", dsh_cmd.display());
        for a in args {
            cmdline.push(' ');
            if a.contains(' ') || a.contains('\t') {
                cmdline.push('"');
                cmdline.push_str(a);
                cmdline.push('"');
            } else {
                cmdline.push_str(a);
            }
        }
        Command::new("cmd.exe")
            .raw_arg(format!("/D /S /C \"{cmdline}\""))
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .map_err(|e| format!("failed to run {}: {e}", dsh_cmd.display()))
    }
    #[cfg(not(windows))]
    {
        Command::new(dsh_cmd)
            .args(args)
            .output()
            .map_err(|e| format!("failed to run {}: {e}", dsh_cmd.display()))
    }
}

fn write_dsh_runtime_hint(plugin_dir: &Path, actions: &mut Vec<String>) {
    let hook_exe = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(|d| d.join("dock-hook.exe")))
        .filter(|p| p.exists());
    let Some(hook_exe) = hook_exe else {
        return;
    };
    let data_root = resolve_data_root();
    let payload = serde_json::json!({
        "hookExe": hook_exe.display().to_string(),
        "dataDir": data_root.display().to_string(),
    });
    let serialized = serde_json::to_string_pretty(&payload).unwrap_or_default();
    let plugin_hint = plugin_dir.join("traygent-runtime.json");
    if write_atomic(&plugin_hint, &serialized).is_ok() {
        actions.push(format!("wrote hook runtime hint -> {}", plugin_hint.display()));
    }
    let root_hint = data_root.join("traygent-runtime.json");
    let _ = write_atomic(&root_hint, &serialized);
}

fn link_dsh_desktop_package_json(
    home: &Path,
    pkg_name: &str,
    plugin_dir: &Path,
    actions: &mut Vec<String>,
) -> Result<bool, String> {
    let profile_dir = home.join(".dsh").join("profiles").join("desktop");
    let pkg_path = profile_dir.join("package.json");
    if !pkg_path.exists() {
        return Ok(false);
    }
    let raw = fs::read_to_string(&pkg_path).map_err(|e| e.to_string())?;
    let mut doc: serde_json::Value = serde_json::from_str(&raw).map_err(|e| e.to_string())?;
    let slash_path = plugin_dir.to_string_lossy().replace('\\', "/");
    let link_val = format!("link:{slash_path}");

    if let Some(root_obj) = doc.as_object_mut() {
        let deps = root_obj
            .entry("dependencies")
            .or_insert_with(|| serde_json::json!({}));
        if let Some(deps_obj) = deps.as_object_mut() {
            deps_obj.insert(pkg_name.to_string(), serde_json::Value::String(link_val));
        }
    }

    if let Some(bundles) = doc
        .get_mut("dsh")
        .and_then(|v| v.get_mut("profile"))
        .and_then(|v| v.get_mut("bundles"))
        .and_then(|v| v.as_array_mut())
    {
        if !bundles.iter().any(|v| v.as_str() == Some(pkg_name)) {
            bundles.push(serde_json::Value::String(pkg_name.to_string()));
        }
    }

    write_with_backup(&pkg_path, &serde_json::to_string_pretty(&doc).unwrap())
        .map_err(|e| e.to_string())?;

    // Best-effort refresh node_modules junction when unlocked (DSH reconciles links on restart regardless).
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let nm_dir = profile_dir.join("node_modules");
        if nm_dir.exists() {
            let link_path = nm_dir.join(pkg_name);
            let _ = Command::new("cmd.exe")
                .args(["/D", "/C", "rmdir"])
                .arg(&link_path)
                .creation_flags(CREATE_NO_WINDOW)
                .output();
            if !link_path.exists() {
                let _ = Command::new("cmd.exe")
                    .args(["/D", "/C", "mklink", "/J"])
                    .arg(&link_path)
                    .arg(plugin_dir)
                    .creation_flags(CREATE_NO_WINDOW)
                    .output();
            }
        }
    }

    actions.push(format!("updated {} with {pkg_name}", pkg_path.display()));
    Ok(true)
}

fn ensure_dsh_desktop_bundle(
    home: &Path,
    pkg_name: &str,
    enable: bool,
    actions: &mut Vec<String>,
) -> Result<(), String> {
    let pkg_path = home
        .join(".dsh")
        .join("profiles")
        .join("desktop")
        .join("package.json");
    if !pkg_path.exists() {
        return Ok(());
    }
    let raw = fs::read_to_string(&pkg_path).map_err(|e| e.to_string())?;
    let mut doc: serde_json::Value = serde_json::from_str(&raw).map_err(|e| e.to_string())?;
    let bundles = doc
        .get_mut("dsh")
        .and_then(|v| v.get_mut("profile"))
        .and_then(|v| v.get_mut("bundles"))
        .and_then(|v| v.as_array_mut());
    let Some(bundles) = bundles else {
        return Ok(());
    };
    let exists = bundles.iter().any(|v| v.as_str() == Some(pkg_name));
    if enable && !exists {
        bundles.push(serde_json::Value::String(pkg_name.to_string()));
        write_with_backup(&pkg_path, &serde_json::to_string_pretty(&doc).unwrap())
            .map_err(|e| e.to_string())?;
        actions.push(format!("enabled {pkg_name} in DeepSeek Harness desktop bundles"));
    } else if !enable && exists {
        bundles.retain(|v| v.as_str() != Some(pkg_name));
        write_with_backup(&pkg_path, &serde_json::to_string_pretty(&doc).unwrap())
            .map_err(|e| e.to_string())?;
        actions.push(format!("disabled {pkg_name} in DeepSeek Harness desktop bundles"));
    }
    Ok(())
}

fn write_atomic(path: &Path, content: &str) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let tmp = path.with_extension("tmp");
    fs::write(&tmp, content)?;
    fs::rename(&tmp, path)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sha256_matches_nist_vectors() {
        assert_eq!(
            sha256_bytes(b""),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        );
        assert_eq!(
            sha256_bytes(b"abc"),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
    }

    #[test]
    fn semver_compatibility_gate_blocks_newer_requirements() {
        assert!(is_core_version_compatible(Some("0.1.0"), "0.1.0").is_ok());
        assert!(is_core_version_compatible(Some("0.1.0"), "0.2.5").is_ok());
        assert!(is_core_version_compatible(Some("0.2.0"), "0.1.0").is_err());
        assert!(is_core_version_compatible(Some("1.0.0"), "0.9.9").is_err());
    }

    #[test]
    fn locale_pack_full_pack_install_upgrade_rollback_uninstall_lifecycle() {
        let tmp_base = std::env::temp_dir().join(format!(
            "traygent-comp-test-{}-{}",
            std::process::id(),
            now_unix_ms()
        ));
        let src_v1 = tmp_base.join("src-ja-v1");
        let src_v2 = tmp_base.join("src-ja-v2");
        let data_root = tmp_base.join("runtime");
        fs::create_dir_all(&src_v1).unwrap();
        fs::create_dir_all(&src_v2).unwrap();

        let make_manifest = |ver: &str| {
            serde_json::json!({
                "schema_version": 1,
                "kind": "locale-pack",
                "id": "ja-JP",
                "display_name": "日本語",
                "version": ver,
                "author": "Community",
                "trust_tier": "community",
                "min_core_version": "0.1.0",
                "locale": {
                    "code": "ja-JP",
                    "native_name": "日本語",
                    "fallback": "en-US",
                    "strings_file": "strings.json"
                }
            })
            .to_string()
        };

        fs::write(src_v1.join("manifest.json"), make_manifest("1.0.0")).unwrap();
        fs::write(src_v1.join("strings.json"), r#"{"app.title":"Traygent JP v1"}"#).unwrap();
        fs::write(src_v2.join("manifest.json"), make_manifest("1.1.0")).unwrap();
        fs::write(src_v2.join("strings.json"), r#"{"app.title":"Traygent JP v2"}"#).unwrap();

        let pkg_v1 = tmp_base.join("ja-JP-1.0.0.tgcomp");
        let pkg_v2 = tmp_base.join("ja-JP-1.1.0.tgcomp");

        // 1. Pack & validate
        let p1 = pack_component(&src_v1, &pkg_v1).unwrap();
        assert_eq!(p1.version, "1.0.0");
        assert!(validate_package(&pkg_v1, Some(&data_root)).ok);

        // 2. Reject tampered sha256
        assert!(
            install_component(&pkg_v1, Some("0000deadbeef"), Some(&data_root), true).is_err()
        );

        // 3. Install v1.0.0 with valid sha256
        let inst1 = install_component(&pkg_v1, Some(&p1.sha256), Some(&data_root), true).unwrap();
        assert_eq!(inst1.active_version, "1.0.0");
        assert!(inst1.previous_version.is_none());

        // 4. Upgrade to v1.1.0
        let p2 = pack_component(&src_v2, &pkg_v2).unwrap();
        let inst2 = install_component(&pkg_v2, Some(&p2.sha256), Some(&data_root), true).unwrap();
        assert_eq!(inst2.active_version, "1.1.0");
        assert_eq!(inst2.previous_version.as_deref(), Some("1.0.0"));

        let listed = list_installed_components(Some(&data_root));
        assert_eq!(listed.len(), 1);
        assert!(listed[0].can_rollback);

        // 5. Rollback to v1.0.0
        let rb = rollback_component(ComponentKind::LocalePack, "ja-JP", Some(&data_root), true)
            .unwrap();
        assert!(rb.ok);
        let listed_after_rb = list_installed_components(Some(&data_root));
        assert_eq!(listed_after_rb[0].active_version, "1.0.0");
        assert_eq!(listed_after_rb[0].previous_version.as_deref(), Some("1.1.0"));

        // 6. Uninstall cleanly
        let un = uninstall_component(ComponentKind::LocalePack, "ja-JP", Some(&data_root), true)
            .unwrap();
        assert!(un.ok);
        assert!(list_installed_components(Some(&data_root)).is_empty());

        let _ = fs::remove_dir_all(&tmp_base);
    }
}
