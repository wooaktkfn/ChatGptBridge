[CmdletBinding()]
param([string]$MakensisPath, [string]$CaddyPath, [switch]$Package, [switch]$InstallSmoke)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$legacy = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
function Invoke-Checked($Command, [string[]]$Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Quality Gate command failed (exit $LASTEXITCODE)." }
}
Push-Location $root
try {
    Invoke-Checked dotnet @('restore','ChatGptBridge.Local.slnx','--locked-mode')
    Invoke-Checked dotnet @('build','ChatGptBridge.Local.slnx','-c','Release','--no-restore')
    Invoke-Checked dotnet @('test','ChatGptBridge.Local.slnx','-c','Release','--no-build','--logger','trx','--results-directory','artifacts/TestResults')
    Invoke-Checked $legacy @('-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'Test-PersonalPackaging.ps1'))
    if ($Package) {
        if (-not $MakensisPath) { $MakensisPath = Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe' }
        & (Join-Path $PSScriptRoot 'Test-EmployeeProtocolInstaller.ps1') -MakensisPath $MakensisPath
        $release = & (Join-Path $PSScriptRoot 'Build-LocalPilot.ps1') -MakensisPath $MakensisPath
        Invoke-Checked $legacy @('-NoProfile','-NonInteractive','-File',(Join-Path $root 'tests\Windows\Test-EmployeeStartup.ps1'),'-EmployeeDirectory',(Join-Path $release 'Desktop'))
        if ($CaddyPath) {
            Invoke-Checked $legacy @('-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'Test-PublicProxy.ps1'),
                '-RouterExe',(Join-Path $release 'Router\ChatGptBridge.LocalRouter.exe'),'-CaddyPath',$CaddyPath)
        } else { Write-Host 'Caddy proxy: NOT_RUN' }
        if ($InstallSmoke) { & (Join-Path $root 'tests\Windows\Test-Install.ps1') -PackageDirectory $release }
        Write-Host "Package: $release"
    }
} finally { Pop-Location }
