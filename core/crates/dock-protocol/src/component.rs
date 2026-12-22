use std::collections::HashMap;
use std::env;
use std::path::PathBuf;

use serde::{Deserialize, Serialize};

pub const COMPONENT_SCHEMA_VERSION: u16 = 1;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ComponentKind {
    AgentAdapter,
    LocalePack,
}

impl ComponentKind {
    pub fn dir_name(self) -> &'static str {
        match self {
            ComponentKind::AgentAdapter => "agent-adapter",
            ComponentKind::LocalePack => "locale-pack",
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

/// Unified component manifest shared by both official and community .tgcomp packages
/// (agent-adapter and locale-pack).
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
        };
        assert!(bad.validate().is_err());
    }
}
