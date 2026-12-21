use serde::{Deserialize, Deserializer, Serialize, Serializer};

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum AgentKind {
    Antigravity,
    Codex,
    DeepseekHarness,
    Custom(String),
}

impl AgentKind {
    pub fn as_str(&self) -> &str {
        match self {
            AgentKind::Antigravity => "antigravity",
            AgentKind::Codex => "codex",
            AgentKind::DeepseekHarness => "deepseek_harness",
            AgentKind::Custom(id) => id.as_str(),
        }
    }

    pub fn from_id(id: impl Into<String>) -> Self {
        let s = id.into();
        match s.as_str() {
            "antigravity" => AgentKind::Antigravity,
            "codex" => AgentKind::Codex,
            "deepseek_harness" => AgentKind::DeepseekHarness,
            _ => AgentKind::Custom(s),
        }
    }

    pub fn display_name(&self) -> &str {
        match self {
            AgentKind::Antigravity => "Antigravity",
            AgentKind::Codex => "Codex",
            AgentKind::DeepseekHarness => "DeepSeek Harness",
            AgentKind::Custom(id) => id.as_str(),
        }
    }
}

impl Serialize for AgentKind {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(self.as_str())
    }
}

impl<'de> Deserialize<'de> for AgentKind {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let s = String::deserialize(deserializer)?;
        if s.trim().is_empty() {
            return Err(serde::de::Error::custom("agent id must not be empty"));
        }
        Ok(AgentKind::from_id(s))
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub enum AdapterKind {
    AntigravityV1,
    CodexV1,
    DshClaudeV1,
    DshCodexV1,
    Custom(String),
}

impl AdapterKind {
    pub fn as_str(&self) -> &str {
        match self {
            AdapterKind::AntigravityV1 => "antigravity-v1",
            AdapterKind::CodexV1 => "codex-v1",
            AdapterKind::DshClaudeV1 => "dsh-claude-v1",
            AdapterKind::DshCodexV1 => "dsh-codex-v1",
            AdapterKind::Custom(id) => id.as_str(),
        }
    }

    pub fn from_id(id: impl Into<String>) -> Self {
        let s = id.into();
        match s.as_str() {
            "antigravity-v1" => AdapterKind::AntigravityV1,
            "codex-v1" => AdapterKind::CodexV1,
            "dsh-claude-v1" => AdapterKind::DshClaudeV1,
            "dsh-codex-v1" => AdapterKind::DshCodexV1,
            _ => AdapterKind::Custom(s),
        }
    }

    pub fn agent(&self) -> AgentKind {
        match self {
            AdapterKind::AntigravityV1 => AgentKind::Antigravity,
            AdapterKind::CodexV1 => AgentKind::Codex,
            AdapterKind::DshClaudeV1 | AdapterKind::DshCodexV1 => AgentKind::DeepseekHarness,
            AdapterKind::Custom(id) => {
                let base = id.split('-').next().unwrap_or(id.as_str());
                AgentKind::from_id(base.to_string())
            }
        }
    }
}

impl Serialize for AdapterKind {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(self.as_str())
    }
}

impl<'de> Deserialize<'de> for AdapterKind {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let s = String::deserialize(deserializer)?;
        if s.trim().is_empty() {
            return Err(serde::de::Error::custom("adapter id must not be empty"));
        }
        Ok(AdapterKind::from_id(s))
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EventKind {
    SessionStart,
    PreToolUse,
    PermissionRequest,
    PostToolUse,
    PreInvocation,
    PostInvocation,
    Stop,
    Unknown,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ToolCategory {
    Read,
    Search,
    Command,
    FileWrite,
    FileDelete,
    Question,
    Mcp,
    Unknown,
}

/// Internal decision model decoupled from external agent wire formats.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Decision {
    /// Keep the host agent's native permission workflow without interference.
    Delegate,
    /// Approve this single invocation within what the host adapter supports.
    ApproveOnce,
    /// Deny this single invocation.
    DenyOnce,
    /// Ask the host to show its native prompt (respecting cached permissions).
    RequireNativePrompt,
    /// Ask the host to force a fresh native prompt (ignoring cached permissions).
    RequireFreshNativePrompt,
}

/// UI-submitted approval intent.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ApprovalAction {
    ApproveOnce,
    DenyOnce,
    Delegate,
    RequireNativePrompt,
    RequireFreshNativePrompt,
}

impl ApprovalAction {
    pub fn into_decision(self) -> Decision {
        match self {
            ApprovalAction::ApproveOnce => Decision::ApproveOnce,
            ApprovalAction::DenyOnce => Decision::DenyOnce,
            ApprovalAction::Delegate => Decision::Delegate,
            ApprovalAction::RequireNativePrompt => Decision::RequireNativePrompt,
            ApprovalAction::RequireFreshNativePrompt => Decision::RequireFreshNativePrompt,
        }
    }
}

/// Explicit per-event host capabilities reported by an adapter.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
pub struct Capabilities {
    pub can_approve_once: bool,
    pub can_deny_once: bool,
    pub can_require_native_prompt: bool,
    pub can_require_fresh_native_prompt: bool,
    pub approve_may_reprompt_natively: bool,
    pub is_native_gate: bool,
}

impl Capabilities {
    pub fn supports(&self, decision: Decision) -> bool {
        match decision {
            Decision::Delegate => true,
            Decision::ApproveOnce => self.can_approve_once,
            Decision::DenyOnce => self.can_deny_once,
            Decision::RequireNativePrompt => self.can_require_native_prompt,
            Decision::RequireFreshNativePrompt => self.can_require_fresh_native_prompt,
        }
    }

    pub fn allowed_actions(&self, allow_approve: bool) -> Vec<ApprovalAction> {
        let mut actions = Vec::new();
        if allow_approve && self.can_approve_once {
            actions.push(ApprovalAction::ApproveOnce);
        }
        if self.can_deny_once {
            actions.push(ApprovalAction::DenyOnce);
        }
        actions.push(ApprovalAction::Delegate);
        if self.can_require_native_prompt {
            actions.push(ApprovalAction::RequireNativePrompt);
        }
        if self.can_require_fresh_native_prompt {
            actions.push(ApprovalAction::RequireFreshNativePrompt);
        }
        actions
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn open_agent_and_adapter_ids_roundtrip_flat_strings() {
        let known: AgentKind = serde_json::from_str("\"codex\"").unwrap();
        assert_eq!(known, AgentKind::Codex);
        assert_eq!(serde_json::to_string(&known).unwrap(), "\"codex\"");

        let custom: AgentKind = serde_json::from_str("\"claude_code\"").unwrap();
        assert_eq!(custom, AgentKind::Custom("claude_code".into()));
        assert_eq!(serde_json::to_string(&custom).unwrap(), "\"claude_code\"");

        let adp: AdapterKind = serde_json::from_str("\"claude-code-v1\"").unwrap();
        assert_eq!(adp, AdapterKind::Custom("claude-code-v1".into()));
        assert_eq!(serde_json::to_string(&adp).unwrap(), "\"claude-code-v1\"");
    }
}
