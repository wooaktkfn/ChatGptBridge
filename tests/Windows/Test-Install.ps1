[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
$uninstallRoot = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
$protocol = 'HKCU:\Software\Classes\chatgptbridge'
if ((Test-Path -LiteralPath $protocol) -or
    (Test-Path -LiteralPath (Join-Path $uninstallRoot 'ChatGptBridgeRouter')) -or
    (Test-Path -LiteralPath (Join-Path $uninstallRoot 'ChatGptBridgeDesktop')) -or
    (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Programs\ChatGptBridgeLocal')) -or
    (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'Programs\ChatGptBridgePersonalRouter'))) {
    throw 'Use a clean user or runner for installation smoke testing.'
}
$fixture = Join-Path (Split-Path (Resolve-Path -LiteralPath $PackageDirectory).Path -Parent) ('ChatGptBridge 설치 확인 '+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
foreach ($item in @(@{Name='Router';Executable='ChatGptBridge.LocalRouter.exe'},@{Name='Desktop';Executable='ChatGptBridge.Local.exe'})) {
    $name = $item.Name
    $dir = Join-Path $fixture $name
    $product = Join-Path $uninstallRoot "ChatGptBridge$name"
    $setup = @(Get-ChildItem -LiteralPath $PackageDirectory -File -Filter "ChatGptBridge-*-$name-Setup.exe")
    if ($setup.Count -ne 1) { throw "Expected a single $name setup executable." }
    $exe = Join-Path $dir $item.Executable
    $uninstall = Join-Path $dir 'Uninstall.exe'
    $marker = Join-Path $dir 'fixture-user-file.txt'
    $fixtureContentWritten = $false
    try {
        if ($name -eq 'Desktop') {
            $sentinel = '"C:\ChatGptBridge-Protocol-Test\Other.exe"'
            $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\Classes\chatgptbridge\shell\open\command')
            $key.SetValue('', $sentinel)
            $key.Dispose()
            try {
                $blocked = Start-Process -FilePath $setup[0].FullName -ArgumentList "/S /D=$dir" -WindowStyle Hidden -PassThru -Wait
                if ($blocked.ExitCode -eq 0 -or (Test-Path -LiteralPath $dir) -or
                    (Get-Item -LiteralPath "$protocol\shell\open\command").GetValue('') -cne $sentinel) {
                    throw 'Desktop Setup did not preserve an existing URI handler.'
                }
            } finally {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('Software\Classes\chatgptbridge',$false)
            }
        }
        foreach ($attempt in 1..2) {
            $installed = Start-Process -FilePath $setup[0].FullName -ArgumentList "/S /D=$dir" -WindowStyle Hidden -PassThru -Wait
            if ($installed.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $exe) -or
                -not (Test-Path -LiteralPath $uninstall) -or
                (Get-ItemPropertyValue -LiteralPath $product -Name InstallLocation) -ne $dir) { throw "$name Setup failed." }
            if ($attempt -eq 1) {
                $expected = Join-Path $PackageDirectory $name
                $payload = @(Get-ChildItem -LiteralPath $expected -File -Recurse)
                $installedFiles = @(Get-ChildItem -LiteralPath $dir -File -Recurse | Where-Object Name -ne 'Uninstall.exe')
                if ($installedFiles.Count -ne $payload.Count) { throw "$name payload count differs. Expected $($payload.Count), installed $($installedFiles.Count)." }
                foreach ($file in $payload) {
                    $copy = Join-Path $dir ([IO.Path]::GetRelativePath($expected,$file.FullName))
                    if ((Get-FileHash -LiteralPath $copy).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) {
                        throw "$name installed file differs from the staged package."
                    }
                }
                Set-Content -LiteralPath $marker -Value 'keep this user file'
                $fixtureContentWritten = $true
            }
            else { if ((Get-Content -LiteralPath $marker -Raw).Trim() -ne 'keep this user file') { throw 'Reinstall modified the user file.' } }
        }
        if ($name -eq 'Router') {
            & $exe help | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Installed self-contained Router failed to run.' }
        } else {
            $handler = (Get-Item -LiteralPath "$protocol\shell\open\command").GetValue('')
            if ($handler -cne ('"'+$exe+'" --open')) { throw 'Desktop URI command mismatch.' }
        }
    } finally {
        if (Test-Path -LiteralPath $uninstall) {
            # NSIS normally detaches a temporary copy. Run our own copy to observe its actual exit code.
            $uninstallerCopy = Join-Path $fixture "$name-uninstall.exe"
            Copy-Item -LiteralPath $uninstall -Destination $uninstallerCopy
            $removed = Start-Process -FilePath $uninstallerCopy -ArgumentList "/S _?=$dir" -WindowStyle Hidden -PassThru -Wait
            Remove-Item -LiteralPath $uninstallerCopy
            $stillRegistered = Test-Path -LiteralPath $product
            $exeRemains = Test-Path -LiteralPath $exe
            $userFileLost = $fixtureContentWritten -and -not (Test-Path -LiteralPath $marker)
            if ($removed.ExitCode -ne 0 -or $stillRegistered -or $exeRemains -or $userFileLost) {
                throw "$name uninstall returned $($removed.ExitCode). Registered=$stillRegistered, executable remains=$exeRemains, fixture data lost=$userFileLost. Directory: $dir"
            }
        }
    }
    if ($name -eq 'Desktop' -and (Test-Path -LiteralPath $protocol)) { throw 'Desktop URI registration was retained after removing the test installation.' }
}
Write-Host 'PASS: actual Router and Desktop install, reinstall and uninstall in a spaced Unicode path, retaining a user fixture.'
