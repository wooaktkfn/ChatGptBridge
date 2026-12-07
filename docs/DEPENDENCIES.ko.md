# 의존성 및 취득

| 구성 요소 | 취득 및 확인 |
|---|---|
| .NET 10 SDK | [공식 설치](https://dotnet.microsoft.com/download/dotnet/10.0). global.json은 10.0.404를 고정. SDK를 업데이트할 때 런타임 고지와 Quality Gate를 함께 갱신. 빌드 시 NuGet 잠금 파일 검증. Windows x64 self-contained 사용자 배포물에는 SDK 불필요. |
| NSIS | [NSIS 3.12](https://nsis.sourceforge.io/Download), 설치 파일 빌드 전용. 원 배포자의 라이선스와 예외는 고지를 참조. |
| Caddy | [공식 v2.11.9 Windows amd64](https://github.com/caddyserver/caddy/releases/tag/v2.11.9). 검증에 사용한 ZIP SHA-256은 `ad93112d335ee687100c4c9f11bced16ca590377976b7fe7883882b9e797e472`. Apache-2.0. 공개 HTTPS 모드 또는 프록시 시험용. |
| OpenAI tunnel-client | [공식 릴리스](https://github.com/openai/tunnel-client/releases/latest)에서 Windows amd64 ZIP과 같은 릴리스의 SHA256SUMS.txt 및 라이선스 고지 확인. 검증한 공식 v0.0.22 ZIP SHA-256은 `20dc25781971fdb99e6fe60fcdd154f1f1b49f4159438f5f63bb0e5e685727b1`. 그 ZIP에서 푼 Windows x64 exe의 SHA-256은 `db5a5320d34e958df3622c10f3c5419cc87fdfcef4d902eb242fb2649c14107d`. Apache-2.0. Secure MCP Tunnel 모드에서만 필요. |

Caddy와 tunnel-client를 제품 ZIP 및 Installer에 내장하지 않습니다. 외부 바이너리 경로를 지정하기 전 공식 배포 ZIP과 해시를 대조하세요.
