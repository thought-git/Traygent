# Agent Adapter 能力矩阵（V1）

| 内部决策 / 能力 | Antigravity (`antigravity-v1`) | Codex `PermissionRequest` (`codex-v1`) | Codex `PreToolUse` (`codex-v1`) | DeepSeek Harness Claude Bridge (`dsh-claude-v1`) | DeepSeek Harness Codex Bridge (`dsh-codex-v1`) |
|---|---|---|---|---|---|
| 观察工具前 (`PreToolUse`) | 支持 | N/A | 支持 | 支持 | 支持 |
| 原生待审批事件 (`NativeGate`) | 否（仅 `PreToolUse`） | **是（首选完整闭环）** | 否 | 支持（视事件） | 否 |
| `Delegate` | `{}` | `{}` | `{}` | `{}` | `{}` |
| `ApproveOnce` | `{"decision":"allow"}`（仍可能触发原生确认） | `{"decision":{"behavior":"allow"}}` | **Unsupported** | `{"decision":"allow"}` | **Unsupported** |
| `DenyOnce` | `{"decision":"deny","reason":...}` | `{"decision":{"behavior":"deny","message":...}}` | `{"permissionDecision":"deny","reason":...}` | exit code `2` + stderr | exit code `2` + stderr |
| `RequireNativePrompt` | `{"decision":"ask","reason":...}` | `{}`（回退原生） | **Unsupported** | `{"decision":"ask","reason":...}` | **Unsupported** |
| `RequireFreshNativePrompt` | `{"decision":"force_ask","reason":...}` | **Unsupported** | **Unsupported** | **Unsupported** | **Unsupported** |
| 完成态 (`Stop`) | `terminationReason` + `fullyIdle`（`false` 不标彻底完成） | 轮次完成 | 轮次完成 | 事件映射（待 M2 实测） | 事件映射（待 M2 实测） |
