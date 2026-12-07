[CmdletBinding()]
param([string]$MakensisPath='')
$ErrorActionPreference='Stop'
if(-not $MakensisPath){$MakensisPath=(Get-Command makensis.exe -ErrorAction Stop).Source}
$id=[Guid]::NewGuid().ToString('N')
$tempRoot=[IO.Path]::GetFullPath($env:TEMP).TrimEnd('\')
$testFolder=Join-Path $tempRoot ('ChatGptBridgeEmployeeProtocolCheck-'+$id)
$registryBranch='Software\ChatGptBridgeEmployeeProtocolCheck-'+$id
$registry=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry32)
if($null -ne $registry.OpenSubKey($registryBranch)){throw 'Refusing an existing test registry branch.'}
New-Item -ItemType Directory -Path $testFolder | Out-Null
try {
    $installer=Join-Path (Split-Path $PSScriptRoot -Parent) 'installer\Employee.nsi'
    $directives=@(Get-Content -LiteralPath $installer | Where-Object {$_ -match '^\s*WriteRegStr HKCU "Software\\Classes\\chatgptbridge(?:\\|" )'})
    if($directives.Count -ne 4){throw 'Review the changed Employee protocol directives before updating this behavior check.'}
    $directives=$directives | ForEach-Object {$_.Replace('Software\Classes\chatgptbridge',$registryBranch)}
    $fixtureSource=Join-Path $testFolder 'ProtocolFixture.nsi'
    $fixtureExe=Join-Path $testFolder 'ProtocolFixture.exe'
    $source=@'
Unicode true
Name "ChatGptBridge Employee protocol fixture"
OutFile "${OUTPUT}"
InstallDir "C:\fixture path"
RequestExecutionLevel user
SilentInstall silent
AutoCloseWindow true
Section
  StrCpy $INSTDIR "C:\fixture path"
'@
    $source+="`r`n"+($directives -join "`r`n")+"`r`nSectionEnd`r`n"
    [IO.File]::WriteAllText($fixtureSource,$source,(New-Object Text.UTF8Encoding($false)))
    $prior=$ErrorActionPreference
    try {
        $ErrorActionPreference='Continue'
        & $MakensisPath /V2 /WX /INPUTCHARSET UTF8 "/DOUTPUT=$fixtureExe" $fixtureSource 2>&1 | ForEach-Object {Write-Output $_}
        $exit=$LASTEXITCODE
    } finally {$ErrorActionPreference=$prior}
    if($exit -ne 0){throw 'NSIS protocol fixture compile failed.'}
    $process=Start-Process -FilePath $fixtureExe -ArgumentList '/S' -WindowStyle Hidden -Wait -PassThru
    if($process.ExitCode -ne 0){throw 'NSIS protocol fixture execution failed.'}
    $key=$registry.OpenSubKey($registryBranch)
    if($null -eq $key){throw 'NSIS fixture did not register its test branch.'}
    try {
        if($key.GetValueNames() -notcontains 'URL Protocol' -or $key.GetValue('URL Protocol') -ne ''){throw 'URL Protocol registration missing.'}
    } finally {$key.Dispose()}
    $commandKey=$registry.OpenSubKey($registryBranch+'\shell\open\command')
    $iconKey=$registry.OpenSubKey($registryBranch+'\DefaultIcon')
    if($null -eq $commandKey -or $null -eq $iconKey){throw 'Protocol command or icon missing.'}
    try {
        if($commandKey.GetValue('') -cne '"C:\fixture path\ChatGptBridge.Local.exe" --open'){throw 'Protocol command lost required executable/argument quoting.'}
        if($iconKey.GetValue('') -cne '"C:\fixture path\ChatGptBridge.Local.exe",0'){throw 'Protocol icon lost required executable quoting.'}
    } finally {$commandKey.Dispose();$iconKey.Dispose()}
    Write-Host 'PASS: actual NSIS Employee protocol directives register quoted command and icon for an installation path containing spaces.'
    Write-Host 'The live chatgptbridge protocol and actual Employee installation were not modified.'
} finally {
    # Only the unique branch above and its verified temporary fixture directory may be removed.
    try {
        if($registryBranch -notmatch '^Software\\ChatGptBridgeEmployeeProtocolCheck-[0-9a-f]{32}$'){throw 'Unsafe test registry cleanup target.'}
        $registry.DeleteSubKeyTree($registryBranch,$false)
    } finally {$registry.Dispose()}
    $resolved=(Resolve-Path -LiteralPath $testFolder).Path
    if(-not $resolved.StartsWith($tempRoot+'\',[StringComparison]::OrdinalIgnoreCase) -or
       (Split-Path $resolved -Leaf) -cne ('ChatGptBridgeEmployeeProtocolCheck-'+$id) -or
       ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
       (Get-ChildItem -LiteralPath $resolved -Recurse -Force | Where-Object {($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0})){
        throw 'Unsafe test fixture cleanup target; files retained.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
