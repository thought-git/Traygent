# Traygent 架构决议（V1）

## 核心原则

1. **双进程常驻 + 按需短命 CLI**：`dock-hub.exe`（Rust 唯一审批仲裁中心）、`Traygent.exe`（M3 C# `.NET 10 LTS` + WinUI 3 + Win32/Direct2D）、`dock-hook.exe`（Rust 同步轻量 CLI，无 Tokio/SQLite）。
2. **内部决策与外部协议分离**：Hub 只处理 `Decision::{Delegate, ApproveOnce, DenyOnce, RequireNativePrompt, RequireFreshNativePrompt}`，外部格式由 `dock-adapters` 独占转换；不支持的能力必须显式返回 `Unsupported`。
3. **双 Named Pipe 安全隔离**：
   - `\\.\pipe\Traygent.v1.<scope>.hook`（多实例并发短连接，禁止提交审批）
   - `\\.\pipe\Traygent.v1.<scope>.ui`（长连接快照 + `hub_epoch + seq` 增量流 + 提交审批意图）
   - `PIPE_TYPE_BYTE` + `u32 LE` 长度前缀 UTF-8 JSON；Logon SID DACL + `PIPE_REJECT_REMOTE_CLIENTS` + `FILE_FLAG_FIRST_PIPE_INSTANCE`。
4. **高危二阶段挑战**：Hub 为权威风险判定者；高危请求必须经过 `approval.review_begin` → 一次性 `review_nonce`（绑定连接/请求/版本/风险码）→ `approval.decide`，杜绝前端跳步或伪造。
5. **Hook 独立硬截止**：基于 `GetTickCount64()` 单调时钟，30s 宿主配置下 Hook 硬截止 28s、Hub 27s、UI 26.5s；Hub 离线/卡死或 UI 离线时有界快速降级，绝不拖死宿主 Agent。
6. **低危无感委托**：已验证工作区内普通只读工具默认 `P0 Ignore`（0 审批卡片）；高危规则优先级始终高于任何白名单与 `NativeGate`。
7. **数据目录约定**：安装版默认存储在 `%LOCALAPPDATA%\Traygent`，便携版（含 `portable.flag`）存储在 `.\data`，并支持 `TRAYGENT_DATA_DIR` 重定向。
