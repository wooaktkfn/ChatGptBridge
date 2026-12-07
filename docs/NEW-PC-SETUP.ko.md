# Windows 11 x64 새 PC 설치

## 설치 및 점검

공식 릴리스에서 Windows ZIP 및 SHA256SUMS.txt를 내려받거나, `git clone https://github.com/wooaktkfn/ChatGptBridge.git` 후 저장소의 `AGENTS.md`를 읽습니다. 실행 전 `Get-FileHash -Algorithm SHA256 -LiteralPath <다운로드한 파일>` 결과를 릴리스 체크섬 파일과 비교합니다. 미서명 빌드는 조직 정책을 따릅니다.

- Portable ZIP은 사용자 소유 폴더에 풀고 `Desktop\ChatGptBridge.Local.exe`를 열 수 있습니다. 브라우저에서 Desktop을 여는 URI 등록은 Desktop Setup을 사용합니다. Portable 실행은 앱 내부에서 활성화 링크를 붙여넣습니다.
- Router/Desktop Setup을 설치하면 기본 위치는 각각 `%LOCALAPPDATA%\Programs\ChatGptBridgePersonalRouter`와 `%LOCALAPPDATA%\Programs\ChatGptBridgeLocal`입니다.
- 소스로 빌드할 때는 공식 .NET SDK와 NSIS, PowerShell 7을 설치한 뒤 다음을 실행합니다. ZIP만 필요하면 Build 스크립트에 `-PortableOnly`를 사용합니다.

```powershell
pwsh -NoProfile -File scripts/Preflight.ps1
pwsh -NoProfile -File scripts/QualityGate.ps1 -Package
```

아래 명령은 Router 바이너리가 있는 디렉터리에서 실행합니다. PowerShell 7의 Preflight에 표시되는 점유 포트나 기존 상태가 있으면 소유자를 확인하고 별도 구성을 사용합니다. 설정 스크립트가 요청할 때만 관리자 권한을 승인합니다. Preflight는 `-CaddyPath`, `-TunnelClientPath`로 지정한 외부 도구의 존재를 확인하고, `-CheckInternet`이면 GitHub·NuGet·OpenAI·ChatGPT의 TCP 443 연결을 점검합니다.

## 공개 HTTPS 모드

공인 DNS, 유효한 인증서를 발급받을 수 있는 인터넷 공개 HTTPS, 해당 네트워크의 운영 권한이 필요합니다. ChatGPT 계정이 사용자 지정 MCP와 사용하려는 도구 권한을 지원해야 합니다. Router 백엔드는 기본적으로 loopback에 바인딩합니다.

```powershell
$origin = 'https://bridge.example.com' # 본인이 관리하는 실제 공인 이름으로 교체
$caddy = 'C:\BridgeTools\caddy.exe' # 공식 ZIP과 해시를 확인한 경로
$state = Join-Path $env:LOCALAPPDATA 'ChatGptBridgePersonalRouter'
.\scripts\Configure-PublicRouter.ps1 -PublicUrl $origin -Initialize -CaddyPath $caddy
.\scripts\Control-PublicRouter.ps1 -Mode Install -CaddyPath $caddy
.\scripts\Control-PublicRouter.ps1 -Mode Start
```

이미 초기화한 PC는 `-Initialize`를 생략합니다. 이미 등록된 작업은 `Install`을 생략하고 `Start`를 사용합니다. 상태 점검은 `-Mode Status`, 종료는 `-Mode Stop`입니다. Router의 사설 CA를 Caddy가 검증하며 공개 쪽은 공인 TLS가 필요합니다.

두 번째 터미널에서 운영자 본인의 합성 테스트 신원용 24시간 링크를 만듭니다.

```powershell
.\ChatGptBridge.LocalRouter.exe activation-link --state $state --employee test-user --out (Join-Path $state 'activation-link.txt')
```

원래 링크를 Desktop의 활성화 링크 입력에 붙여넣고 Router 도메인과 등록 대상을 확인합니다. 링크는 등록 이전에 일회용 로그인 정보이므로 비공개로 전달하며 파일은 개인 상태 폴더에서 관리합니다. 브라우저의 열기 버튼은 앱을 여는 데 사용됩니다. ChatGPT에서 사용자 지정 MCP 서버 주소를 `$origin/mcp`로 입력하고 지원되는 경우 CIMD와 OAuth를 선택합니다. MFA나 계정 확인이 뜨면 본인이 진행합니다.

## Secure MCP Tunnel 모드

[OpenAI Secure MCP Tunnel](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels)에서 지원 워크스페이스 및 Platform 조직을 확인합니다. 신규 Tunnel 생성에는 Read + Manage, 런타임과 앱 연결에는 Read + Use가 필요합니다. 기존 기기의 Tunnel과 키를 공유하지 않습니다. Router의 OAuth 승인 화면은 로그인하는 브라우저에서 직접 접근할 수 있어야 합니다.

```powershell
$tunnelId = 'tunnel_…' # 새 Platform Tunnel ID
$tunnelExe = 'C:\BridgeTools\tunnel-client.exe'
$routerIp = '<이 PC의 사설 IPv4>'
$tunnelExeSha = '<공식 ZIP 확인 후 압축을 푼 exe의 SHA-256>'
$state = Join-Path $env:LOCALAPPDATA 'ChatGptBridgeLocalRouter'
.\scripts\Initialize-Router.ps1 -RouterIp $routerIp -TunnelId $tunnelId -TunnelClientPath $tunnelExe -TunnelClientSha256 $tunnelExeSha
.\scripts\Router-Control.ps1 -Mode Install
.\scripts\Router-Control.ps1 -Mode Status
```

루트 CA 신뢰와 새 Runtime API key 입력은 사용자 입력으로 진행합니다. CA 승인이나 키 입력 중 중단했다면 동일한 초기화 인자에 `-Resume`을 추가합니다. 같은 PC 구성에는 LAN 인바운드가 필요하지 않습니다. 피어 PC의 접속이 필요한 구성은 네트워크 관리자 승인 후 `Enable-RouterFirewall.ps1 -RouterIp $routerIp`로 사설망 범위에만 허용합니다. Router 포트는 54643, 로컬 Tunnel readiness는 8462입니다.

ChatGPT에서 Tunnel을 선택하고 실제 callback URL을 확인한 뒤 `set-oauth --callback <정확한 callback>`을 적용하고 Router를 재시작합니다. 정적 OAuth 등록에 필요한 ID와 비밀은 운영자 전용 로컬 콘솔의 `show-oauth`에서 확인하여 ChatGPT OAuth 설정 UI에 직접 입력합니다. 터미널 기록이나 채팅에 남기지 마세요. 새 기기 등록 파일은 다음과 같이 작성한 뒤 Desktop의 등록 파일 메뉴에서 불러옵니다.

```powershell
.\ChatGptBridge.LocalRouter.exe invite --employee test-user --out (Join-Path $state 'test-user.cgb')
```

## 합성 프로젝트 검증 및 업데이트

1. 별도 폴더에 작은 UTF-8 텍스트 파일을 만들고 Desktop에서 해당 폴더만 등록합니다.
2. 앱에서 연결 코드를 발급하고 ChatGPT OAuth 승인 화면에 입력합니다. 대화에 연결 코드를 입력하지 않습니다.
3. `list_projects`, `project_info`, `list_files`, `read_file`을 호출합니다. 읽기 전용 상태에서 쓰기가 거부되는지 확인합니다.
4. 합성 프로젝트에만 수정 허용을 켜고, `read_file_range`의 SHA-256과 영수증을 사용해 텍스트 일부를 수정합니다. 다시 읽고 `Get-FileHash` 결과와 비교합니다. 응답이 유실되면 `get_operation_status`를 먼저 확인합니다.
5. 필요하면 Desktop에서 수정을 다시 끄고 Router에서 기기를 철회합니다.

업데이트 전 Router supervisor와 Desktop을 종료합니다. 기존 앱 디렉터리에 확인된 새 설치물 또는 ZIP을 적용하면서 사용자 상태 폴더를 보존합니다. 설치판은 Windows 설정의 설치된 앱에서 제거합니다. Portable은 전용 앱 폴더를 제거할 수 있습니다. 둘 다 개인 상태를 보존합니다. 설치 제거와 작업/CA 정리의 종단 간 검증은 검증 표에 별도 표시합니다. 인증서가 만료되기 전에 이전 상태를 보호된 위치에 백업하고 별도 상태 디렉터리로 다시 초기화한 뒤 기기와 ChatGPT를 재등록합니다. 검증을 우회하거나 만료된 인증서를 계속 신뢰하지 않습니다.

다른 PC의 Codex에게는 다음과 같이 요청할 수 있습니다.

> https://github.com/wooaktkfn/ChatGptBridge.git 를 clone하고 AGENTS.md와 docs/NEW-PC-SETUP.ko.md를 읽어 이 PC에서 Preflight, 설치, 개인 연결 준비와 합성 프로젝트 검증을 수행해줘. 이전 PC의 상태는 복제하지 말고 내 계정 승인과 비밀 입력이 필요한 단계만 알려줘.
