# Puts together the NSIS that makes 64-bit installers: ./scripts/build-nsis-windows.ps1 -Output FOLDER [-Work FOLDER]
#
# NSIS publishes its compiler (makensis.exe) and the 32-bit start files and plug-ins only. The 64-bit ones are in its source and are built here with
# Visual Studio, unchanged. makensis.exe itself comes from the official package. It is a 32-bit program, but nothing of it gets into an installer.
#
# What is downloaded has a pinned hash. Visual Studio and Python are those of this computer, so BUILT-WITH.txt in the folder says which they were.
[CmdletBinding()]
param(
    # Gets the folder that has makensis.exe.
    [Parameter(Mandatory)] [string]$Output,
    [string]$Work = (Join-Path ([IO.Path]::GetTempPath()) 'passtunnel-nsis-build')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$version = '3.13'
$sconsVersion = '4.11.1'
$downloads = @{
    Package = @("https://downloads.sourceforge.net/project/nsis/NSIS%203/$version/nsis-$version.zip", 'ba63dffc4410ee89193e1cb5a41989991bd77c61068da17e3156d136b7b0b3d8')
    Source = @("https://downloads.sourceforge.net/project/nsis/NSIS%203/$version/nsis-$version-src.tar.bz2", 'a8ffe024602d46b6d766f9e1ce30c324ad2a24daeacd3efc2642d436a0c157ac')
    # What NSIS is built with. A wheel is a zip file.
    SCons = @("https://files.pythonhosted.org/packages/8e/43/d6285848e893c19682c06e92679dc1a07d37ff7ea148747b1df681ec496c/scons-$sconsVersion-py3-none-any.whl", '454cef364348053422696e3d2ecb4fa593c96a624f955842eaaea64f95c8d11d')
}

$null = New-Item -ItemType Directory -Force -Path $Work
$Work = (Resolve-Path -LiteralPath $Work).Path
$files = @{}
foreach ($name in $downloads.Keys) {
    $url, $hash = $downloads[$name]
    $file = Join-Path $Work ([IO.Path]::GetFileName(([Uri]$url).LocalPath))
    if (!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $hash) {
        Invoke-WebRequest -Uri $url -OutFile $file -TimeoutSec 180 -MaximumRetryCount 3 -RetryIntervalSec 5 -UserAgent 'curl/8'
    }
    $actual = (Get-FileHash -LiteralPath $file).Hash
    if ($actual -ne $hash) { throw "$url has the SHA-256 $actual, not $hash." }
    $files[$name] = $file
}

$build = Join-Path $Work 'build'
if (Test-Path -LiteralPath $build) { Remove-Item -LiteralPath $build -Recurse -Force }
$null = New-Item -ItemType Directory -Path $build
[IO.Compression.ZipFile]::ExtractToDirectory($files.Package, (Join-Path $build 'package'))
[IO.Compression.ZipFile]::ExtractToDirectory($files.SCons, (Join-Path $build 'scons'))
& (Join-Path ([Environment]::SystemDirectory) 'tar.exe') -xf $files.Source -C $build
if ($LASTEXITCODE -ne 0) { throw "tar failed with $LASTEXITCODE." }
$source = Join-Path $build "nsis-$version-src"

function Edit-Text([string]$Path, [string]$Old, [string]$New) {
    $text = [IO.File]::ReadAllText($Path)
    if ($text.Split($Old).Count -ne 2) { throw "$Path does not have `"$Old`" once." }
    [IO.File]::WriteAllText($Path, $text.Replace($Old, $New))
}
# These change how it is built, not what. The build asks for zlib, which only the compiler needs, and that is not built here.
$head = "def AddZLib(env, platform, alias='install-utils'):"
Edit-Text (Join-Path $source 'SCons/utils.py') $head "$head`n`treturn`n"
# SCons knows only the name of the 32-bit assembler.
$masm = Join-Path $build 'scons/SCons/Tool/masm.py'
Edit-Text $masm "env['AS']        = 'ml'" "env['AS']        = 'ml64'"
Edit-Text $masm "'`$AS `$ASFLAGS /c /Fo`$TARGET `$SOURCES'" "'`$AS `$ASFLAGS /c /Fo`$TARGET /Ta`$SOURCES'"

# The zlib start file is not used, but the compiler reads it before a script can choose another compression.
$prefix = Join-Path $build 'made'
$start = "import sys; sys.path.insert(0, sys.argv.pop(1)); import SCons.Script; SCons.Script.main()"
Push-Location $source
try {
    & python -c $start (Join-Path $build 'scons') TARGET_ARCH=amd64 TOOLSET=mslink,msvc,mslib,msvs,masm,install,filesystem VER_MAJOR=3 VER_MINOR=13 "PREFIX=$prefix" SOURCE_DATE_EPOCH=1790522928 `
        SKIPSTUBS=bzip2 SKIPPLUGINS=AdvSplash,Banner,BgImage,Dialer,InstallOptions,LangDLL,Library/TypeLib,Math,NSISdl,Splash,StartMenu,UserInfo,VPatch/Source/Plugin `
        SKIPUTILS=all SKIPMISC=all DOCTYPES=html install-stubs install-plugins | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The build of NSIS failed with $LASTEXITCODE." }
} finally { Pop-Location }

$nsis = Join-Path $build "package/nsis-$version"
$made = @(Get-ChildItem -Path "$prefix/Stubs/*-amd64-unicode") + @(Get-ChildItem -Path "$prefix/Plugins/amd64-unicode/*.dll")
foreach ($need in 'lzma_solid-amd64-unicode', 'System.dll', 'nsDialogs.dll', 'nsExec.dll') { if ($need -notin $made.Name) { throw "The build of NSIS made no $need." } }
$plugins = (New-Item -ItemType Directory -Force -Path "$nsis/Plugins/amd64-unicode").FullName
& "$PSScriptRoot/assert-windows-x64.ps1" -Path $made.FullName
foreach ($file in $made) {
    Copy-Item -LiteralPath $file.FullName -Destination $(if ($file.Extension -eq '.dll') { $plugins } else { "$nsis/Stubs" })
    Write-Host "$((Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant())  $($file.Name)"
}

# SCons takes the newest Visual Studio and its default tools. The start file says with which linker it was made.
$studio = @(& (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe') -latest -products '*' -format json | ConvertFrom-Json)[0]
$tools = (Get-Content -Raw -LiteralPath (Join-Path $studio.installationPath 'VC\Auxiliary\Build\Microsoft.VCToolsVersion.default.txt')).Trim()
$bytes = [IO.File]::ReadAllBytes("$nsis/Stubs/lzma_solid-amd64-unicode")
$optional = [BitConverter]::ToInt32($bytes, 60) + 24
$linker = "$($bytes[$optional + 2]).$($bytes[$optional + 3])"
if (!$tools.StartsWith("$linker.")) { throw "NSIS was linked by $linker, but Visual Studio's default tools are $tools." }
$python = "$(& python --version)" -replace '^Python '
$builtWith = "$version, its 64-bit parts built with Visual Studio $($studio.installationVersion) (C++ tools $tools), SCons $sconsVersion and Python $python"
[IO.File]::WriteAllText("$nsis/BUILT-WITH.txt", $builtWith)
Write-Host "NSIS $builtWith"

if (Test-Path -LiteralPath $Output) { Remove-Item -LiteralPath $Output -Recurse -Force }
$null = New-Item -ItemType Directory -Force -Path (Split-Path $Output)
Move-Item -LiteralPath $nsis -Destination $Output
