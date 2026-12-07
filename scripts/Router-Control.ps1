[CmdletBinding()]
param(
    [ValidateSet('Install','Start','Stop','Status')][string]$Mode='Status',
    [string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgeLocalRouter')
)
$ErrorActionPreference='Stop'
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskName='ChatGptBridge-LocalPilot-'+$sid
$control=Join-Path $State 'control.json'
function Set-Control([bool]$Stop){
    @{stop=$Stop}|ConvertTo-Json|Set-Content -LiteralPath $control -Encoding UTF8
}
switch($Mode){
    'Install' {
        $runner=Get-Content -LiteralPath (Join-Path $State 'runner.json') -Raw|ConvertFrom-Json
        $script=Join-Path $runner.ScriptsPath 'Run-RouterSupervisor.ps1'
        if(-not (Test-Path -LiteralPath $script)){throw 'Supervisor script not found.'}
        if(Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue){throw 'Task exists. Use Start/Stop; do not overwrite its policy.'}
        $action=New-ScheduledTaskAction -Execute "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" `
            -Argument ('-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "'+$script+'" -State "'+$State+'"')
        $trigger=New-ScheduledTaskTrigger -AtLogOn -User $sid
        $principal=New-ScheduledTaskPrincipal -UserId $sid -LogonType Interactive -RunLevel Limited
        $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) `
            -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -StartWhenAvailable
        Set-Control $false
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings | Out-Null
        Start-ScheduledTask -TaskName $taskName
    }
    'Start' {Set-Control $false;Enable-ScheduledTask -TaskName $taskName|Out-Null;Start-ScheduledTask -TaskName $taskName}
    'Stop' {
        # Pause employee mutations first. No global process termination.
        Set-Control $true
        Disable-ScheduledTask -TaskName $taskName | Out-Null
        for($i=0;$i -lt 45;$i++){
            $task=Get-ScheduledTask -TaskName $taskName
            if($task.State -ne 'Running'){break}
            Start-Sleep -Seconds 2
        }
        Write-Host 'Stop requested. Confirm task is not Running before updating files or starting again.'
    }
    'Status' {
        Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue|Select-Object TaskName,State
        $path=Join-Path $State 'status.json'
        if(Test-Path -LiteralPath $path){Get-Content -LiteralPath $path}
        $cfg=Get-Content -LiteralPath (Join-Path $State 'router.json') -Raw|ConvertFrom-Json
        try{Invoke-RestMethod ($cfg.BaseUrl.TrimEnd('/')+'/health/ready') -TimeoutSec 5}catch{Write-Host 'Router HTTPS not ready.'}
        try{Invoke-RestMethod 'http://127.0.0.1:8462/readyz' -TimeoutSec 5}catch{Write-Host 'LocalPilot tunnel not ready.'}
    }
}
