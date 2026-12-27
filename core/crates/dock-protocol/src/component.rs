use std::collections::HashMap;
use std::env;
use std::path::PathBuf;

use serde::{Deserialize, Serialize};

pub const COMPONENT_SCHEMA_VERSION: u16 = 1;

pub const KNOWN_EXTENSION_CAPABILITIES: &[&str] = &[
    "on_session_start",
    "on_pre_approval",
    "on_approval_resolved",
    "on_turn_complete",
    "on_turn_error",
    "post_turn_hook",
    "quota_provider",
    "policy_rules",
    "quick_action",
    "tray_menu_item",
];

fn is_safe_relative_path(raw: &str) -> bool {
    let trimmed = raw.trim();
    if trimmed.is_empty() || trimmed.starts_with('/') || trimmed.starts_with('\\') {
        return false;
    }
    if trimmed.len() >= 2 && trimmed.as_bytes()[1] == b':' {
        return false;
    }
    !trimmed
        .split(['/', '\\'])
        .any(|seg| seg == "..")
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ComponentKind {
    AgentAdapter,
    LocalePack,
    ThemePack,
    ExtensionPack,
}

impl ComponentKind {
    pub fn dir_name(self) -> &'static str {
        match self {
            ComponentKind::AgentAdapter => "agent-adapter",
            ComponentKind::LocalePack => "locale-pack",
            ComponentKind::ThemePack => "theme-pack",
            ComponentKind::ExtensionPack => "extension-pack",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum TrustTier {
    Official,
    #[default]
    Community,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct ComponentAssets {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub icon: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub icon_dark: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct InstalledMarker {
    pub file: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub contains: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct ProbeStatusTexts {
    #[serde(default)]
    pub missing: HashMap<String, String>,
    #[serde(default)]
    pub running: HashMap<String, String>,
    #[serde(default)]
    pub stopped: HashMap<String, String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct AgentDetectSpec {
    #[serde(default)]
    pub exe_hints: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub config_dir: Option<String>,
    #[serde(default)]
    pub installed_markers: Vec<InstalledMarker>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub status_texts: Option<ProbeStatusTexts>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct WindowMatchSpec {
    #[serde(default)]
    pub process_names: Vec<String>,
    #[serde(default)]
    pub path_bonus_keywords: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub deep_link_template: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub wake_uri: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub appx_family_prefix: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub appx_relative_exe: Option<String>,
    #[serde(default)]
    pub supports_thread_deeplink: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct BridgeSpec {
    /// "hook-adapter" | "host-plugin" | "declarative-hook"
    pub mode: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub adapter_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entry: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub install_strategy: Option<String>,
    #[serde(default)]
    pub post_install_notice: HashMap<String, String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct LocaleSpec {
    pub code: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub native_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fallback: Option<String>,
    pub strings_file: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct ThemeSpec {
    pub theme_file: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub base_mode: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub preview_accent: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct ExtensionSpec {
    #[serde(default)]
    pub capabilities: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entry: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub config_file: Option<String>,
}

/// Unified component manifest shared by both official and community .tgcomp packages
/// (agent-adapter, locale-pack, theme-pack, and extension-pack).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ComponentManifest {
    #[serde(default = "default_schema_version")]
    pub schema_version: u16,
    pub kind: ComponentKind,
    pub id: String,
    pub display_name: String,
    pub version: String,
    #[serde(default)]
    pub author: String,
    #[serde(default)]
    pub trust_tier: TrustTier,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(default, skip_serializing_if = "HashMap::is_empty")]
    pub usage_guide: HashMap<String, String>,
    #[serde(default, skip_serializing_if = "HashMap::is_empty")]
    pub limitations: HashMap<String, String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub homepage: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub min_core_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub protocol_version: Option<u16>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tested_host_versions: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub accent_color: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub assets: Option<ComponentAssets>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detect: Option<AgentDetectSpec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub window_match: Option<WindowMatchSpec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub bridge: Option<BridgeSpec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub locale: Option<LocaleSpec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub theme: Option<ThemeSpec>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub extension: Option<ExtensionSpec>,
}

fn default_schema_version() -> u16 {
    COMPONENT_SCHEMA_VERSION
}

impl ComponentManifest {
    pub fn validate(&self) -> Result<(), String> {
        if self.schema_version != COMPONENT_SCHEMA_VERSION {
            return Err(format!(
                "unsupported schema_version {} (expected {})",
                self.schema_version, COMPONENT_SCHEMA_VERSION
            ));
        }
        if self.id.trim().is_empty()
            || !self
                .id
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
        {
            return Err(format!("invalid component id: '{}'", self.id));
        }
        if self.display_name.trim().is_empty() {
            return Err("display_name must not be empty".into());
        }
        if self.version.trim().is_empty() {
            return Err("version must not be empty".into());
        }
        match self.kind {
            ComponentKind::AgentAdapter => {
                if let Some(pv) = self.protocol_version {
                    if pv != crate::PROTOCOL_VERSION {
                        return Err(format!(
                            "incompatible protocol_version {} (core supports {})",
                            pv,
                            crate::PROTOCOL_VERSION
                        ));
                    }
                }
            }
            ComponentKind::LocalePack => {
                let loc = self
                    .locale
                    .as_ref()
                    .ok_or_else(|| "locale-pack manifest requires `locale` section".to_string())?;
                if loc.code.trim().is_empty() || loc.strings_file.trim().is_empty() {
                    return Err("locale.code and locale.strings_file must not be empty".into());
                }
                if !is_safe_relative_path(&loc.strings_file) {
                    return Err(format!("unsafe relative path in locale.strings_file: '{}'", loc.strings_file));
                }
            }
            ComponentKind::ThemePack => {
                let th = self
                    .theme
                    .as_ref()
                    .ok_or_else(|| "theme-pack manifest requires `theme` section".to_string())?;
                if th.theme_file.trim().is_empty() {
                    return Err("theme.theme_file must not be empty".into());
                }
                if !is_safe_relative_path(&th.theme_file) {
                    return Err(format!("unsafe relative path in theme.theme_file: '{}'", th.theme_file));
                }
            }
            ComponentKind::ExtensionPack => {
                let ext = self.extension.as_ref().ok_or_else(|| {
                    "extension-pack manifest requires `extension` section".to_string()
                })?;
                if ext.capabilities.is_empty() {
                    return Err("extension.capabilities must declare at least one capability".into());
                }
                for cap in &ext.capabilities {
                    if !KNOWN_EXTENSION_CAPABILITIES.contains(&cap.as_str()) {
                        return Err(format!(
                            "unknown extension capability '{}' (allowed: {})",
                            cap,
                            KNOWN_EXTENSION_CAPABILITIES.join(", ")
                        ));
                    }
                }
                if let Some(entry) = &ext.entry {
                    if !is_safe_relative_path(entry) {
                        return Err(format!("unsafe relative path in extension.entry: '{entry}'"));
                    }
                }
                if let Some(cfg) = &ext.config_file {
                    if !is_safe_relative_path(cfg) {
                        return Err(format!("unsafe relative path in extension.config_file: '{cfg}'"));
                    }
                }
            }
        }
        Ok(())
    }
}

/// Active/rollback pointer stored at `<DataRoot>/components/<kind>/<id>/current.json`.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ComponentPointer {
    pub active_version: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub previous_version: Option<String>,
    #[serde(default)]
    pub trust_tier: TrustTier,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
    #[serde(default)]
    pub installed_at_unix_ms: u64,
    #[serde(default = "default_true")]
    pub enabled: bool,
}

fn default_true() -> bool {
    true
}

/// Remote/local component registry index (`registry.json`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct RegistryIndex {
    pub schema_version: u16,
    #[serde(default)]
    pub updated_at: String,
    #[serde(default)]
    pub components: Vec<RegistryComponentEntry>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RegistryComponentEntry {
    pub kind: ComponentKind,
    pub id: String,
    pub display_name: String,
    pub version: String,
    #[serde(default)]
    pub author: String,
    #[serde(default)]
    pub trust_tier: TrustTier,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub min_core_version: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub protocol_version: Option<u16>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub summary: Option<HashMap<String, String>>,
    pub download_url: String,
    pub sha256: String,
    #[serde(default)]
    pub size_bytes: u64,
}

/// Resolves the Traygent runtime data root following the approved storage strategy:
/// 1. Explicit `TRAYGENT_DATA_DIR` environment variable
/// 2. Portable mode: `<exe_dir>/portable.flag` exists -> `<exe_dir>/data`
/// 3. Standard installed release mode: `%LOCALAPPDATA%\Traygent`
pub fn resolve_data_root() -> PathBuf {
    if let Ok(custom) = env::var("TRAYGENT_DATA_DIR") {
        let trimmed = custom.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed);
        }
    }
    if let Ok(exe) = env::current_exe() {
        if let Some(dir) = exe.parent() {
            if dir.join("portable.flag").exists() {
                return dir.join("data");
            }
        }
    }
    if let Some(local) = env::var_os("LOCALAPPDATA") {
        return PathBuf::from(local).join("Traygent");
    }
    env::current_dir().unwrap_or_else(|_| PathBuf::from(".")).join(".runtime")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn manifest_roundtrip_and_validation() {
        let m = ComponentManifest {
            schema_version: 1,
            kind: ComponentKind::AgentAdapter,
            id: "claude_code".into(),
            display_name: "Claude Code".into(),
            version: "1.0.0".into(),
            author: "Community".into(),
            trust_tier: TrustTier::Community,
            description: None,
            usage_guide: HashMap::new(),
            limitations: HashMap::new(),
            homepage: None,
            min_core_version: Some("0.1.0".into()),
            protocol_version: Some(1),
            tested_host_versions: None,
            accent_color: Some("#D97757".into()),
            assets: None,
            detect: None,
            window_match: None,
            bridge: None,
            locale: None,
            theme: None,
            extension: None,
        };
        assert!(m.validate().is_ok());
        let json = serde_json::to_string(&m).unwrap();
        let parsed: ComponentManifest = serde_json::from_str(&json).unwrap();
        assert_eq!(parsed.id, "claude_code");
        assert_eq!(parsed.kind, ComponentKind::AgentAdapter);
    }

    #[test]
    fn locale_pack_manifest_requires_locale_section() {
        let bad = ComponentManifest {
            schema_version: 1,
            kind: ComponentKind::LocalePack,
            id: "ja-JP".into(),
            display_name: "日本語".into(),
            version: "1.0.0".into(),
            author: "Community".into(),
            trust_tier: TrustTier::Community,
            description: None,
            usage_guide: HashMap::new(),
            limitations: HashMap::new(),
            homepage: None,
            min_core_version: None,
            protocol_version: None,
            tested_host_versions: None,
            accent_color: None,
            assets: None,
            detect: None,
            window_match: None,
            bridge: None,
            locale: None,
            theme: None,
            extension: None,
        };
        assert!(bad.validate().is_err());
    }

    #[test]
    fn theme_and_extension_manifests_validate() {
        let th = ComponentManifest {
            schema_version: 1,
            kind: ComponentKind::ThemePack,
            id: "ocean_glass".into(),
            display_name: "Ocean Glass".into(),
            version: "1.0.0".into(),
            author: "Community".into(),
            trust_tier: TrustTier::Community,
            description: None,
            usage_guide: HashMap::new(),
            limitations: HashMap::new(),
            homepage: None,
            min_core_version: Some("1.0.2".into()),
            protocol_version: None,
            tested_host_versions: None,
            accent_color: Some("#2AA8FF".into()),
            assets: None,
            detect: None,
            window_match: None,
            bridge: None,
            locale: None,
            theme: Some(ThemeSpec {
                theme_file: "theme.json".into(),
                base_mode: Some("dark".into()),
                preview_accent: Some("#2AA8FF".into()),
            }),
            extension: None,
        };
        assert!(th.validate().is_ok());

        let ext = ComponentManifest {
            schema_version: 1,
            kind: ComponentKind::ExtensionPack,
            id: "webhook_notify".into(),
            display_name: "Webhook Notifier".into(),
            version: "1.0.0".into(),
            author: "Community".into(),
            trust_tier: TrustTier::Community,
            description: None,
            usage_guide: HashMap::new(),
            limitations: HashMap::new(),
            homepage: None,
            min_core_version: Some("1.0.2".into()),
            protocol_version: Some(1),
            tested_host_versions: None,
            accent_color: None,
            assets: None,
            detect: None,
            window_match: None,
            bridge: None,
            locale: None,
            theme: None,
            extension: Some(ExtensionSpec {
                capabilities: vec!["post_turn_hook".into()],
                entry: Some("payload/hook.ps1".into()),
                config_file: None,
            }),
        };
        assert!(ext.validate().is_ok());
    }
}
