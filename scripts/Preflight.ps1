[CmdletBinding()]
param(
    [string]$CaddyPath,
    [string]$TunnelClientPath,
    [switch]$CheckInternet
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'ChatGptBridge requires Windows 11 x64.' }
$root = Split-Path $PSScriptRoot -Parent
$ports = 80,443,54643,54644,8462
function Resolve-ToolFile([string]$ExplicitPath,[string]$CommandName) {
    if ($ExplicitPath) { return Test-Path -LiteralPath $ExplicitPath -PathType Leaf }
    return [bool](Get-Command $CommandName -ErrorAction SilentlyContinue)
}
$sdk = $null
$requiredSdk = $null
$globalConfig = Join-Path $root 'global.json'
if (Test-Path -LiteralPath $globalConfig) {
    $requiredSdk = (Get-Content -LiteralPath $globalConfig -Raw | ConvertFrom-Json).sdk.version
}
if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    $sdks = @(dotnet --list-sdks)
    if ($LASTEXITCODE -eq 0) { $sdk = @($sdks | ForEach-Object { ($_ -split ' ',2)[0] }) }
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
$network = if ($CheckInternet) {
    foreach ($hostName in @('github.com','api.nuget.org','api.openai.com','chatgpt.com')) {
        $tcp = [Net.Sockets.TcpClient]::new()
        try { [pscustomobject]@{Host=$hostName;CanConnect443=($tcp.ConnectAsync($hostName,443).Wait(3000) -and $tcp.Connected)} }
        catch { [pscustomobject]@{Host=$hostName;CanConnect443=$false} }
        finally { $tcp.Dispose() }
    }
} else { 'NOT_RUN' }
[pscustomobject]@{
    Windows11 = [Environment]::OSVersion.Version.Build -ge 22000
    Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    PowerShell = $PSVersionTable.PSVersion
    IsAdministrator = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    GitAvailable = [bool](Get-Command git -ErrorAction SilentlyContinue)
    RequiredSdk = $requiredSdk
    RequiredSdkPresent = ($null -eq $requiredSdk -or $requiredSdk -in $sdk)
    NsisAvailable = (Resolve-ToolFile '' 'makensis.exe') -or
        (Test-Path -LiteralPath (Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'))
    CaddyAvailable = Resolve-ToolFile $CaddyPath 'caddy.exe'
    TunnelClientAvailable = Resolve-ToolFile $TunnelClientPath 'tunnel-client.exe'
    UriHandlerPresent = Test-Path -LiteralPath 'Registry::HKEY_CLASSES_ROOT\chatgptbridge\shell\open\command'
    ExistingBridgeState = @(Get-ChildItem -LiteralPath $env:LOCALAPPDATA -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -Like 'ChatGptBridge*' | Select-Object -ExpandProperty Name)
    ListeningPorts = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
        Where-Object LocalPort -In $ports | Select-Object -ExpandProperty LocalPort -Unique)
    Internet = $network
}
