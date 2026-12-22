<p align="center">
  <img src="assets/icons/Traygent-256.png" alt="Traygent" width="96" height="96" />
</p>

<p align="center">
  <a href="README.md">English</a> |
  <a href="README.zh-CN.md">简体中文</a> |
  <a href="README.zh-TW.md">繁體中文</a> |
  <strong>日本語</strong> |
  <a href="README.ko-KR.md">한국어</a>
</p>

> *このドキュメントおよび拡張言語パックは AI の支援により生成された参考訳です。誤訳や不自然な表現を見つけた場合は、ぜひ Pull Request をお送りください！*

# Traygent (v1.0.1)

> Windows 11 タスクバー左側の空き領域に常駐し、複数の AI コーディングエージェント（Antigravity、Codex、DeepSeek Harness など）の通知・承認・質問応答・ウィンドウ切替を素早く行える軽量ツールです（**Rust** + **WinUI 3** 製）。

## 主な機能
- **タスクバー融合カプセル**：`Shell_TrayWnd` へのネイティブ子ウィンドウ統合により、自動非表示タスクバーに 0ms 同期・アイドル CPU 0%・中央揃えタスクバー回避を実現。
- **クイック承認＆質問フライアウト**：ウィンドウを切り替えずに承認・拒否・選択式質問への回答・高リスク操作の二段階レビューが可能。会話カード単位で**二段階確認**による「この会話の承認をすべて自動許可」（会話完了または再起動で自動解除）も利用可能。
- **コンポーネントレジストリと更新・競合チェック**：[thought-git/Traygent-Registry](https://github.com/thought-git/Traygent-Registry) と連携し、本体および `.tgcomp` コンポーネントのバージョン確認と互換性・競合チェックを実行。
- **多言語対応**：初回起動時はシステム言語に従い（中国語・英語以外は自動的に英語へフォールバック）、設定の「コンポーネントと更新」から日本語を含む 9 種類の言語パックを導入できます。

## 既知の制限・セキュリティ警告・免責事項
- **タスクバー自動非表示がオンの場合のみ**：画面下端ホバーで開く通常操作は問題ありませんが、`Win` キー（スタートメニュー）からタスクバー/カプセルをクリックすると Windows 11 Explorer 本来の挙動によりタスクバーが格納されます（安定性のため `explorer.exe` への DLL インジェクションは行いません）。
- 自動承認や高リスク確認スキップは手動確認を省略するため、信頼できるワークスペースでのみ慎重にご利用ください。本ソフトウェアは [MIT ライセンス](LICENSE) に基づき「現状のまま（AS-IS）」提供されます。
- コンポーネント作成手順は [docs/COMPONENT_SDK.md](docs/COMPONENT_SDK.md) をご覧ください。
