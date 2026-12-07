[CmdletBinding()]
param([string]$MakensisPath, [switch]$PortableOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Run packaging with PowerShell 7 on Windows x64.'
}
if (-not $PortableOnly -and -not $MakensisPath) {
    $command = Get-Command makensis.exe -ErrorAction SilentlyContinue
    $MakensisPath = if ($command) { $command.Source } else { Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe' }
}
if (-not $PortableOnly -and -not (Test-Path -LiteralPath $MakensisPath -PathType Leaf)) { throw 'NSIS is required for installer packaging.' }
function Invoke-Checked($Command, [string[]]$Arguments) {
    & $Command @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Build tool failed (exit $LASTEXITCODE)." }
}
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$version = [string]($version | Where-Object { $_ })
$release = Join-Path $root ('artifacts\' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $release | Out-Null
Push-Location $root
try {
    Invoke-Checked dotnet @('restore','ChatGptBridge.Local.slnx','--locked-mode')
    foreach ($item in @(
        @{ Project='ChatGptBridge.LocalRouter'; Folder='Router' },
        @{ Project='ChatGptBridge.LocalDesktop'; Folder='Desktop' }
    )) {
        $project = 'src/{0}/{0}.csproj' -f $item.Project
        Invoke-Checked dotnet @('publish',$project,'-c','Release','-r','win-x64','--self-contained','true','--no-restore','-o',(Join-Path $release $item.Folder))
    }
    foreach ($folder in @('Router','Desktop')) {
        Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $release $folder)
        if ($folder -eq 'Desktop') {
            $docs = New-Item -ItemType Directory -Path (Join-Path $release 'Desktop\docs')
            Copy-Item -LiteralPath (Join-Path $root 'docs\upstream-licenses') -Destination $docs.FullName -Recurse
        }
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs') -Destination (Join-Path $release 'Router') -Recurse
    $installedScripts = New-Item -ItemType Directory -Path (Join-Path $release 'Router\scripts')
    foreach ($name in @('Initialize-Router','Configure-PublicRouter','Control-PublicRouter','Router-Control','Run-RouterSupervisor','Enable-RouterFirewall','New-EmployeeEnrollment','Set-ChatGPTOAuth','Preflight')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "$name.ps1") -Destination $installedScripts.FullName
    }
    if (-not $PortableOnly) {
        foreach ($item in @(@{ Folder='Desktop'; Definition='Employee' }, @{ Folder='Router'; Definition='Router' })) {
            $name = 'ChatGptBridge-{0}-{1}-Setup.exe' -f $version,$item.Folder
            $payload = Join-Path $release $item.Folder
            $manifest = Join-Path $release ($item.Folder + '-uninstall.nsh')
            $entries = Get-ChildItem -LiteralPath $payload -Recurse
            $directives = foreach ($entry in ($entries | Sort-Object { $_.FullName.Length } -Descending)) {
                $path = [IO.Path]::GetRelativePath($payload,$entry.FullName)
                if ($path -match '["$\r\n]') { throw 'Unsafe character in payload path.' }
                $directive = if ($entry.PSIsContainer) { 'RMDir' } else { 'Delete' }
                '{0} "$INSTDIR\{1}"' -f $directive,$path
            }
            Set-Content -LiteralPath $manifest -Value $directives -Encoding utf8
            Invoke-Checked $MakensisPath @('/V2','/WX','/INPUTCHARSET','UTF8',
                ('/DPAYLOAD='+$payload),('/DUNINSTALL='+$manifest),('/DOUTPUT='+(Join-Path $release $name)),
                (Join-Path $root ('installer\'+$item.Definition+'.nsi')))
        }
    }
    $zip = Join-Path $release ("ChatGptBridge-$version-windows-x64.zip")
    Compress-Archive -LiteralPath (Join-Path $release 'Router'),(Join-Path $release 'Desktop') -DestinationPath $zip
    Get-ChildItem -LiteralPath $release -File | Where-Object Extension -In '.exe','.zip' | Sort-Object Name | ForEach-Object {
        (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()+'  '+$_.Name
    } | Set-Content -LiteralPath (Join-Path $release 'SHA256SUMS.txt') -Encoding ASCII
    Write-Output $release
} finally { Pop-Location }
