[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$RouterExe,
    [Parameter(Mandatory=$true)][string]$CaddyPath,
    [string]$WorkDirectory=(Join-Path $env:LOCALAPPDATA ('ChatGptBridgePersonalValidation\public-proxy-'+[Guid]::NewGuid().ToString('N')))
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Net.Http
$RouterExe=[IO.Path]::GetFullPath($RouterExe)
$CaddyPath=[IO.Path]::GetFullPath($CaddyPath)
$WorkDirectory=[IO.Path]::GetFullPath($WorkDirectory)
if(-not(Test-Path -LiteralPath $RouterExe -PathType Leaf)-or -not(Test-Path -LiteralPath $CaddyPath -PathType Leaf)){
    throw 'Published Router and Caddy executables are required.'
}
if(Test-Path -LiteralPath $WorkDirectory){throw 'Validation requires a new isolated directory.'}
$sourceRoot=[IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
if($WorkDirectory.StartsWith($sourceRoot+'\',[StringComparison]::OrdinalIgnoreCase)){
    throw 'Private validation fixtures must remain outside the source/package tree.'
}
New-Item -ItemType Directory -Path $WorkDirectory | Out-Null
$acl=New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true,$false)
$rights=[Security.AccessControl.FileSystemRights]::FullControl
$inheritance=[Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
$propagation=[Security.AccessControl.PropagationFlags]::None
$allow=[Security.AccessControl.AccessControlType]::Allow
foreach($sid in @([Security.Principal.WindowsIdentity]::GetCurrent().User,(New-Object Security.Principal.SecurityIdentifier('S-1-5-18')))){
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid,$rights,$inheritance,$propagation,$allow)))
}
Set-Acl -LiteralPath $WorkDirectory -AclObject $acl

function Get-FreePort {
    $listener=New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback,0)
    try{$listener.Start();return ([Net.IPEndPoint]$listener.LocalEndpoint).Port}finally{$listener.Stop()}
}
function Write-Utf8([string]$Path,[string]$Text){[IO.File]::WriteAllText($Path,$Text,(New-Object Text.UTF8Encoding($false)))}
function Invoke-PrivateNative([string]$Exe,[string[]]$Arguments,[string]$Name){
    $quoted=$Arguments|ForEach-Object{if($_-match '["\r\n]'){throw 'Unsupported native argument.'};'"'+$_+'"'}
    $output=Join-Path $WorkDirectory ($Name+'.stdout.log')
    $errorOutput=Join-Path $WorkDirectory ($Name+'.stderr.log')
    $process=Start-Process -FilePath $Exe -ArgumentList $quoted -WindowStyle Hidden -Wait -PassThru -RedirectStandardOutput $output -RedirectStandardError $errorOutput
    try{return [pscustomobject]@{ExitCode=$process.ExitCode;OutputPath=$output}}finally{$process.Dispose()}
}
function New-TestSecret {
    $bytes=New-Object byte[] 32
    $random=[Security.Cryptography.RandomNumberGenerator]::Create()
    try{$random.GetBytes($bytes)}finally{$random.Dispose()}
    return ([BitConverter]::ToString($bytes).Replace('-','').ToLowerInvariant())
}
function Request-Json([Net.Http.HttpClient]$Client,[string]$Path,[object]$Body=$null) {
    if($null-eq $Body){$response=$Client.GetAsync($Path).GetAwaiter().GetResult()}
    else{
        $content=New-Object Net.Http.StringContent(($Body|ConvertTo-Json -Compress),[Text.Encoding]::UTF8,'application/json')
        try{$response=$Client.PostAsync($Path,$content).GetAwaiter().GetResult()}finally{$content.Dispose()}
    }
    try{
        $text=$response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $json=$null
        if($response.Content.Headers.ContentType.MediaType -eq 'application/json'){$json=$text|ConvertFrom-Json}
        return [pscustomobject]@{Status=[int]$response.StatusCode;Body=$text;Json=$json;Challenge=$response.Headers.WwwAuthenticate.ToString()}
    }finally{$response.Dispose()}
}

$checks=New-Object 'System.Collections.Generic.List[object]'
$state=Join-Path $WorkDirectory 'router-state'
$report=Join-Path $WorkDirectory 'VERIFICATION.json'
$routerProcess=$null;$proxyProcess=$null;$http=$null;$socket=$null;$socketDeadline=$null
$ownedChildrenStopped=$true
$failure=$null
$backendPort=Get-FreePort
do{$frontPort=Get-FreePort}while($frontPort-eq $backendPort)
$origin='https://bridge.example.test'
try{
    $initialization=Invoke-PrivateNative $RouterExe @('init-public','--ip','127.0.0.1','--port',"$backendPort",'--public-url',$origin,'--state',$state) 'initialize'
    if($initialization.ExitCode-ne 0){throw 'Isolated init-public failed.'}
    $checks.Add([pscustomobject]@{name='published_router_init_public';status='Pass'})
    $generation=& (Join-Path $PSScriptRoot 'Configure-PublicRouter.ps1') -PublicUrl $origin -RouterIp 127.0.0.1 -RouterPort $backendPort -RouterExe $RouterExe -State $state *>&1
    Write-Utf8 (Join-Path $WorkDirectory 'configure.log') ($generation|Out-String)
    $adaptation=Invoke-PrivateNative $CaddyPath @('adapt','--config',(Join-Path $state 'Caddyfile'),'--adapter','caddyfile') 'caddy-adapt'
    if($adaptation.ExitCode-ne 0){throw 'Production Caddyfile parsing failed.'}
    $adapted=[IO.File]::ReadAllText($adaptation.OutputPath)
    # Validate the generated configuration with isolated certificate/account storage; no listener starts.
    $production=$adapted|ConvertFrom-Json
    $storage=[pscustomobject]@{module='file_system';root=(Join-Path $WorkDirectory 'caddy-storage')}
    $production|Add-Member -NotePropertyName storage -NotePropertyValue $storage -Force
    $productionPath=Join-Path $WorkDirectory 'production-validate.json'
    Write-Utf8 $productionPath ($production|ConvertTo-Json -Depth 100)
    $validated=Invoke-PrivateNative $CaddyPath @('validate','--config',$productionPath) 'caddy-validate'
    if($validated.ExitCode-ne 0){throw 'Production Caddy configuration validation failed.'}
    $checks.Add([pscustomobject]@{name='actual_caddy_production_config_parser_and_validation';status='Pass'})

    $ca=(Join-Path $state 'root-ca.pem').Replace('\','/')
    $smokePath=Join-Path $WorkDirectory 'Caddyfile-smoke'
    $smoke=@"
{
    admin off
    storage file_system {
        root "$($storage.root.Replace('\','/'))"
    }
}
http://127.0.0.1:$frontPort {
    reverse_proxy https://127.0.0.1:$backendPort {
        header_up Host bridge.example.test
        transport http {
            tls_trust_pool file "$ca"
        }
    }
}
"@
    Write-Utf8 $smokePath $smoke
    $routerProcess=Start-Process -FilePath $RouterExe -ArgumentList @('serve','--state',('"'+$state+'"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $WorkDirectory 'router.stdout.log') -RedirectStandardError (Join-Path $WorkDirectory 'router.stderr.log')
    $proxyProcess=Start-Process -FilePath $CaddyPath -ArgumentList @('run','--config',('"'+$smokePath+'"'),'--adapter','caddyfile') -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $WorkDirectory 'caddy.stdout.log') -RedirectStandardError (Join-Path $WorkDirectory 'caddy.stderr.log')
    $http=New-Object Net.Http.HttpClient
    $http.BaseAddress=[Uri]('http://127.0.0.1:'+$frontPort)
    $http.Timeout=[TimeSpan]::FromSeconds(5)
    $ready=$false
    for($attempt=0;$attempt-lt 100-and -not $ready;$attempt++){
        $routerProcess.Refresh();$proxyProcess.Refresh()
        if($routerProcess.HasExited-or $proxyProcess.HasExited){throw 'Owned Router/Caddy smoke process exited before readiness.'}
        try{$health=Request-Json $http '/health/ready';$ready=$health.Status-eq 200}catch{}
        if(-not $ready){Start-Sleep -Milliseconds 100}
    }
    if(-not $ready){throw 'Verified HTTPS upstream did not become ready.'}
    $checks.Add([pscustomobject]@{name='actual_caddy_verified_https_backend';status='Pass'})
    $metadata=Request-Json $http '/.well-known/oauth-authorization-server'
    if($metadata.Status-ne 200-or $metadata.Json.issuer-ne ($origin+'/')-or $metadata.Json.token_endpoint-ne ($origin+'/connect/token')-or -not $metadata.Json.client_id_metadata_document_supported){throw 'Public OAuth identity/discovery mismatch.'}
    $checks.Add([pscustomobject]@{name='public_issuer_and_cimd_discovery_through_caddy';status='Pass'})
    $linkPath=Join-Path $state 'test-employee-link.txt'
    $linkResult=Invoke-PrivateNative $RouterExe @('activation-link','--employee','proxy-smoke-employee','--out',$linkPath,'--state',$state) 'activation-cli'
    if($linkResult.ExitCode-ne 0){throw 'Activation-link CLI failed.'}
    $link=[Uri]([IO.File]::ReadAllText($linkPath).Trim())
    $fields=@{}
    foreach($pairText in $link.Fragment.TrimStart('#').Split('&')){
        $pair=$pairText.Split('=',2);$fields[$pair[0]]=[Uri]::UnescapeDataString($pair[1])
    }
    if($link.GetLeftPart([UriPartial]::Authority)-ne $origin-or $link.AbsolutePath-ne '/activate'-or $link.Query){throw 'Activation credential did not remain exclusively in the URL fragment.'}
    $page=Request-Json $http '/activate'
    if($page.Status-ne 200-or $page.Body-notmatch 'id="launch"'){throw 'Activation landing page unavailable.'}
    $query=Request-Json $http '/activate?ticket=not-a-real-ticket'
    if($query.Status-ne 400-or $query.Body.Contains('not-a-real-ticket')){throw 'Activation query credentials accepted or echoed.'}
    $checks.Add([pscustomobject]@{name='activation_link_cli_and_nonconsuming_get';status='Pass'})
    $first=[pscustomobject]@{invitation=$fields.ticket;deviceId=[Guid]::NewGuid().ToString('N');deviceSecret=(New-TestSecret);deviceName='Isolated proxy smoke PC'}
    $enrollment=Request-Json $http '/api/local/enroll' $first
    if($enrollment.Status-ne 200-or $enrollment.Json.deviceId-ne $first.deviceId-or $enrollment.Json.employeeId-ne 'proxy-smoke-employee'){throw 'Activation enrollment failed.'}
    $retry=Request-Json $http '/api/local/enroll' $first
    if($retry.Status-ne 200-or $retry.Json.deviceId-ne $first.deviceId){throw 'Same-device retry did not preserve enrollment.'}
    $second=[pscustomobject]@{invitation=$fields.ticket;deviceId=[Guid]::NewGuid().ToString('N');deviceSecret=(New-TestSecret);deviceName='Rejected second PC'}
    $reuse=Request-Json $http '/api/local/enroll' $second
    if($reuse.Status-ne 401){throw 'Used activation link allowed a second PC.'}
    $checks.Add([pscustomobject]@{name='actual_http_enrollment_one_use_and_safe_retry';status='Pass'})
    # The Employee's outbound socket crosses the real proxy; the proxy verifies the Router TLS certificate.
    $socket=New-Object Net.WebSockets.ClientWebSocket
    $socket.Options.SetRequestHeader('X-ChatGptBridge-Device',$first.deviceId)
    $socket.Options.SetRequestHeader('Authorization',('Bearer '+$first.deviceSecret))
    $socketDeadline=New-Object Threading.CancellationTokenSource
    $socketDeadline.CancelAfter([TimeSpan]::FromSeconds(10))
    $null=$socket.ConnectAsync([Uri]('ws://127.0.0.1:'+$frontPort+'/agent'),$socketDeadline.Token).GetAwaiter().GetResult()
    $hello=@{kind='hello';payload=@{deviceId=$first.deviceId;workspaceId='';projectRoot='';writesEnabled=$false;paused=$false;agentVersion='proxy-smoke';projects=@()}}
    $helloBytes=[Text.Encoding]::UTF8.GetBytes(($hello|ConvertTo-Json -Depth 4 -Compress))
    $null=$socket.SendAsync([ArraySegment[byte]]::new($helloBytes),[Net.WebSockets.WebSocketMessageType]::Text,$true,$socketDeadline.Token).GetAwaiter().GetResult()
    $receiveBytes=New-Object byte[] 4096
    $received=$socket.ReceiveAsync([ArraySegment[byte]]::new($receiveBytes),$socketDeadline.Token).GetAwaiter().GetResult()
    $ack=[Text.Encoding]::UTF8.GetString($receiveBytes,0,$received.Count)|ConvertFrom-Json
    if(-not $received.EndOfMessage-or $ack.kind-ne 'hello_ack'){throw 'Outbound agent handshake failed through the proxy.'}
    $heartbeat=[Text.Encoding]::UTF8.GetBytes('{"kind":"heartbeat"}')
    $null=$socket.SendAsync([ArraySegment[byte]]::new($heartbeat),[Net.WebSockets.WebSocketMessageType]::Text,$true,$socketDeadline.Token).GetAwaiter().GetResult()
    $received=$socket.ReceiveAsync([ArraySegment[byte]]::new($receiveBytes),$socketDeadline.Token).GetAwaiter().GetResult()
    $ack=[Text.Encoding]::UTF8.GetString($receiveBytes,0,$received.Count)|ConvertFrom-Json
    if(-not $received.EndOfMessage-or $ack.kind-ne 'heartbeat_ack'){throw 'Outbound agent heartbeat failed through the proxy.'}
    $checks.Add([pscustomobject]@{name='outbound_agent_websocket_handshake_and_heartbeat_through_tls_proxy';status='Pass'})
    $mcp=Request-Json $http '/mcp'
    if($mcp.Status-ne 401-or -not $mcp.Challenge.Contains($origin+'/.well-known/oauth-protected-resource/mcp')){throw 'Unauthenticated MCP challenge mismatch.'}
    $checks.Add([pscustomobject]@{name='unauthenticated_mcp_public_resource_challenge';status='Pass'})
}catch{
    # No exception message/request details: they may contain ephemeral credentials.
    $failure=$_.Exception.GetType().Name
    $checks.Add([pscustomobject]@{name='proxy_smoke';status='Fail';errorType=$failure})
}finally{
    if($http){$http.Dispose()}
    if($socket){$socket.Abort();$socket.Dispose()}
    if($socketDeadline){$socketDeadline.Dispose()}
    foreach($owned in @($proxyProcess,$routerProcess)){
        if($owned){
            try{$owned.Refresh();if(-not $owned.HasExited){$owned.Kill();if(-not $owned.WaitForExit(10000)){$ownedChildrenStopped=$false}}}
            catch{$ownedChildrenStopped=$false}
            finally{$owned.Dispose()}
        }
    }
    if(-not $ownedChildrenStopped){$failure='OwnedProcessCleanupFailed';$checks.Add([pscustomobject]@{name='owned_process_cleanup';status='Fail'})}
    $evidence=[ordered]@{
        verifiedAtUtc=[DateTimeOffset]::UtcNow.ToString('O');status=$(if($failure){'Fail'}else{'Pass'});
        routerExecutable=$RouterExe;routerSha256=(Get-FileHash -LiteralPath $RouterExe -Algorithm SHA256).Hash.ToLowerInvariant();
        routerAssemblySha256=(Get-FileHash -LiteralPath (Join-Path (Split-Path $RouterExe -Parent) 'ChatGptBridge.LocalRouter.dll') -Algorithm SHA256).Hash.ToLowerInvariant();
        caddyExecutable=$CaddyPath;caddySha256=(Get-FileHash -LiteralPath $CaddyPath -Algorithm SHA256).Hash.ToLowerInvariant();
        publicOrigin=$origin;frontTransport='HTTP on loopback only';backendTransport='HTTPS with generated root CA verification';
        checks=$checks.ToArray();publicFrontTls='NotRun';publicDns='NotRun';realChatGptConsent='NotRun';
        changedDnsFirewallTrustStoreOrScheduledTasks=$false;ownedChildrenStopped=$ownedChildrenStopped
    }
    Write-Utf8 $report ($evidence|ConvertTo-Json -Depth 10)
}
if($failure){throw ('Public proxy smoke failed ('+$failure+'). See private evidence: '+$report)}
Write-Host ('PASS: actual Caddy + published Router proxy/enrollment smoke. Evidence: '+$report)
