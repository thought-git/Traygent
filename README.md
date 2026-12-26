<p align="center">
  <img src="assets/icons/Traygent-256.png" alt="Traygent" width="96" height="96" />
</p>

<p align="center">
  <strong>English</strong> |
  <a href="README.zh-CN.md">简体中文</a> |
  <a href="README.zh-TW.md">繁體中文</a> |
  <a href="README.ja-JP.md">日本語</a> |
  <a href="README.ko-KR.md">한국어</a>
</p>

# Traygent (v1.0.2)

> A lightweight Windows 11 taskbar-left efficiency widget for monitoring, approving, answering, and jumping across multiple AI coding agents — built with **Rust** (`dock-hub` / `dock-ctl` / standalone adapters) + **WinUI 3** (`Traygent.UI`).

---

## Features / 核心特性

- **Taskbar-Left Floating Capsule（任务栏左侧融合胶囊）**
  - Docks cleanly onto the empty left side of Windows 11's centered taskbar, tracking auto-hide glide smoothly and staying above `Shell_TrayWnd` (including Start Menu & TranslucentTB).
  - Real-time status indicators, breathing flash alerts, pending badge counter, drag-to-reorder icons, and auto-clear when switching back to the agent window.
- **Quick Approval & Interactive Question Flyout（快捷审批与问答浮窗）**
  - Approve, deny, reply to multi-choice/custom questions, or run two-phase high-risk review directly from the taskbar without context-switching.
  - Native Windows 11 Acrylic backdrop, Light/Dark/System theme, customizable notification chime & volume, per-agent independent flash/sound controls, Do Not Disturb, Privacy Mode, and history export (JSON / Markdown).
- **Decoupled Component Architecture（本体与组件分离架构）**
  - Core ships lightweight and stable; agent bridges (`Antigravity`, `Codex`, `DeepSeek Harness`, and community agents) and community language packs are packaged as independently versioned `.tgcomp` bundles with SHA-256 verification, atomic upgrades, and one-click rollback.
  - Built-in **简体中文** and **English** instant switching; community language packs (`locale-pack`) hot-load without restart.
- **Fail-Open Safety Design（安全兜底）**
  - Every hook adapter operates with bounded stdin/deadlines and fail-open fallback to the host agent's native UI if `dock-hub` is offline or timed out.

---

## Repository Layout

```text
├── core/                  # Rust workspace (dock-protocol, dock-ipc, dock-policy, dock-adapters, dock-hub, dock-hook, dock-ctl, dock-sim)
├── ui/Traygent.UI/       # WinUI 3 (.NET 10 / Windows App SDK) taskbar capsule & flyout
├── components/            # Official component manifests (agent-adapter / locale-pack spec)
├── integrations/          # Native host plugins (e.g., DeepSeek Harness Cordis plugin)
├── contracts/v1/          # Protocol v1 JSON schema & capability matrix
├── installer/             # Inno Setup 6/7 Windows installer script
├── scripts/               # Component packing & release build pipeline
└── docs/                  # Architecture notes & Community Component SDK
```

---

## Quick Build (Windows 11 x64)

### Prerequisites
- Windows 11 (x64)
- Rust toolchain (`stable-x86_64-pc-windows-msvc`)
- .NET 10 SDK + Windows App SDK workload
- Optional: Inno Setup 6/7 (`ISCC.exe`) for building `Setup.exe`

### Run Tests
```powershell
cd core
cargo test --workspace
```

### Build Core, Portable ZIP, Installer & Separated Components
```powershell
.\scripts\build-release.ps1 -Version "1.0.2"
```

Outputs are generated under `dist/`:
- `Traygent-v1.0.2-win-x64-Setup.exe` (when Inno Setup is installed)
- `Traygent-v1.0.2-win-x64-portable.zip` (portable mode with `portable.flag`)
- `components/*.tgcomp` + `components/registry.json`
- `SHA256SUMS.txt`

---

## Component Registry & Community Extensions / 组件库与社区扩展

- **Official & Community Component Registry**: [thought-git/Traygent-Registry](https://github.com/thought-git/Traygent-Registry)
  - Hosts official agent adapters (`Antigravity`, `Codex`, `DeepSeek Harness`) and community language packs (`zh-TW`, `ja-JP`, `ko-KR`, `de-DE`, `es-ES`, `fr-FR`, `it-IT`, `pt-BR`, `ru-RU`).
  - Traygent checks both **Core App updates** and **Component updates** (with automatic **version/protocol conflict detection**) directly inside **Settings → Check App & Component Updates** and **Components & Updates**.
  - **AI-Assisted Translation Notice**: The community language packs and non-English/Simplified-Chinese READMEs were generated with AI assistance for reference. If you notice any inaccuracies or unnatural phrasing, Pull Requests are warmly welcome at [Traygent-Registry](https://github.com/thought-git/Traygent-Registry)!
- Both new AI agent adapters (`kind: "agent-adapter"`) and additional UI languages (`kind: "locale-pack"`) use the exact same `.tgcomp` specification. See [docs/COMPONENT_SDK.md](docs/COMPONENT_SDK.md) and [CONTRIBUTING.md](CONTRIBUTING.md).

---

## Known Limitations / 现存已知限制

- **Windows 11 Auto-Hide Taskbar + `Win` Key (applies ONLY when Auto-Hide Taskbar is enabled / 仅在开启「自动隐藏任务栏」时存在)**:
  - **Normal flow**: Hovering the bottom edge to reveal the auto-hide taskbar and clicking the capsule keeps the taskbar expanded while interacting inside the flyout. (When Auto-Hide Taskbar is disabled, there is no issue at all.)
  - **`Win` key flow**: Pressing `Win` (opening Start Menu) and clicking the taskbar/capsule triggers Windows 11 Explorer's native auto-hide retract/bounce behavior (even without Traygent running) and lets the taskbar retract while keeping the flyout at its normal position. Traygent intentionally avoids injecting DLLs into `explorer.exe` to stay safe across Windows Updates.
- **Host Hook/Plugin Dependency**:
  - Integrations rely on each host agent's public hook/plugin API (`Antigravity`, `Codex`, `DeepSeek Harness`). Major host updates may require updating the corresponding `.tgcomp` adapter via **Settings → Components & Updates**.
- **Default Language Fallback**:
  - First launch uses **System Default** (`zh-*` → 简体中文, `en-*` → English, installed matching `locale-pack` → exact match, any other OS locale → automatically falls back to **English**).

---

## Security Warnings & Disclaimer / 安全警告与免责声明

- **High-Risk & Auto-Approve Caution / 高风险与自动放行警示**:
  - Always verify command text and target paths before approving high-risk actions (destructive commands, outside-workspace writes/deletes, sensitive paths).
  - Enabling **Skip high-risk confirmation checkbox** or per-conversation **Auto-approve all confirmations** (which requires two-step confirmation to enable and auto-disables when the conversation finishes or on restart) bypasses per-action review — use only in trusted workspaces.
- **Third-Party Components / 社区组件安全**:
  - `locale-pack` packages are pure static JSON; `agent-adapter` packages may contain executable adapters/plugins. Only install `.tgcomp` bundles from trusted sources and verify SHA-256 digests.
- **Disclaimer / 免责声明**:
  - Traygent is provided **"AS IS"** under the [MIT License](LICENSE), without warranty of any kind. The authors and contributors are not liable for any data loss, unintended command execution, or system damage resulting from using Traygent, auto-approval modes, third-party AI agents, or community components.

## License

[MIT](LICENSE)
