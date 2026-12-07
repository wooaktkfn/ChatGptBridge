[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidatePattern('^[A-Za-z0-9_-]{1,64}$')][string]$EmployeeId,
    [string]$RouterExe=(Join-Path (Split-Path $PSScriptRoot -Parent) 'ChatGptBridge.LocalRouter.exe'),
    [string]$State=(Join-Path $env:LOCALAPPDATA 'ChatGptBridgeLocalRouter')
)
$ErrorActionPreference='Stop'
$folder=Join-Path $State 'invitations'
$path=Join-Path $folder ($EmployeeId+'-'+[Guid]::NewGuid().ToString('N')+'.cgb')
& $RouterExe invite --employee $EmployeeId --out $path --state $State
if($LASTEXITCODE -ne 0){throw 'Invitation not issued. Do not send any previous file as a replacement.'}
Write-Host 'Send only this employee-specific .cgb file and the Employee Setup through an approved private channel.'
Write-Host 'Do not send router.json, runner.json, secrets.dpapi, runtime-key.dpapi.txt, OAuth client secret or the Router state directory.'
