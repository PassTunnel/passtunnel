# Builds the two C libraries (docs/WINDOWS_C_INTERFACE.md) on a Windows runner as they are shipped, with the Swift
# runtime linked in, checks each from C# with Swift off the PATH, and measures them. -Variants also builds them with
# the Swift DLLs and tries ARM64, which takes several minutes more and never fails the run. A failed check does not stop the rest:
# the run fails at the end.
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

# The processor a DLL is for: 0x8664 is x64, 0xAA64 is ARM64.
function Get-Machine([string]$Dll) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Dll))
    try {
        $reader.BaseStream.Position = 0x3C
        $reader.BaseStream.Position = $reader.ReadInt32() + 4
        '0x{0:X4}' -f $reader.ReadUInt16()
    } finally {
        $reader.Dispose()
    }
}

# Builds a library in a folder of its own for each label, so that a DLL found there is from no other kind of build. Checks
# the processor, because swift build can succeed with a DLL for another one: Swift 6.4.1 ignores --triple here.
function Build-Library([string]$Name, [string]$Label, [string]$Machine, [string[]]$Options) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $scratch = Join-Path $env:RUNNER_TEMP "swift-$Label"
    & "$root/scripts/invoke-swift-windows.ps1" -TimeoutSeconds 1200 build --configuration release --scratch-path $scratch --product $Name @Options | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "swift build of $Name $Options failed with $LASTEXITCODE" }
    $found = @(Get-ChildItem -LiteralPath $scratch -Filter "$Name.dll" -File -Recurse | Sort-Object LastWriteTime -Descending)
    $dll = $found | Where-Object { (Get-Machine $_.FullName) -eq $Machine } | Select-Object -First 1
    if (-not $dll) {
        throw "no $Name.dll for $Machine in $scratch, only: $(($found | ForEach-Object { "$($_.FullName) ($(Get-Machine $_.FullName))" }) -join ', ')"
    }
    Write-Evidence ('{0} ({1}, {2}): built in {3:0} s, {4}' -f $dll.Name, $Label, $Machine, $clock.Elapsed.TotalSeconds, (Format-Size $dll.Length))
    Write-Evidence "  $($dll.FullName)"
    $dll.FullName
}

# The parts of Foundation that are in the DLLs of a folder, linked in or as a DLL. Every Swift module leaves its name in the
# descriptions of its types, and ICU leaves the name of its data.
function Get-FoundationPart([string]$Folder) {
    $parts = [ordered]@{
        Foundation = '(?<![A-Za-z0-9_])Foundation\x00'
        FoundationInternationalization = '(?<![A-Za-z0-9_])FoundationInternationalization\x00'
        ICU = 'icudt[0-9]+'
    }
    $texts = Get-ChildItem -LiteralPath $Folder -Filter '*.dll' | ForEach-Object { [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($_.FullName)) }
    $parts.Keys | Where-Object { @($texts) -cmatch $parts[$_] }
}

# The service must not have what it does not need (Sources/PassTunnelVPNConfig/OVPNSanitizer.swift). The app needs all of
# it, which shows that the search finds it.
function Assert-FoundationPart([string]$Folder) {
    $parts = @(Get-FoundationPart $Folder)
    Write-Evidence "  besides FoundationEssentials: $(if ($parts) { $parts -join ', ' } else { 'nothing' })"
    if ((Split-Path $Folder -Leaf) -eq 'PassTunnelServiceCore') {
        if ($parts) { throw "the service has $($parts -join ', ')" }
    } elseif ($parts.Count -ne 3) {
        throw 'the search for the parts of Foundation does not find those of the app, so it proves nothing for the service'
    }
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
    if ($Label -eq 'static' -and $runtime) { throw "needs Swift DLLs: $($runtime -join ', ')" }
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
        Assert-FoundationPart $folder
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

    $static = @('--static-swift-stdlib')
    $failed = @(foreach ($name in $libraries) {
        if (-not (Test-Step $name { Test-Library (Build-Library $name 'static' '0x8664' $static) 'static' })) { $name }
    })

    if ($Variants) {
        foreach ($name in $libraries) {
            $null = Test-Step "ARM64 $name" {
                # --arch sets the processor in SwiftPM's default build system. --triple leaves it at the runner's own.
                $dll = Build-Library $name 'arm64' '0xAA64' ($static + '--arch', 'aarch64')
                $folder = Join-Path $Output "arm64\$name"
                $null = New-Item -ItemType Directory -Force -Path $folder
                Copy-Item -LiteralPath $dll -Destination $folder
                Write-Evidence "  imports: $((Get-ForeignImport $folder) -join ', ')"
                Assert-FoundationPart $folder
                Write-Evidence '  not run: this machine is x64'
            }
        }
        foreach ($name in $libraries) {
            $null = Test-Step "dynamic $name" { Test-Library (Build-Library $name 'dynamic' '0x8664' @()) 'dynamic' }
        }
    }
    if ($failed) { throw "failed: $($failed -join ', ')" }
} finally {
    Pop-Location
    if ($env:GITHUB_STEP_SUMMARY) {
        '```', (Get-Content -LiteralPath $evidence -Raw), '```' | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
    }
}
