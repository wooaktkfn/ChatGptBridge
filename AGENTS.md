# ChatGptBridge 작업 지침

이 저장소만 체크아웃하면 개발과 패키징에 필요한 프로젝트 소스가 확보된다. 운영 상태와 외부 도구는 기기별로 별도 준비한다.

- Contracts는 MCP 및 WSS 계약, Core는 파일 정책과 I/O, LocalShared는 기기 상태와 전송, LocalRouter는 인증과 MCP, LocalDesktop은 사용자 동의와 WPF UI를 담당한다.
- 등록된 workspace_id, 기본 읽기 전용, NTFS 경로 격리, receipt와 전체 해시, 수정 전 백업, 원자적 교체, operation status를 유지한다. 바이너리 파서는 읽기 전용이며 대상 실행을 금지한다.
- `pwsh -File scripts/QualityGate.ps1`로 restore/build/test와 패키징 구성 검사를 실행한다. `-Package`로 설치물, `-CaddyPath <공식 검증된 exe>`로 프록시 테스트를 추가한다.
- 새 PC에서는 [설치 가이드](docs/NEW-PC-SETUP.ko.md)를 읽고 Preflight, 설치 또는 빌드, 개인 모드 구성, 기기 등록, 합성 프로젝트 검증 순으로 진행한다.
- 계정 로그인과 연결·권한 동의, 공인 DNS/방화벽, 루트 CA 신뢰, 사용자 비밀 입력은 해당 사용자의 승인을 받아 진행한다. 이전 PC의 상태·키·프로필을 복사하지 않는다. 운영 Secrets, DB, 로그 또는 내부 프로젝트는 저장소와 릴리스에 넣지 않는다.
- 업데이트 전 해당 ChatGptBridge Router와 Desktop을 정지하고, 패키지 해시를 확인한 다음 앱 파일만 교체한다. 상태와 데이터는 계속 개인 PC에 둔다.
