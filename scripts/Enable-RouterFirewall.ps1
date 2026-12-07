[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$RouterIp)
$ErrorActionPreference='Stop'
$principal=New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if(-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Run this script in an administrator PowerShell only on the Router PC.'}
$name='ChatGptBridge-LocalPilot-54643'
if(Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue){throw 'Rule already exists. Inspect it rather than silently broadening access.'}
New-NetFirewallRule -Name $name -DisplayName 'ChatGptBridge LocalPilot LAN only' -Direction Inbound `
    -Action Allow -Protocol TCP -LocalAddress $RouterIp -LocalPort 54643 `
    -RemoteAddress LocalSubnet -Profile Domain,Private | Out-Null
Write-Host 'Only 54643/TCP on the specified address, Domain/Private, LocalSubnet was allowed. No 8080/5432/other ports changed.'
