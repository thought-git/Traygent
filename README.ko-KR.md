<p align="center">
  <img src="assets/icons/Traygent-256.png" alt="Traygent" width="96" height="96" />
</p>

<p align="center">
  <a href="README.md">English</a> |
  <a href="README.zh-CN.md">简体中文</a> |
  <a href="README.zh-TW.md">繁體中文</a> |
  <a href="README.ja-JP.md">日本語</a> |
  <strong>한국어</strong>
</p>

> *이 문서와 확장 언어 팩은 AI의 도움을 받아 참고용으로 생성되었습니다. 번역 오류나 어색한 표현을 발견하시면 언제든 Pull Request로 개선해 주세요!*

# Traygent (v1.0.2)

> Windows 11 작업 표시줄 왼쪽 영역에 상주하여 여러 AI 코딩 에이전트(Antigravity, Codex, DeepSeek Harness 등)의 알림, 승인, 질의응답, 창 전환을 빠르게 처리하는 경량 유틸리티입니다 (**Rust** + **WinUI 3** 기반).

## 주요 기능
- **작업 표시줄 네이티브 캡슐**: `Shell_TrayWnd` 자식 창 방식으로 자동 숨기기 0ms 동기화, 유휴 CPU 0%, 가운데 정렬 아이콘 자동 회피를 지원합니다.
- **빠른 승인 및 질의응답 플라이아웃**: 작업 창을 전환하지 않고 명령 승인·거부, 객관식/직접 입력 응답, 고위험 2단계 검토가 가능합니다. 대화 카드에서 **2단계 확인**으로 「이 대화 내 모든 확인 자동 승인」(대화 완료 또는 재시작 시 자동 해제)을 켤 수 있습니다.
- **컴포넌트 레지스트리 및 업데이트/충돌 검사**: [thought-git/Traygent-Registry](https://github.com/thought-git/Traygent-Registry)와 연동되어 앱 본체 및 `.tgcomp` 컴포넌트 업데이트와 버전/프로토콜 충돌을 자동으로 검사합니다.
- **다국어 지원**: 첫 실행 시 시스템 언어를 따르며(중국어/영어 외 언어는 자동으로 영어 폴백), 설정에서 한국어 포함 9개 언어 팩을 간편하게 설치할 수 있습니다.

## 알려진 제한 사항, 보안 경고 및 면책 조항
- **작업 표시줄 자동 숨기기가 켜진 경우에만 해당**: 화면 하단 호버로 여는 일반 사용은 정상 동작하며, `Win` 키(시작 메뉴) 후 작업 표시줄/캡슐을 클릭하면 Windows 11 Explorer 기본 동작으로 작업 표시줄이 숨겨집니다(안정성을 위해 `explorer.exe` 인젝션은 사용하지 않습니다).
- 자동 승인 및 고위험 체크 생략 기능은 수동 검토를 건너뛰므로 신뢰할 수 있는 작업 공간에서만 주의해서 사용해 주세요. 본 소프트웨어는 [MIT 라이선스](LICENSE)에 따라 "있는 그대로(AS-IS)" 제공됩니다.
- 컴포넌트 제작 가이드는 [docs/COMPONENT_SDK.md](docs/COMPONENT_SDK.md)를 참고하세요.
