# Builds the start probe of issue #408 on Windows: ./Tests/windows/start-probe/build.ps1 -Nsis FOLDER -Output FOLDER
# -Nsis is what scripts/build-nsis-windows.ps1 made.
param([Parameter(Mandatory)] [string]$Nsis, [Parameter(Mandatory)] [string]$Output)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
$null = New-Item -ItemType Directory -Force -Path $Output
$Output = (Resolve-Path -LiteralPath $Output).Path
$work = Join-Path ([IO.Path]::GetTempPath()) 'passtunnel-start-probe'
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
$null = New-Item -ItemType Directory -Path $work

$studio = & (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe') -latest -products '*' -property installationPath
function Invoke-Compiler([string]$Architecture, [string]$Command) {
    $file = Join-Path $work 'compile.cmd'
    Set-Content -LiteralPath $file -Encoding ascii -Value '@echo off', "call `"$studio\VC\Auxiliary\Build\vcvarsall.bat`" $Architecture >nul || exit /b 1", "cd /d `"$work`"", $Command
    & cmd.exe /d /c $file | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The compiler failed with $LASTEXITCODE." }
}
# /MT: needs no Visual C++ on the other computer.
$compile = 'cl /nologo /W3 /WX /O2 /MT /DUNICODE /D_UNICODE'
$link = '/link /MANIFEST:EMBED /DEPENDENTLOADFLAG:0x800'
foreach ($bits in @{ Name = '64'; Architecture = 'x64' }, @{ Name = '32'; Architecture = 'x64_x86' }) {
    Invoke-Compiler $bits.Architecture "$compile `"$PSScriptRoot\control.c`" $link /SUBSYSTEM:WINDOWS /OUT:control-$($bits.Name).exe user32.lib"
}

$common = '/V2', '/WX', "/DPICTURE=$root\packaging\windows\pictures\page-100.bmp", "/DICON=$root\windows\PassTunnel.App\Assets\PassTunnel.ico"
$shells = [ordered]@{ 'shell-64' = @('/DTARGET64'); 'bare-32' = @('/DBARE'); 'shell-32' = @(); 'shell-32-no-nx' = @('/DNO_NX') }
foreach ($name in $shells.Keys) {
    $defines = $shells[$name]
    & "$Nsis/makensis.exe" @common @defines "/DOUTPUT=$work\$name.exe" "$PSScriptRoot\shell.nsi" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makensis failed with $LASTEXITCODE for $name." }
}

# In the order of the list in start-probe.cpp
$names = 'control-64', 'shell-64', 'control-32', 'bare-32', 'shell-32', 'shell-32-no-nx'
# Each file must be what its name says, or the comparison is worth nothing.
foreach ($name in $names) {
    $bytes = [IO.File]::ReadAllBytes("$work/$name.exe")
    $header = [BitConverter]::ToInt32($bytes, 60)
    $machine = [BitConverter]::ToUInt16($bytes, $header + 4)
    $flags = [BitConverter]::ToUInt16($bytes, $header + 94)
    Write-Host ('{0}: machine {1:x}, DllCharacteristics {2:x}' -f $name, $machine, $flags)
    if ($machine -ne $(if ($name -like '*-64') { 0x8664 } else { 0x14c })) { throw "$name is for another processor." }
    if ([bool]($flags -band 0x100) -eq ($name -like '*no-nx')) { throw "$name has the wrong mark for DEP." }
}
$number = 101
Set-Content -LiteralPath "$work/programs.rc" -Encoding ascii -Value ($names | ForEach-Object { "$number RCDATA `"$_.exe`""; $number++ })
Invoke-Compiler x64 "rc /nologo programs.rc && $compile /std:c++17 /EHsc `"$PSScriptRoot\start-probe.cpp`" programs.res $link /OUT:Start-probe.exe version.lib advapi32.lib user32.lib shell32.lib ole32.lib"

Copy-Item -LiteralPath "$work/Start-probe.exe", "$PSScriptRoot/README.txt" -Destination $Output
$sums = 'README.txt', 'Start-probe.exe' | ForEach-Object { "$((Get-FileHash -LiteralPath "$Output/$_").Hash.ToLowerInvariant())  $_" }
[IO.File]::WriteAllText("$Output/SHA256SUMS.txt", ($sums -join "`n") + "`n")
$sums | Out-Host
