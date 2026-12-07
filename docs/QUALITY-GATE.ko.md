# Quality Gate

이 문서는 검토용 빌드의 상태를 기록합니다. 자세한 결과는 Actions와 릴리스 기록을 참고하세요.

| 범위 | 상태 |
|---|---|
| 통합 구현 및 자동 기능·보안 시험 | PASS. Core 222, Local 127. 테스트 서버에서 두 모드의 도구 검색 확인. |
| 패키징, Desktop 시작, Caddy 백엔드 TLS | 검증 스크립트와 릴리스의 정확한 범위 참조 |
| Windows 로컬 설치, 동일 버전 재설치, 제거 | 유니코드 경로와 사용자 fixture 보존을 시험. 별도 PC/재부팅은 미실행. |
| Clean Windows 빌드·패키징 | Actions에서 검증 |
| 별도 PC의 실설치·재부팅·제거 | NOT_RUN |
| 개인 ChatGPT OAuth, 실 DNS/TLS, 신규 Tunnel UAT | NOT_RUN |

`scripts/QualityGate.ps1`는 잠금 기반 복원, Release 빌드, Core/Local 회귀와 패키징 구성 시험을 실행합니다. `-Package`는 NSIS URI 레지스트리 fixture, 자체 포함 패키지 및 Desktop 시작 스모크를 포함합니다. 검증된 Caddy를 제공하면 실제 Caddy와 Router 간 TLS를 검사합니다. 사용자 계정과 업무 프로젝트를 시험에 사용하지 않습니다. `-InstallSmoke`는 다른 ChatGptBridge 설치가 없는 테스트 사용자에서만 실제 앱 등록을 임시 생성하고 제거합니다.
