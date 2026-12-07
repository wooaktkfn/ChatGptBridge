[CmdletBinding()]
param([string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgeLocalRouter'))
$ErrorActionPreference='Stop'
$config=Get-Content -LiteralPath (Join-Path $State 'router.json') -Raw | ConvertFrom-Json
$runner=Get-Content -LiteralPath (Join-Path $State 'runner.json') -Raw | ConvertFrom-Json
$controlPath=Join-Path $State 'control.json'
$statusPath=Join-Path $State 'status.json'
function Stop-Requested {
    if(-not (Test-Path -LiteralPath $controlPath)){return $true}
    try{return [bool]((Get-Content -LiteralPath $controlPath -Raw|ConvertFrom-Json).stop)}
    catch{return $true}
}
function Save-Status([string]$Value) {
    @{status=$Value;updatedUtc=[DateTime]::UtcNow.ToString('o');supervisorPid=$PID;
      routerPid=$(if($null -ne $router){$router.Process.Id}else{$null});
      tunnelPid=$(if($null -ne $tunnel){$tunnel.Process.Id}else{$null})} |
        ConvertTo-Json | Set-Content -LiteralPath $statusPath -Encoding UTF8
}
function New-Child([string]$Path,[string]$Arguments,[hashtable]$Variables) {
    $info=New-Object Diagnostics.ProcessStartInfo
    $info.FileName=$Path;$info.Arguments=$Arguments;$info.UseShellExecute=$false;$info.CreateNoWindow=$true
    $info.WorkingDirectory=Split-Path $Path -Parent
    $info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    # Do not inherit unrelated control-plane secrets or unsafe packet logging options.
    foreach($name in @('CONTROL_PLANE_API_KEY','OPENAI_API_KEY','CONTROL_PLANE_TUNNEL_ID','MCP_SERVER_URL',
        'MCP_OAUTH_TRUSTED_ORIGINS','CA_BUNDLE','HEALTH_LISTEN_ADDR','LOG_HTTP_RAW_UNSAFE','HARPOON_CAPTURE_PAYLOADS')){
        $info.EnvironmentVariables.Remove($name)
    }
    foreach($name in $Variables.Keys){$info.EnvironmentVariables[$name]=[string]$Variables[$name]}
    $process=New-Object Diagnostics.Process
    $process.StartInfo=$info
    if(-not $process.Start()){throw 'Child process failed to start.'}
    # Drain output without writing token-bearing diagnostics to disk or retaining an unbounded string.
    $stdout=$process.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
    $stderr=$process.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
    return @{Process=$process;Stdout=$stdout;Stderr=$stderr}
}
$supervisorLock=$null
try{
    $supervisorLock=[IO.File]::Open((Join-Path $State 'supervisor.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    while(-not (Stop-Requested)){
        $router=$null;$tunnel=$null;$pointer=[IntPtr]::Zero;$plain=$null
        try{
            if((Get-FileHash -LiteralPath $runner.TunnelClientPath -Algorithm SHA256).Hash.ToLowerInvariant() -ne $runner.TunnelClientSha256){
                throw 'Tunnel binary hash changed. Administrator review required.'
            }
            # Reserve-check the dedicated health port; never terminate a process that owns it.
            $probe=New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback,8462)
            try{$probe.Start()}finally{$probe.Stop()}
            $router=New-Child -Path $runner.RouterExe -Arguments ('serve --state "'+$State+'"') -Variables @{}
            Save-Status 'waiting-for-router'
            $ready=$false
            for($i=0;$i -lt 30;$i++){
                if((Stop-Requested) -or $router.Process.HasExited){break}
                try{
                    $health=Invoke-RestMethod ($config.BaseUrl.TrimEnd('/')+'/health/ready') -TimeoutSec 3
                    if($health.status -eq 'ready'){$ready=$true;break}
                }catch{}
                Start-Sleep -Seconds 2
            }
            if(-not $ready){throw 'Router HTTPS readiness not established.'}
            $secure=(Get-Content -LiteralPath (Join-Path $State 'runtime-key.dpapi.txt') -Raw).Trim() | ConvertTo-SecureString
            $pointer=[Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
            $plain=[Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
            $vars=@{
                CONTROL_PLANE_API_KEY=$plain;CONTROL_PLANE_TUNNEL_ID=$config.TunnelId
                MCP_SERVER_URL=($config.BaseUrl.TrimEnd('/')+'/mcp')
                CA_BUNDLE=(Join-Path $State 'root-ca.pem')
                MCP_OAUTH_TRUSTED_ORIGINS=$config.BaseUrl.TrimEnd('/')
                HEALTH_LISTEN_ADDR='127.0.0.1:8462'
                HARPOON_HOSTS_INCLUDE_PRIVATE='true';HARPOON_HOSTS_INCLUDE_LOOPBACK='true'
                HARPOON_CAPTURE_PAYLOADS='false';LOG_HTTP_RAW_UNSAFE='false'
            }
            $tunnel=New-Child -Path $runner.TunnelClientPath -Arguments 'run' -Variables $vars
            $vars['CONTROL_PLANE_API_KEY']='';$plain=$null
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer);$pointer=[IntPtr]::Zero
            Save-Status 'router-and-tunnel-running'
            while(-not (Stop-Requested)){
                if($router.Process.HasExited -or $tunnel.Process.HasExited){throw 'Owned child process stopped.'}
                Start-Sleep -Seconds 2
            }
        }
        catch{Save-Status ('not-ready-'+$_.Exception.GetType().Name)}
        finally{
            if($pointer -ne [IntPtr]::Zero){[Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)}
            $plain=$null
            # Only processes created by this supervisor are terminated; never search by process name.
            foreach($child in @($tunnel,$router)){
                if($null -ne $child){
                    try{if(-not $child.Process.HasExited){$child.Process.Kill();$child.Process.WaitForExit(5000)|Out-Null}}
                    catch{Save-Status "owned-child-stop-needs-review"}
                    finally{$child.Process.Dispose()}
                }
            }
        }
        if(-not (Stop-Requested)){Start-Sleep -Seconds 30}
    }
    Save-Status 'stopped'
}
finally{if($null -ne $supervisorLock){$supervisorLock.Dispose()}}
