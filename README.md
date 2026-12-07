# ChatGptBridge

ChatGptBridge는 등록한 Windows 프로젝트의 파일을 ChatGPT의 사용자 지정 MCP 연결에서 읽고, 로컬에서 수정 권한을 켠 프로젝트의 파일을 편집할 수 있게 합니다. 개인 프로젝트이며 OpenAI 공식 제품 또는 제휴 서비스가 아닙니다.

## 시작하기

1. Windows 11 x64에서 [GitHub Releases](https://github.com/wooaktkfn/ChatGptBridge/releases)의 Windows ZIP 또는 Router/Desktop 설치 파일과 SHA256 목록을 받습니다.
2. [새 PC 설치 가이드](docs/NEW-PC-SETUP.ko.md)에 따라 Secure MCP Tunnel 또는 공개 HTTPS 중 지원되는 모드를 설정합니다.
3. 등록과 연결 승인 후 빈 합성 프로젝트에서 도구 검색, 읽기, 명시적 쓰기 동의와 해시 검증을 수행합니다.

파일 본문과 검색 응답은 Desktop에서 Router로, 이어서 OpenAI로 전달될 수 있습니다. 프로젝트 등록 직후에는 읽기 전용입니다. 전체 드라이브와 업무 비밀을 등록하지 마세요.

## MCP 도구

| 기능 | 도구 |
|---|---|
| 프로젝트 및 검색 | `list_projects`, `project_info`, `list_files`, `find_files`, `search_text` |
| 읽기 | `read_file`, `read_file_range` |
| 설치물 메타데이터 | `get_file_info`, `inspect_pe`, `inspect_revit_addins`, `inspect_package`, `compare_artifacts` |
| 수정과 결과 확인 | `create_file`, `replace_text`, `write_file`, `get_operation_status` |

텍스트는 파일당 최대 128 MiB를 읽으며 부분 수정 대상은 32 MiB까지입니다. 기본 읽기 응답은 64 KiB, 최대 응답 및 편집 입력은 128 KiB UTF-8입니다. 부분 수정 시 전체 파일 SHA-256과 읽기 영수증을 사용합니다. 바이너리 분석은 등록 루트 내부의 제한된 메타데이터와 해시를 읽습니다. 파일 실행, 설치, 셸 명령, 삭제는 지원하지 않습니다.

## 개발

Windows 11 x64와 PowerShell 7, .NET SDK 10.0.404, 설치 파일 생성 시 NSIS가 필요합니다.

```powershell
pwsh -NoProfile -File scripts/Preflight.ps1
pwsh -NoProfile -File scripts/QualityGate.ps1 -Package
```

릴리스는 미서명 검토용입니다. 독립 클린 PC 및 계정 실서비스 상태와 구성 전제조건은 [검증 상태](docs/QUALITY-GATE.ko.md)를 참고하세요.

## 소스 계보

LocalPilot 계열의 Contracts, Core, MCP 및 파일 작업 전송 계층과 16개 도구 회귀를 기준으로 삼았습니다. PersonalPilot 계열의 공개 OAuth/CIMD, 기기 활성화, Caddy 운영 및 설치 구성을 병합했습니다. 설치/상태/IPC 식별자를 ChatGptBridge로 통일하고 별도 포트를 사용합니다. 외부 도구와 제3자 조건은 [의존성 목록](docs/DEPENDENCIES.ko.md)에 있습니다.
