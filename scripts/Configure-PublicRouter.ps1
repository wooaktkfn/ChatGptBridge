[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$PublicUrl,
    [string]$RouterIp='127.0.0.1',
    [ValidateRange(1024,65535)][int]$RouterPort=54644,
    [string]$RouterExe='',
    [string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgePersonalRouter'),
    [switch]$Initialize,
    [string]$CaddyPath=''
)
$ErrorActionPreference='Stop'
if(-not $RouterExe){$RouterExe=Join-Path (Split-Path $PSScriptRoot -Parent) 'ChatGptBridge.LocalRouter.exe'}
$uri=$null
if(-not [Uri]::TryCreate($PublicUrl,[UriKind]::Absolute,[ref]$uri) -or
   $uri.Scheme -ne 'https' -or -not $uri.IsDefaultPort -or $uri.UserInfo -or
   $uri.Query -or $uri.Fragment -or $uri.AbsolutePath -ne '/' -or
   [Uri]::CheckHostName($uri.IdnHost) -ne [UriHostNameType]::Dns -or
   -not $uri.IdnHost.Contains('.') -or $uri.IdnHost.EndsWith('.') -or
   $uri.IdnHost.EndsWith('.local',[StringComparison]::OrdinalIgnoreCase) -or
   $uri.IdnHost.EndsWith('.localhost',[StringComparison]::OrdinalIgnoreCase) -or
   $uri.IdnHost.EndsWith('.internal',[StringComparison]::OrdinalIgnoreCase)){
    throw 'PublicUrl must be the actual public HTTPS DNS origin on port 443, without a path, query or fragment.'
}
$ip=$null
if(-not [Net.IPAddress]::TryParse($RouterIp,[ref]$ip) -or $ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork){throw 'RouterIp must be IPv4.'}
$bytes=$ip.GetAddressBytes()
if(-not ([Net.IPAddress]::IsLoopback($ip) -or $bytes[0] -eq 10 -or
    ($bytes[0] -eq 172 -and $bytes[1] -ge 16 -and $bytes[1] -le 31) -or
    ($bytes[0] -eq 192 -and $bytes[1] -eq 168))){throw 'RouterIp must be loopback or private IPv4.'}
$State=[IO.Path]::GetFullPath($State)
if($State -match '["\r\n]'){throw 'Unsupported state path.'}
$uri=[Uri]('https://'+$uri.IdnHost)
$origin=$uri.GetLeftPart([UriPartial]::Authority)
if($Initialize){
    if(-not (Test-Path -LiteralPath $RouterExe -PathType Leaf)){throw 'Router executable missing. Build/publish or install the Router package first.'}
    & $RouterExe init-public --ip $ip.ToString() --port $RouterPort --public-url $origin --state $State
    if($LASTEXITCODE -ne 0){throw 'Public Router initialization failed. Existing state was not replaced.'}
}
$configPath=Join-Path $State 'router.json'
$caPath=Join-Path $State 'root-ca.pem'
if(-not (Test-Path -LiteralPath $configPath -PathType Leaf) -or -not (Test-Path -LiteralPath $caPath -PathType Leaf)){
    throw 'Initialize a separate public Router state first, or pass -Initialize.'
}
$config=Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json
if($config.PublicBaseUrl.TrimEnd('/') -ne $origin -or
    $config.BaseUrl.TrimEnd('/') -ne ('https://'+$ip+':'+$RouterPort)){
    throw 'Arguments do not match the initialized Router origin/backend. Refusing to generate a mismatched proxy.'
}
$caddyfile=Join-Path $State 'Caddyfile'
$caForCaddy=$caPath.Replace('\','/')
$caddyStorage=(Join-Path $State 'caddy-storage').Replace('\','/')
$text=@"
{
    admin off
    storage file_system {
        root "$caddyStorage"
    }
}
# Generated for the same PC/account as ChatGptBridge Personal Router. No access-log directive.
$($uri.IdnHost) {
    reverse_proxy https://$($ip):$RouterPort {
        header_up Host $($uri.Authority)
        transport http {
            tls_trust_pool file "$caForCaddy"
        }
    }
}
"@
[IO.File]::WriteAllText($caddyfile,$text,(New-Object Text.UTF8Encoding($false)))
if($CaddyPath){
    & $CaddyPath validate --config $caddyfile --adapter caddyfile
    if($LASTEXITCODE -ne 0){throw 'Caddy validation failed. Do not start the proxy.'}
}
Write-Host "Caddy configuration: $caddyfile"
Write-Host "Employee MCP URL: $origin/mcp"
Write-Host 'No firewall, DNS, port forwarding, scheduled task, certificate trust store or service was changed.'
Write-Host 'Configure public DNS/ports 80+443, then run Caddy and the public-only Router control script as described in NEW-PC-SETUP.ko.md.'
