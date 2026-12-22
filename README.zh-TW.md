<p align="center">
  <img src="assets/icons/Traygent-256.png" alt="Traygent" width="96" height="96" />
</p>

<p align="center">
  <a href="README.md">English</a> |
  <a href="README.zh-CN.md">简体中文</a> |
  <strong>繁體中文</strong> |
  <a href="README.ja-JP.md">日本語</a> |
  <a href="README.ko-KR.md">한국어</a>
</p>

> *本文件由 AI 輔助生成，僅供參考；如發現翻譯錯誤或表達不佳之處，歡迎隨時提交 PR 協助改進！*

# Traygent (v1.0.1)

> 專為 Windows 11 打造的桌面工作列左側 AI Agent 效率小工具，支援即時狀態提醒、快速審批、互動式問答與一鍵切換視窗 —— 以 **Rust**（`dock-hub` / `dock-ctl` / 獨立介面卡）+ **WinUI 3**（`Traygent.UI`）建置。

## 核心特色
- **工作列左側原生融合膠囊**：掛載於 `Shell_TrayWnd`，支援置中工作列避讓、自動隱藏 0ms 跟隨與 0% 閒置 CPU。
- **快速審批與問答浮窗**：直接在工作列完成核准、拒絕、問答回覆與高風險兩階段複核；支援於對話卡片透過**二次確認**開啟「本次對話自動通過所有確認」（對話完成或重啟後自動關閉）。
- **元件庫與線上更新 / 版本衝突檢測**：整合 [thought-git/Traygent-Registry](https://github.com/thought-git/Traygent-Registry)，支援本體與 `.tgcomp` 元件更新檢查及版本衝突提示。
- **多語言支援**：首次啟動預設跟隨系統語言（非中/英文自動降級為英文），可於「元件與更新」一鍵安裝繁體中文及其他 8 種語言包（由 AI 輔助生成，歡迎提交 PR 潤飾）。

## 已知限制、安全警告與免責聲明
- 僅在開啟 Windows 11「自動隱藏工作列」時，按 `Win` 鍵開啟開始功能表後點擊工作列/膠囊會觸發 Explorer 原生收回動畫（Traygent 不注入 `explorer.exe` 以確保穩定性）；滑鼠移至螢幕底邊呼出工作列則完全正常。
- 高風險免勾選與自動通過功能會跳過逐項人工確認，請僅於可信工作區謹慎使用。本軟體依 [MIT 授權](LICENSE) 按「現狀（AS-IS）」提供，不承擔任何資料遺失或系統損害責任。
- 元件開發指南請見 [docs/COMPONENT_SDK.md](docs/COMPONENT_SDK.md)。
