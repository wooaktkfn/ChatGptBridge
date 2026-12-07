[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$CallbackUri,
    [string]$TunnelResource='',
    [string]$RouterExe=(Join-Path (Split-Path $PSScriptRoot -Parent) 'ChatGptBridge.LocalRouter.exe'),
    [string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgeLocalRouter')
)
$ErrorActionPreference='Stop'
$argsList=@('set-oauth','--callback',$CallbackUri,'--state',$State)
if($TunnelResource){$argsList+=@('--resource',$TunnelResource)}
& $RouterExe @argsList
if($LASTEXITCODE -ne 0){throw 'OAuth settings were not accepted.'}
Write-Host 'Pause mutations, stop only the LocalPilot supervisor, then start it again. Existing 0.2 is unchanged.'
