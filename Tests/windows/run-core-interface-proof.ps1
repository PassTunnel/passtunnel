# Builds the two C libraries (docs/WINDOWS_C_INTERFACE.md) on a Windows runner, checks each from C# with only the
# DLLs next to it that would be shipped, and measures them. -Variants also tries static linking and ARM64, which
# takes several minutes more and never fails the run. A failed check does not stop the rest: the run fails at the end.
[CmdletBinding()]
param(
    [switch]$Variants,
    [string]$Output = (Join-Path $env:RUNNER_TEMP 'passtunnel-core-interface')
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$fixtures = Join-Path $root 'fixtures'
$libraries = 'PassTunnelServiceCore', 'PassTunnelAppCore'
$swiftRoot = Join-Path $env:LOCALAPPDATA 'Programs\Swift'
$pathWithSwift = $env:PATH
$pathWithoutSwift = ($env:PATH -split ';' | Where-Object { $_ -and -not $_.StartsWith($swiftRoot, "OrdinalIgnoreCase") }) -join ';'
$null = New-Item -ItemType Directory -Force -Path $Output
$evidence = Join-Path $Output 'evidence.log'

function Write-Evidence([string]$Text) {
    Write-Host $Text
    Add-Content -LiteralPath $evidence -Value $Text
}

function Format-Size([long]$Bytes) { '{0:0.0} MB' -f ($Bytes / 1MB) }

function Build-Library([string]$Name, [string[]]$Options) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    & "$root/scripts/invoke-swift-windows.ps1" -TimeoutSeconds 1200 build --configuration release --product $Name @Options | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "swift build of $Name $Options failed with $LASTEXITCODE" }
    $bin = & swift build --configuration release --show-bin-path @Options
    if ($LASTEXITCODE -ne 0) { throw 'no bin path' }
    $dll = Get-ChildItem -LiteralPath $bin -Filter "$Name.dll" -File -Recurse | Select-Object -First 1
    if (-not $dll) { throw "$Name.dll is not in $bin" }
    Write-Evidence ('{0} {1}: built in {2:0} s, {3}' -f $dll.Name, "$Options", $clock.Elapsed.TotalSeconds, (Format-Size $dll.Length))
    $dll.FullName
}

function Invoke-Checks([string[]]$Arguments) {
    $lines = & $checks @Arguments
    if ($LASTEXITCODE -ne 0) {
        $lines | Out-Host
        throw ('the checks ({0}) failed with 0x{1:X8}' -f $Arguments[0], $LASTEXITCODE)
    }
    $lines
}

# The DLLs that a library or its Swift DLLs import and that are not in the folder.
function Get-ForeignImport([string]$Folder) {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $dumpbin = & $vswhere -latest -products '*' -find 'VC\Tools\MSVC\**\bin\Hostx64\x64\dumpbin.exe' | Select-Object -First 1
    if (-not $dumpbin) { return 'unknown (no dumpbin)' }
    Get-ChildItem -LiteralPath $Folder -Filter '*.dll' | ForEach-Object {
        & $dumpbin /nologo /dependents $_.FullName | Where-Object { $_ -match '^\s+\S+\.dll\s*$' } | ForEach-Object { $_.Trim() }
    } | Sort-Object -Unique | Where-Object { -not (Test-Path -LiteralPath (Join-Path $Folder $_)) }
}

# Puts a library and the Swift DLLs it loads into a folder of their own and checks it there, with Swift off the PATH.
function Test-Library([string]$Dll, [string]$Label) {
    $name = [IO.Path]::GetFileNameWithoutExtension($Dll)
    $folder = Join-Path $Output "$Label\$name"
    $null = New-Item -ItemType Directory -Force -Path $folder
    $runtime = @(Invoke-Checks 'load', $Dll | Where-Object { $_.StartsWith($swiftRoot, "OrdinalIgnoreCase") })
    Copy-Item -LiteralPath (@($Dll) + $runtime) -Destination $folder
    $env:PATH = $pathWithoutSwift
    try {
        $shipped = Join-Path $folder (Split-Path $Dll -Leaf)
        $elsewhere = @(Invoke-Checks 'load', $shipped | Where-Object { $_.StartsWith($swiftRoot, "OrdinalIgnoreCase") })
        if ($elsewhere) { throw "loaded from the toolchain: $elsewhere" }
        $files = Get-ChildItem -LiteralPath $folder -File | Sort-Object Length -Descending
        $total = ($files | Measure-Object Length -Sum).Sum
        Compress-Archive -Path "$folder\*" -DestinationPath "$folder.zip" -Force
        Write-Evidence "$name ($Label): $($files.Count) files, $(Format-Size $total), $(Format-Size (Get-Item "$folder.zip").Length) as a zip"
        $files | ForEach-Object { Write-Evidence ('  {0,-40} {1,12:N0} bytes' -f $_.Name, $_.Length) }
        Write-Evidence "  also imports: $((Get-ForeignImport $folder) -join ', ')"
        $log = Join-Path $Output "$name-$Label.log"
        try {
            Invoke-Checks 'check', $fixtures, $shipped, $log | ForEach-Object { Write-Evidence "  $_" }
        } catch {
            Write-Evidence "  last hostile case: $(Get-Content -LiteralPath $log -Tail 1 -ErrorAction SilentlyContinue)"
            throw
        }
    } finally {
        $env:PATH = $pathWithSwift
    }
}

# Writes a failure down and goes on. Returns whether it worked.
function Test-Step([string]$Title, [scriptblock]$Body) {
    try { & $Body | Out-Host; $true } catch { Write-Evidence "${Title}: FAILED: $($_.Exception.Message)"; $false }
}

Push-Location $root
try {
    Write-Evidence "$(& swift --version | Select-Object -First 1); $([Environment]::OSVersion.VersionString); .NET SDK $(& dotnet --version)"
    $artifacts = Join-Path $Output 'dotnet'
    & dotnet build "$PSScriptRoot/core-interface" --configuration Release --artifacts-path $artifacts | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'the C# checks do not build' }
    $checks = (Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Filter 'PassTunnel.CoreInterface.exe' -Recurse | Select-Object -First 1).FullName

    $failed = @(foreach ($name in $libraries) {
        if (-not (Test-Step $name { Test-Library (Build-Library $name @()) 'dynamic' })) { $name }
    })
    # The service must not load what it does not need (Sources/PassTunnelVPNConfig/OVPNSanitizer.swift).
    $unneeded = Get-ChildItem -Path "$Output\dynamic\PassTunnelServiceCore\*" -Include 'Foundation.dll', 'FoundationInternationalization.dll', '_FoundationICU.dll'
    if ($unneeded) {
        Write-Evidence "PassTunnelServiceCore: FAILED: loads $($unneeded.Name -join ', ')"
        $failed += 'the parts of Foundation the service loads'
    }

    if ($Variants) {
        foreach ($name in $libraries) {
            $null = Test-Step "static $name" { Test-Library (Build-Library $name @('--static-swift-stdlib')) 'static' }
        }
        foreach ($name in $libraries) {
            $null = Test-Step "ARM64 $name" {
                $bytes = [IO.File]::ReadAllBytes((Build-Library $name @('--triple', 'aarch64-unknown-windows-msvc')))
                $machine = [BitConverter]::ToUInt16($bytes, [BitConverter]::ToInt32($bytes, 0x3C) + 4)
                Write-Evidence ('  machine type 0x{0:X4} (ARM64 is 0xAA64); not run on this machine' -f $machine)
            }
        }
    }
    if ($failed) { throw "failed: $($failed -join ', ')" }
} finally {
    Pop-Location
    if ($env:GITHUB_STEP_SUMMARY) {
        '```', (Get-Content -LiteralPath $evidence -Raw), '```' | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
    }
}
