[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$state=Join-Path $env:TEMP ('ChatGptBridge-PersonalPackagingCheck-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $state | Out-Null
$configure=Join-Path $PSScriptRoot 'Configure-PublicRouter.ps1'
$control=Join-Path $PSScriptRoot 'Control-PublicRouter.ps1'
foreach($script in @('Build-LocalPilot.ps1','Configure-PublicRouter.ps1','Control-PublicRouter.ps1')){
    $tokens=$null;$errors=$null
    [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $script),[ref]$tokens,[ref]$errors) | Out-Null
    if($errors.Count -ne 0){throw ('Invalid PowerShell syntax: '+$script)}
}
[IO.File]::WriteAllText((Join-Path $state 'router.json'),'{"BaseUrl":"https://127.0.0.1:54644","PublicBaseUrl":"https://bridge.acme.com"}')
[IO.File]::WriteAllText((Join-Path $state 'root-ca.pem'),'TEST-ONLY PUBLIC CA PLACEHOLDER; no TLS process starts in this check.')
& $configure -PublicUrl 'https://bridge.acme.com' -State $state
$caddyfile=Get-Content -LiteralPath (Join-Path $state 'Caddyfile') -Raw
if($caddyfile -notmatch 'reverse_proxy https://127.0.0.1:54644' -or
   $caddyfile -notmatch 'header_up Host bridge.acme.com' -or
   $caddyfile -notmatch 'tls_trust_pool file' -or $caddyfile -match 'insecure_skip_verify'){
    throw 'Proxy generation did not retain TLS verification, loopback backend and public Host.'
}
$invalid=@('http://bridge.acme.com','https://127.0.0.1','https://bridge.acme.com/mcp',
    'https://bridge.acme.com:8443','https://x@bridge.acme.com','https://bridge.acme.com?q=x',
    'https://bridge.acme.com#x','https://bridge.local','https://bridge.internal',
    'https://bridge.localhost','https://bridge.acme.com.','https://localhost')
foreach($url in $invalid){
    $rejected=$false
    try{& $configure -PublicUrl $url -State $state}catch{$rejected=$true}
    if(-not $rejected){throw ('Unsafe public origin accepted: '+$url)}
}
$rejected=$false
try{& $configure -PublicUrl 'https://other.acme.com' -State $state}catch{$rejected=$true}
if(-not $rejected){throw 'Mismatched existing state accepted.'}
[IO.File]::WriteAllText((Join-Path $state 'public-control.json'),'{"stop":true}')
$existingExe=[Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
& $control -Mode Run -RouterExe $existingExe -State $state
$status=Get-Content -LiteralPath (Join-Path $state 'public-status.json') -Raw | ConvertFrom-Json
if($status.status -ne 'stopped' -or $null -ne $status.routerPid){throw 'Stop flag did not prevent Router launch.'}
$idnInput='https://'+[char]0xd68c+[char]0xc0ac+'.example.com'
$idn=[Uri]$idnInput
$asciiOrigin='https://'+$idn.IdnHost
[IO.File]::WriteAllText((Join-Path $state 'router.json'),('{"BaseUrl":"https://127.0.0.1:54644","PublicBaseUrl":"'+$asciiOrigin+'"}'))
& $configure -PublicUrl $idnInput -State $state
$idnConfig=Get-Content -LiteralPath (Join-Path $state 'Caddyfile') -Raw
if(-not $idnConfig.Contains($idn.IdnHost+' {') -or -not $idnConfig.Contains('header_up Host '+$idn.IdnHost)){
    throw 'IDN origin was not consistently normalized to ASCII.'
}
$fixtureDirectory=Join-Path $state 'child fixture path'
New-Item -ItemType Directory -Path $fixtureDirectory | Out-Null
$fixtureExe=Join-Path $fixtureDirectory 'ChildFixture.exe'
Add-Type -Language CSharp -OutputAssembly $fixtureExe -OutputType ConsoleApplication -TypeDefinition @'
public static class ChildFixture {
    public static int Main(string[] args) { System.Threading.Thread.Sleep(120000); return 0; }
}
'@
[IO.File]::WriteAllText((Join-Path $state 'public-control.json'),'{"stop":false}')
$arguments='-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$control+'" -Mode Run -State "'+$state+'" -RouterExe "'+$fixtureExe+'" -CaddyPath "'+$fixtureExe+'"'
$supervisor=Start-Process -FilePath $existingExe -ArgumentList $arguments -WindowStyle Hidden -PassThru
$ownedChildren=@()
try {
    $deadline=[DateTime]::UtcNow.AddSeconds(15)
    do {
        Start-Sleep -Milliseconds 200
        try{$activeStatus=Get-Content -LiteralPath (Join-Path $state 'public-status.json') -Raw | ConvertFrom-Json}catch{$activeStatus=$null}
        if($supervisor.HasExited){throw 'Fixture supervisor exited before its owned children started.'}
    } while(($null -eq $activeStatus.routerPid -or $null -eq $activeStatus.caddyPid) -and [DateTime]::UtcNow -lt $deadline)
    if($null -eq $activeStatus.routerPid -or $null -eq $activeStatus.caddyPid){throw 'Router/Caddy fixture children did not start.'}
    $ownedChildren=@([Diagnostics.Process]::GetProcessById([int]$activeStatus.routerPid),[Diagnostics.Process]::GetProcessById([int]$activeStatus.caddyPid))
    [IO.File]::WriteAllText((Join-Path $state 'public-control.json'),'{"stop":true}')
    if(-not $supervisor.WaitForExit(10000) -or $supervisor.ExitCode -ne 0){throw 'Fixture supervisor did not stop normally.'}
    if($ownedChildren | Where-Object {-not $_.HasExited}){throw 'Fixture supervisor left an owned child running.'}
    $finalStatus=Get-Content -LiteralPath (Join-Path $state 'public-status.json') -Raw | ConvertFrom-Json
    if($finalStatus.status -ne 'stopped'){throw 'Fixture supervisor did not record its stopped state.'}
} finally {
    [IO.File]::WriteAllText((Join-Path $state 'public-control.json'),'{"stop":true}')
    if(-not $supervisor.WaitForExit(10000)){$supervisor.Kill();$supervisor.WaitForExit(5000) | Out-Null}
    $supervisor.Dispose()
    foreach($ownedChild in $ownedChildren){
        try{if(-not $ownedChild.HasExited){$ownedChild.Kill();$ownedChild.WaitForExit(5000) | Out-Null}}finally{$ownedChild.Dispose()}
    }
}
Write-Host 'PASS: PowerShell syntax, verified-TLS proxy generation, 12 invalid public origins, state mismatch, IDN normalization, supervisor start/stop of both owned fixture children.'
Write-Host "Test-only state: $state. No task, DNS, firewall, certificate store or service was modified."
