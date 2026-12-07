[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Install','Start','Stop','Status','Run')][string]$Mode,
    [string]$RouterExe='',
    [string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgePersonalRouter'),
    [string]$CaddyPath=''
)
$ErrorActionPreference='Stop'
if(-not $RouterExe){$RouterExe=Join-Path (Split-Path $PSScriptRoot -Parent) 'ChatGptBridge.LocalRouter.exe'}
$State=[IO.Path]::GetFullPath($State)
$RouterExe=[IO.Path]::GetFullPath($RouterExe)
if($State -match '["\r\n]' -or $RouterExe -match '["\r\n]' -or $PSCommandPath -match '["\r\n]'){throw 'Unsupported path.'}
if($CaddyPath){
    $CaddyPath=[IO.Path]::GetFullPath($CaddyPath)
    if($CaddyPath -match '["\r\n]' -or -not (Test-Path -LiteralPath $CaddyPath -PathType Leaf)){throw 'Valid Caddy executable path required.'}
    if(-not (Test-Path -LiteralPath (Join-Path $State 'Caddyfile') -PathType Leaf)){throw 'Generate and validate the public Caddyfile first.'}
}
$config=Get-Content -LiteralPath (Join-Path $State 'router.json') -Raw | ConvertFrom-Json
if([string]::IsNullOrWhiteSpace($config.PublicBaseUrl)){throw 'This control script requires a separately initialized public Router.'}
if(-not (Test-Path -LiteralPath $RouterExe -PathType Leaf)){throw 'Router executable missing.'}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$user=[Security.Principal.WindowsIdentity]::GetCurrent().Name
$taskName='ChatGptBridge-PersonalRouter-'+$sid
$control=Join-Path $State 'public-control.json'
$status=Join-Path $State 'public-status.json'
function Set-Stop([bool]$Stop){[IO.File]::WriteAllText($control,('{"stop":'+$Stop.ToString().ToLowerInvariant()+'}'),[Text.Encoding]::UTF8)}
function Stop-Requested {
    try{return [bool]((Get-Content -LiteralPath $control -Raw | ConvertFrom-Json).stop)}catch{return $true}
}
function Save-Status([string]$Value,$Process,$ProxyProcess=$null){
    [ordered]@{status=$Value;updatedUtc=[DateTime]::UtcNow.ToString('o');supervisorPid=$PID;
        routerPid=$(if($null -ne $Process){$Process.Id}else{$null});
        caddyPid=$(if($null -ne $ProxyProcess){$ProxyProcess.Id}else{$null})} |
        ConvertTo-Json | Set-Content -LiteralPath $status -Encoding UTF8
}
switch($Mode){
    'Install' {
        $powershell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $arguments='-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "'+$PSCommandPath+'" -Mode Run -RouterExe "'+$RouterExe+'" -State "'+$State+'"'
        if($CaddyPath){$arguments+=' -CaddyPath "'+$CaddyPath+'"'}
        $action=New-ScheduledTaskAction -Execute $powershell -Argument $arguments
        $trigger=New-ScheduledTaskTrigger -AtLogOn -User $user
        $principal=New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
        $settings=New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable
        Set-Stop $true
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
        Write-Host "Registered personal Router logon task: $taskName. Caddy included: $([bool]$CaddyPath). Run -Mode Start when network configuration is ready."
    }
    'Start' {
        Set-Stop $false
        Enable-ScheduledTask -TaskName $taskName | Out-Null
        Start-ScheduledTask -TaskName $taskName
        Write-Host 'Start requested. Use -Mode Status and public HTTPS checks; running does not mean ready.'
    }
    'Stop' {
        Set-Stop $true
        Disable-ScheduledTask -TaskName $taskName | Out-Null
        Write-Host 'Stop requested for the personal Router task. Its supervisor terminates only the Router/Caddy processes it created.'
    }
    'Status' {
        Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue | Select-Object TaskName,State
        if(Test-Path -LiteralPath $status){Get-Content -LiteralPath $status -Raw}
        Write-Host 'Status is a local process snapshot. Check the public MCP/OAuth endpoints separately.'
    }
    'Run' {
        $lock=[IO.File]::Open((Join-Path $State 'public-supervisor.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        $stopFailure=$false
        try {
            while(-not (Stop-Requested)){
                $child=$null;$caddy=$null;$startedOwned=@()
                try {
                    $info=New-Object Diagnostics.ProcessStartInfo
                    $info.FileName=$RouterExe;$info.Arguments='serve --state "'+$State+'"'
                    $info.WorkingDirectory=Split-Path $RouterExe -Parent
                    $info.UseShellExecute=$false;$info.CreateNoWindow=$true
                    $info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
                    $child=New-Object Diagnostics.Process
                    $child.StartInfo=$info
                    if(-not $child.Start()){throw 'Router failed to start.'}
                    $startedOwned+=$child
                    $stdout=$child.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
                    $stderr=$child.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
                    if($CaddyPath){
                        $proxyInfo=New-Object Diagnostics.ProcessStartInfo
                        $proxyInfo.FileName=$CaddyPath;$proxyInfo.Arguments='run --config "'+(Join-Path $State 'Caddyfile')+'" --adapter caddyfile'
                        $proxyInfo.WorkingDirectory=Split-Path $CaddyPath -Parent
                        $proxyInfo.UseShellExecute=$false;$proxyInfo.CreateNoWindow=$true
                        $proxyInfo.RedirectStandardOutput=$true;$proxyInfo.RedirectStandardError=$true
                        $caddy=New-Object Diagnostics.Process
                        $caddy.StartInfo=$proxyInfo
                        if(-not $caddy.Start()){throw 'Caddy failed to start.'}
                        $startedOwned+=$caddy
                        $proxyStdout=$caddy.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
                        $proxyStderr=$caddy.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
                    }
                    Save-Status 'router-running-readiness-unverified' $child $caddy
                    while(-not (Stop-Requested) -and -not $child.HasExited -and ($null -eq $caddy -or -not $caddy.HasExited)){Start-Sleep -Seconds 2}
                }
                catch {Save-Status ('not-ready-'+$_.Exception.GetType().Name) $null}
                finally {
                    foreach($ownedProcess in $startedOwned){
                        try {
                            if(-not $ownedProcess.HasExited){
                                $ownedProcess.Kill()
                                if(-not $ownedProcess.WaitForExit(5000)){throw 'Owned child did not exit within the stop timeout.'}
                            }
                        } catch {
                            $stopFailure=$true
                            Save-Status 'owned-child-stop-needs-review' $null
                            Set-Stop $true
                        }
                    }
                    foreach($ownedProcess in @($caddy,$child)){
                        if($null -ne $ownedProcess){$ownedProcess.Dispose()}
                    }
                }
                if(-not (Stop-Requested)){Start-Sleep -Seconds 30}
            }
            if(-not $stopFailure){Save-Status 'stopped' $null}
        } finally {$lock.Dispose()}
    }
}
