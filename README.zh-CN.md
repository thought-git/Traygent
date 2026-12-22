<p align="center">
  <img src="assets/icons/Traygent-256.png" alt="Traygent" width="96" height="96" />
</p>

<p align="center">
  <a href="README.md">English</a> |
  <strong>简体中文</strong> |
  <a href="README.zh-TW.md">繁體中文</a> |
  <a href="README.ja-JP.md">日本語</a> |
  <a href="README.ko-KR.md">한국어</a>
</p>

# Traygent (v1.0.1)

> 面向 Windows 11 的任务栏左侧 AI Agent 效率小组件，支持实时状态提醒、快捷审批、交互式问答与一键切窗 —— 采用 **Rust**（`dock-hub` / `dock-ctl` / 独立适配器）+ **WinUI 3**（`Traygent.UI`）构建。

---

## 核心特性

- **任务栏左侧原生融合胶囊**：以 `WS_CHILD` 挂载至 `Shell_TrayWnd`，支持居中/左对齐任务栏、小组件避让、自动隐藏 0ms 原生跟随与 0% 空闲 CPU，兼容 TranslucentTB 与高 DPI。
- **快捷审批与问答浮窗**：无需切换窗口即可审批、拒绝、回复多选/自定义问答或进行高风险两阶段复核；支持在任意对话卡片上通过**二次确认**开启「本次对话内自动通过所有确认」（对话完成或重启后自动关闭）。
- **本体与组件解耦 + 在线更新与冲突检测**：核心本体与 `.tgcomp` 组件包（`agent-adapter` 与 `locale-pack`）分离分发；内置应用本体与组件更新检查，并自动检测 `min_core_version` 与 `protocol_version` 版本冲突。
- **多语言与社区扩展**：首次启动默认跟随系统语言（非中/英文自动降级为英文）；内置简体中文与英文，并支持从组件库一键安装繁中、日、韩、德、法、西、意、葡、俄等语言包。

---

## 组件库与社区贡献

- **官方与社区组件库**：[thought-git/Traygent-Registry](https://github.com/thought-git/Traygent-Registry)
  - 已收录官方 Agent 适配组件（`Antigravity`、`Codex`、`DeepSeek Harness`）以及 9 个扩展语言包（`zh-TW`、`ja-JP`、`ko-KR`、`de-DE`、`es-ES`、`fr-FR`、`it-IT`、`pt-BR`、`ru-RU`）。
  - > **翻译说明**：扩展语言包及多语言文档均由 **AI 辅助生成**，仅供参考；如发现表述不准确或有更地道的译法，欢迎随时前往 [Traygent-Registry](https://github.com/thought-git/Traygent-Registry) 或本仓库提交 PR 协助改进！
- 如需自行编写 Agent 适配组件或语言包，请参阅完整开发文档 [docs/COMPONENT_SDK.md](docs/COMPONENT_SDK.md)。

---

## 现存已知限制

- **仅在开启「自动隐藏任务栏」时存在**（关闭自动隐藏则无此现象）：
  - 通过鼠标移至屏幕底边呼出任务栏后再点击胶囊，浮窗内操作时任务栏保持展开；
  - 按 `Win` 键呼出开始菜单后再点击任务栏/胶囊，Windows 11 资源管理器原生会触发一次自动隐藏收起/回弹（即使不运行 Traygent 亦然），打开浮窗后任务栏会自动收回（浮窗位置保持正常）。Traygent 坚持不向 `explorer.exe` 注入 DLL 以保障系统稳定性。
- **宿主协议依赖**：依赖各 AI Agent 公开的 Hook/插件机制，宿主大版本更新后可在「设置 → 组件与更新」中升级对应适配组件。

---

## 安全警告与免责声明

- 高风险操作请务必核对完整命令与目标路径；开启「高风险操作免勾选确认」或对话卡片上的「本次对话内自动通过所有确认」会跳过人工逐项复核，请仅在可信工作区审慎使用。
- 社区语言包为纯静态 JSON；社区 Agent 适配组件包含可执行文件，请仅从可信来源导入并核验 SHA-256。
- 本软件依据 [MIT 协议](LICENSE) 按“现状（AS-IS）”开源提供，作者及贡献者不对因使用本软件、自动放行、误操作、第三方 Agent 或社区组件造成的任何数据丢失或系统损害承担责任。
