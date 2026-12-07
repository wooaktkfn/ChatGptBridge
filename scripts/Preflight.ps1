[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$ports = 80,443,54643,54644,8462
[pscustomobject]@{
    Windows11 = $IsWindows -and [Environment]::OSVersion.Version.Build -ge 22000
    Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    PowerShell = $PSVersionTable.PSVersion
    GitAvailable = [bool](Get-Command git -ErrorAction SilentlyContinue)
    DotnetAvailable = [bool](Get-Command dotnet -ErrorAction SilentlyContinue)
    NsisAvailable = [bool](Get-Command makensis.exe -ErrorAction SilentlyContinue) -or
        (Test-Path -LiteralPath (Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'))
    ExistingBridgeState = @(Get-ChildItem -LiteralPath $env:LOCALAPPDATA -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -Like 'ChatGptBridge*' | Select-Object -ExpandProperty Name)
    ListeningPorts = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
        Where-Object LocalPort -In $ports | Select-Object -ExpandProperty LocalPort -Unique)
}
