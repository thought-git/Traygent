# Traygent 组件编写指南 / Community Component SDK (v1)

Traygent 采用**本体与组件解耦架构**：核心程序（`Traygent.exe` + `dock-hub.exe` + `dock-ctl.exe`）负责任务栏胶囊、审批/问答浮窗、安全策略与 IPC 调度；两类扩展能力均以标准 **`.tgcomp`**（ZIP 封装 + `manifest.json` + SHA-256 校验）独立分发、支持热安装与一键回滚：

| 组件类型 (`kind`) | 用途 | 是否含可执行代码 | 生效方式 |
| :--- | :--- | :--- | :--- |
| **`locale-pack`** | 新增界面语言翻译（如 `ja-JP`、`ko-KR`、`zh-TW`、`de-DE` 等） | 否（纯静态 JSON） | 导入后立即热切换，无需重启；缺失键自动回退 `en-US` |
| **`agent-adapter`** | 接入新的 AI Agent（图标、窗口识别/深链、Hook/插件桥接） | 是（独立二进制或宿主插件） | 导入后自动注册组件，按宿主机制生效 |

---

## 一、编写多语言组件包 (`kind: "locale-pack"`)

> 语言跟随规则：首次启动默认使用 **系统默认**（`system`）。解析优先级为：已安装的精确匹配 `locale-pack` → `zh-*` 使用内置 `zh-CN` → 其余所有系统语言自动降级为内置 `en-US`。

### 1. 目录结构

```text
locale-ja-JP/
├── manifest.json       # 组件元数据（必填）
└── strings.json        # 翻译词条键值对（必填，UTF-8）
```

### 2. `manifest.json` 示例与字段说明

```json
{
  "schema_version": 1,
  "kind": "locale-pack",
  "id": "ja-JP",
  "display_name": "Japanese",
  "version": "1.0.0",
  "author": "Your Name / GitHub Handle",
  "trust_tier": "community",
  "description": "Japanese UI translation for Traygent",
  "homepage": "https://github.com/your-name/traygent-locale-ja-jp",
  "min_core_version": "0.1.0",
  "locale": {
    "code": "ja-JP",
    "native_name": "日本語",
    "fallback": "en-US",
    "strings_file": "strings.json"
  }
}
```

- `id` 与 `locale.code`：保持一致，遵循 BCP-47 语言标签（如 `ja-JP`、`zh-TW`、`ko-KR`）。
- `locale.native_name`：在设置页语言选择器中显示的名称（如 `日本語`、`繁體中文`）。
- `locale.strings_file`：相对路径，默认 `"strings.json"`。

### 3. 编写 `strings.json`

1. 复制仓库内置英文模板 [`ui/Traygent.UI/Locales/en-US.json`](../ui/Traygent.UI/Locales/en-US.json)（也可对照 [`zh-CN.json`](../ui/Traygent.UI/Locales/zh-CN.json)）为 `strings.json`。
2. 仅翻译 JSON 的 **value**，**不要修改 key**。
3. 严格保留格式化占位符 `{0}`、`{1}`（如 `"已锁定 {0} · {1}"`）及 Win32 文件筛选器里的 `|` 分隔符。
4. 允许增量翻译：未翻译或遗漏的键在运行时会自动回退到 `en-US`，不会崩溃或显示空白。

### 4. 本地校验、打包与安装测试

```powershell
# 1. 校验 manifest.json 与 strings.json 结构
dock-ctl.exe component validate .\locale-ja-JP

# 2. 打包为标准 .tgcomp 文件
dock-ctl.exe component pack .\locale-ja-JP --out .\ja-JP-1.0.0.tgcomp
```

在 Traygent 中打开 **设置 → 组件与更新 → 导入 `.tgcomp`** 选择 `ja-JP-1.0.0.tgcomp`，随后在 **语言包** 标签点击「立即使用」或前往 **设置 → 外观 → 语言** 切换即可实时生效。

> 调试小技巧：开发翻译期间可直接将临时 JSON 放到 `%LOCALAPPDATA%\Traygent\locales\<code >.json`（便携版为 `.\data\locales\`），优先级高于内置和已安装语言包。

---

## 二、编写 Agent 适配组件 (`kind: "agent-adapter"`)

### 1. 目录结构

```text
agent-myagent/
├── manifest.json                # 组件声明（必填）
├── assets/
│   ├── icon.png                 # 128x128 透明 PNG（默认/浅色任务栏）
│   └── icon-dark.png            # 可选：深色任务栏专用图标
└── payload/
    └── adapter-myagent.exe      # hook-adapter 模式的独立适配器二进制
    # 或 payload/myagent-plugin/ # host-plugin 模式的宿主插件目录
```

### 2. `manifest.json` 完整字段参考

```json
{
  "schema_version": 1,
  "kind": "agent-adapter",
  "id": "my_agent",
  "display_name": "My Agent",
  "version": "1.0.0",
  "author": "Your Name",
  "trust_tier": "community",
  "description": "PreToolUse / Stop bridge for My Agent",
  "homepage": "https://github.com/your-name/traygent-my-agent",
  "min_core_version": "0.1.0",
  "protocol_version": 1,
  "tested_host_versions": "My Agent 1.x",
  "accent_color": "#4E65FF",
  "assets": {
    "icon": "assets/icon.png",
    "icon_dark": "assets/icon-dark.png",
    "host_icon_candidates": [
      "%LOCALAPPDATA%\\Programs\\MyAgent\\resources\\icon.png"
    ]
  },
  "detect": {
    "exe_hints": [
      "%LOCALAPPDATA%\\Programs\\MyAgent\\MyAgent.exe"
    ],
    "config_dir": "%USERPROFILE%\\.myagent",
    "installed_markers": [
      {
        "file": "%USERPROFILE%\\.myagent\\hooks.json",
        "contains": "adapter-myagent"
      }
    ],
    "status_texts": {
      "missing": { "zh-CN": "未检测到 My Agent 插件", "en-US": "My Agent hook not detected" },
      "running": { "zh-CN": "已接入 · 应用运行中", "en-US": "Connected · Running" },
      "stopped": { "zh-CN": "已就绪 · 应用未启动", "en-US": "Ready · App not running" }
    }
  },
  "window_match": {
    "process_names": ["MyAgent.exe"],
    "identify_process_names": ["MyAgent.exe"],
    "identify_path_rules": [],
    "path_bonus_keywords": ["MyAgent"],
    "deep_link_template": "myagent://sessions/{session_id}",
    "wake_uri": "myagent://open",
    "supports_thread_deeplink": true
  },
  "bridge": {
    "mode": "hook-adapter",
    "adapter_id": "my-agent-v1",
    "entry": "payload/adapter-myagent.exe",
    "install_strategy": "custom",
    "post_install_notice": {
      "zh-CN": "安装完成，请按文档在宿主配置中启用 adapter-myagent.exe。",
      "en-US": "Installed. Wire adapter-myagent.exe in your host agent's hook config."
    }
  }
}
```

#### 核心字段说明

- **`id`**：全小写字母/数字/下划线唯一标识，必须与桥接发送给 `dock-hub` 的 `agent` 字段完全一致。
- **`assets`（图标发现优先级）**：
  1. 若配置了 `appx_family_prefix` + `appx_icon_*_relative`（MSIX/UWP 应用如 Codex），优先读取宿主包内原版图标；
  2. 若配置了 `host_icon_candidates`，优先读取本机已安装宿主的官方图标（并支持从运行中进程或卸载注册表回退提取）；
  3. 最终回退到组件自带的 `assets/icon.png` / `assets/icon-dark.png`。
- **`detect`**：用于在「设置 → Agent 接入状态」展示“已接入 / 未接入”，支持 `%USERPROFILE%`、`%LOCALAPPDATA%` 环境变量与通配符。
- **`window_match`**：
  - `process_names`：浮窗一键切窗时的目标进程优先级列表；若进程在后台托盘运行（无可见窗口），Traygent 会自动重新拉起该运行中的可执行文件触发单实例恢复；
  - `identify_process_names` / `identify_path_rules`：用户主动切回 Agent 窗口时自动消除胶囊闪烁与未读状态；
  - `deep_link_template`：支持 `{session_id}` 占位符直达指定对话；
  - `wake_uri`：无可见窗口且未运行时的协议唤醒兜底。
- **`bridge`**：
  - `mode`：`"hook-adapter"`（独立命令行进程，由宿主 Hook 拉起）或 `"host-plugin"`（宿主原生插件目录，如 DeepSeek Harness 的 Cordis 插件）；
  - `install_strategy`：内置策略包括 `antigravity_plugin`、`merge_codex_hooks`、`dsh_cordis_plugin`；社区新 Agent 设为 `"custom"` 并在 `post_install_notice` 中提示用户配置宿主 Hook 路径即可（安装目录固定在 `%LOCALAPPDATA%\Traygent\components\agent-adapter\<id>\<version>\`）。

### 3. `dock-hub` Named Pipe 协议 v1 接入规范

所有适配器通过本地 Windows Named Pipe 与 `dock-hub` 通信：

- **管道名**：`\\.\pipe\Traygent.v1.<LogonSID>.hook`（`<LogonSID>` 为当前 Windows 登录会话 SID，将 `-` 转为 `_`；调试/指定 scope 时为 `Traygent.v1.<scope>.hook`）。
- **帧格式**：`[4 字节小端 u32 长度][UTF-8 JSON Envelope]`，单帧上限 1 MiB。
- **Envelope 结构**：

```json
{
  "v": 1,
  "type": "hook_submit",
  "message_id": "uuid-v4",
  "payload": {
    "event": {
      "event_id": "uuid-v4",
      "agent": "my_agent",
      "adapter": "my-agent-v1",
      "event_kind": "pre_tool_use",
      "session_id": "conv-123456",
      "native_call_id": "call-01",
      "workspace_root": "E:\\Projects\\Demo",
      "cwd": "E:\\Projects\\Demo",
      "project_label": "Demo",
      "tool": {
        "name": "run_command",
        "category": "command",
        "command": "npm test",
        "target_paths": [],
        "questions": [],
        "summary": "npm test",
        "is_mcp": false,
        "bypass_sandbox": false,
        "oversized": false,
        "args_valid": true
      },
      "capabilities": {
        "can_approve_once": true,
        "can_deny_once": true,
        "can_require_native_prompt": true,
        "can_require_fresh_native_prompt": false,
        "approve_may_reprompt_natively": false,
        "is_native_gate": false
      }
    },
    "deadline_tick_ms": 123456789,
    "remaining_ms": 60000
  }
}
```

- **支持的 `event_kind`**：`session_start`、`pre_tool_use`、`permission_request`、`post_tool_use`、`stop`。
- **支持的 `tool.category`**：`read`、`search`、`file_write`、`file_delete`、`command`、`mcp`、`question`、`unknown`。
- **Hub 返回消息**：先返回 `hook_accepted`（若需人工审批），用户决定后返回 `hook_result`，其 `decision` 为 `approve_once`、`deny_once`、`delegate`、`require_native_prompt` 或 `require_fresh_native_prompt`（问答类回复携带在 `custom_reason` 中）。
- **必须遵守 Fail-Open 安全兜底**：
  1. 严格限制 stdin 读取大小与总等待超时；
  2. 当 `dock-hub` 未运行、管道连接失败或超时时，必须立即返回宿主原生的“委托/默认行为”（不阻塞、不误放行高风险操作）。
  3. 参考官方实现：[`core/crates/dock-adapters/src/`](../core/crates/dock-adapters/src/)（Rust 适配器）与 [`integrations/dsh-traygent/lib/index.js`](../integrations/dsh-traygent/lib/index.js)（Node.js 宿主插件）。

### 4. 校验、打包与发布自定义源

```powershell
# 校验组件目录
dock-ctl.exe component validate .\agent-myagent

# 打包为 .tgcomp
dock-ctl.exe component pack .\agent-myagent --out .\dist\my_agent-1.0.0.tgcomp

# 可选：为多个 .tgcomp 生成社区仓库索引 registry.json（含自动计算 SHA-256）
dock-ctl.exe component build-registry `
  --dir .\dist `
  --base-url https://github.com/your-name/traygent-components/releases/download/v1.0.0 `
  --out .\dist\registry.json
```

用户可通过两种方式安装你的组件：
1. **离线导入**：设置 → 组件与更新 → 导入 `.tgcomp`；
2. **自定义在线源**：设置环境变量 `TRAYGENT_REGISTRY_URL=https://.../registry.json` 后在应用内一键检查更新与安装。

---

## 五、外观主题包（`theme-pack`）与功能扩展包（`extension-pack`）

自 `v1.0.2` 起，Traygent 开放四类标准 `.tgcomp` 组件（统一支持 `init` / `validate` / `test` / `watch` / `doctor` / `pack` / 安装 / 更新 / 回滚 / 卸载）：

### 5.1 外观主题包（`theme-pack`，支持自定义配色与背景图片，零代码执行）

目录结构：
```text
theme-mytheme/
  manifest.json
  theme.json
  assets/
    bg.png        # 可选：.png / .jpg / .jpeg / .webp，单文件 <= 8 MiB，禁止 .. 路径穿越
```

`manifest.json`：
```json
{
  "schema_version": 1,
  "kind": "theme-pack",
  "id": "ocean_glass",
  "display_name": "Ocean Glass",
  "version": "1.0.0",
  "author": "YourName",
  "trust_tier": "community",
  "min_core_version": "1.0.2",
  "theme": {
    "theme_file": "theme.json",
    "base_mode": "dark",
    "preview_accent": "#2AA8FF"
  }
}
```

`theme.json`（支持颜色与图片字段）：
```json
{
  "name": "Ocean Glass",
  "flyout_background": "#FF0B1324",
  "card_background": "#FF121E36",
  "card_border": "#FF253A63",
  "accent": "#FF2AA8FF",
  "background_image": "assets/bg.png",
  "background_image_opacity": 0.25,
  "background_image_stretch": "UniformToFill"
}
```
> 浮窗背景图采用 `FileShare.ReadWrite | FileShare.Delete` 内存加载，绝不锁定磁盘文件；在「组件管理 → 外观」中可一键启用或恢复默认外观。

### 5.2 功能扩展包（`extension-pack`，开放全生命周期接入点）

`manifest.json`：
```json
{
  "schema_version": 1,
  "kind": "extension-pack",
  "id": "webhook_notify",
  "display_name": "Webhook Notifier",
  "version": "1.0.0",
  "author": "YourName",
  "trust_tier": "community",
  "min_core_version": "1.0.2",
  "protocol_version": 1,
  "extension": {
    "capabilities": ["on_turn_complete", "on_turn_error"],
    "entry": "payload/handler.ps1",
    "config_file": "config.json"
  }
}
```

开放的标准扩展能力（`extension.capabilities`）：
| 能力名 | 触发时机 / 用途 |
| :--- | :--- |
| `on_session_start` | 对话开始时触发 |
| `on_pre_approval` | 收到待确认审批卡片时触发 |
| `on_approval_resolved` | 用户允许 / 拒绝 / 回复后触发 |
| `on_turn_complete`（兼容 `post_turn_hook`） | 对话完成时触发（附带项目、本轮消耗与剩余额度） |
| `on_turn_error` | 对话报错时触发 |
| `quota_provider` | 自定义额度 / 余额查询数据源 |
| `policy_rules` | 声明式自定义风险规则（纯 JSON，无代码执行） |
| `quick_action` | 浮窗 / 组件卡片自定义快捷动作 |
| `tray_menu_item` | 任务栏胶囊右键菜单自定义入口 |

> 执行安全边界：带 `entry`（支持 `.ps1` / `.js` / `.cmd` / `.exe`）的扩展通过 STDIN 接收标准化 JSON 事件，在后台线程限时 5 秒执行，绝不阻塞 UI。

---

## 六、内置组件调试器（`dock-ctl component` DevKit）

安装目录自带 `dock-ctl.exe` 提供一站式组件脚手架、校验、模拟事件回放、热重载监听与体检能力：

```powershell
# 1. 一键生成四类组件脚手架模板
dock-ctl.exe component init theme-pack my_theme --out .\my_theme
dock-ctl.exe component init extension-pack my_ext --out .\my_ext

# 2. 深度校验 manifest、图片格式/大小（<=8MiB）、防路径穿越与能力白名单
dock-ctl.exe component validate .\my_theme

# 3. 模拟真实事件回放测试（支持 stop / approval / error / start，输出耗时、退出码与 stdout）
dock-ctl.exe component test .\my_ext --event stop

# 4. 热重载监听：保存即自动校验并热同步到 Traygent 运行目录，无需重复打包导入
dock-ctl.exe component watch .\my_theme

# 5. 一键体检所有已安装组件（含冲突与缺失资产检测）
dock-ctl.exe component doctor
```
