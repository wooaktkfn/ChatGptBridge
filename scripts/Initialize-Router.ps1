[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$RouterIp,
    [Parameter(Mandatory=$true)][string]$TunnelId,
    [Parameter(Mandatory=$true)][string]$TunnelClientPath,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$TunnelClientSha256,
    [string]$TunnelResource='',
    [switch]$Resume,
    [string]$RouterExe=(Join-Path (Split-Path $PSScriptRoot -Parent) 'ChatGptBridge.LocalRouter.exe'),
    [string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgeLocalRouter')
)
$ErrorActionPreference='Stop'
if(-not (Test-Path -LiteralPath $RouterExe -PathType Leaf)){throw 'Router executable missing. Build/publish or install the Router package first.'}
$TunnelClientPath=(Resolve-Path -LiteralPath $TunnelClientPath -ErrorAction Stop).Path
# The supplied checksum must come from an independently verified official archive.
if ((Get-FileHash -LiteralPath $TunnelClientPath -Algorithm SHA256).Hash -ne $TunnelClientSha256) { throw "Tunnel Client checksum mismatch." }
$State=[IO.Path]::GetFullPath($State)
$cli=@('init','--ip',$RouterIp,'--tunnel',$TunnelId,'--state',$State)
if($TunnelResource){$cli+=@('--resource',$TunnelResource)}
if($Resume) {
    if(Test-Path -LiteralPath (Join-Path $State 'runner.json')) { throw 'This Router is already configured. Use Router-Control.ps1.' }
    $existing=Get-Content -LiteralPath (Join-Path $State 'router.json') -Raw | ConvertFrom-Json
    if($existing.PublicBaseUrl -or $existing.TunnelId -ne $TunnelId -or ([uri]$existing.BaseUrl).Host -ne $RouterIp -or
        ($TunnelResource -and $existing.TunnelResource -ne $TunnelResource)) { throw 'Existing state does not match the requested Tunnel.' }
} else {
    & $RouterExe @cli
    if($LASTEXITCODE -ne 0){throw 'Router initialization failed. No tunnel key was requested.'}
}
$expected=(Get-FileHash -LiteralPath (Join-Path $State 'root-ca.cer') -Algorithm SHA256).Hash
Write-Host "New LocalPilot CA SHA256: $expected"
$answer=Read-Host 'Register this newly created CA in THIS Windows user trust store? Type YES'
if($answer -cne 'YES'){throw 'CA trust not installed. To continue later, run the same command with -Resume.'}
Import-Certificate -FilePath (Join-Path $State 'root-ca.cer') -CertStoreLocation 'Cert:\CurrentUser\Root' | Out-Null
$key=Read-Host 'Enter Runtime API key for the NEW LocalPilot tunnel (never the Admin key)' -AsSecureString
$protected=$key | ConvertFrom-SecureString
[IO.File]::WriteAllText((Join-Path $State 'runtime-key.dpapi.txt'),$protected,[Text.Encoding]::ASCII)
$runner=[ordered]@{
    RouterExe=(Resolve-Path -LiteralPath $RouterExe).Path
    TunnelClientPath=$TunnelClientPath
    TunnelClientSha256=$TunnelClientSha256.ToLowerInvariant()
    ScriptsPath=$PSScriptRoot
}
$runner | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $State 'runner.json') -Encoding UTF8
Write-Host 'Initialized only. No firewall/task/service was changed. Continue with Enable-RouterFirewall.ps1 and Router-Control.ps1.'
