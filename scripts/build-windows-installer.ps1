# Builds the installer for Windows, docs/WINDOWS_INSTALLER.md. On Windows only, with PowerShell 7, a .NET 10 SDK, Python 3 and Visual Studio's C++ tools:
#
#   ./scripts/build-windows-installer.ps1 -Version 1.9.0 -ServiceCore PassTunnelServiceCore.dll -AppCore PassTunnelAppCore.dll -Connect connect -Output out
#
# makes in the folder -Output:
#   PassTunnel-1.9.0-Windows-x64.exe
#   PassTunnel-1.9.0-Windows-SHA256SUMS.txt
#   PassTunnel-1.9.0-Windows-third-party-source.zip    the source the GPL wants to be offered in the same place
#
# Everything that is downloaded has a pinned hash: here, in build-nsis-windows.ps1, or in the lock files beside the projects. Nothing is installed on
# this computer. Visual Studio is the one that is there, and the list of versions in the installer says which one that was.
# With -PackagesOnly it only gets the packages of our programs and checks them, which takes a minute.
[CmdletBinding(DefaultParameterSetName = 'Installer')]
param(
    [Parameter(Mandatory)] [ValidatePattern('^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})(-beta\.[1-9][0-9]{0,3})?$')] [string]$Version,
    # Both built with --static-swift-stdlib.
    [Parameter(Mandatory, ParameterSetName = 'Installer')] [string]$ServiceCore,
    [Parameter(Mandatory, ParameterSetName = 'Installer')] [string]$AppCore,
    # The folder that build-windows-connect.sh has made, on Linux.
    [Parameter(Mandatory, ParameterSetName = 'Installer')] [string]$Connect,
    [Parameter(Mandatory, ParameterSetName = 'Installer')] [string]$Output,
    # Downloads and intermediate files. A second build with the same folder downloads nothing.
    [string]$Work = (Join-Path ([IO.Path]::GetTempPath()) 'passtunnel-installer-build'),
    # A script that signs the file whose path it gets.
    [Parameter(ParameterSetName = 'Installer')] [string]$SignWith,
    # For a test build that nobody else gets.
    [Parameter(ParameterSetName = 'Installer')] [switch]$NoSource,
    # Only with -NoSource: another public key for the app's updates than windows/Shared/update-key.pem, and another server than GitHub to look for them.
    [Parameter(ParameterSetName = 'Installer')] [string]$UpdateKey,
    [Parameter(ParameterSetName = 'Installer')] [ValidatePattern('^http://127\.0\.0\.1:[0-9]+$')] [string]$UpdateServer,
    [Parameter(Mandatory, ParameterSetName = 'Packages')] [switch]$PackagesOnly
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
# Whoever has the private half of another key could update the PCs of everybody.
if (($UpdateKey -or $UpdateServer) -and !$NoSource) { throw '-UpdateKey and -UpdateServer are only for a test build, which -NoSource makes.' }
if (!$PackagesOnly) {
    if ($UpdateKey) { $UpdateKey = (Resolve-Path -LiteralPath $UpdateKey).Path }
    $ServiceCore = (Resolve-Path -LiteralPath $ServiceCore).Path
    $AppCore = (Resolve-Path -LiteralPath $AppCore).Path
    $Connect = (Resolve-Path -LiteralPath $Connect).Path
    if ($SignWith) { $SignWith = (Resolve-Path -LiteralPath $SignWith).Path }
    $null = New-Item -ItemType Directory -Force -Path $Output
    $Output = (Resolve-Path -LiteralPath $Output).Path
}
$null = New-Item -ItemType Directory -Force -Path $Work
$Work = (Resolve-Path -LiteralPath $Work).Path
$tar = Join-Path ([Environment]::SystemDirectory) 'tar.exe'

# ---------------------------------------------------------------- what is pinned

# .NET 10 gets updates until 2028-11-14. A new version needs the hashes of its packages, as nuget.org's catalog has them (SHA-512). These are
# the ones that .NET adds by itself and has in no lock file, and the compiler. All others are in packages.*.lock.json beside each project.
$dotnetVersion = '10.0.16'
$dotnetPackages = @{
    'microsoft.netcore.app.runtime.win-x64' = 'gnVIqE78xDQTDYvgtPmXeD34YvMTOsNE31MFmnYTA3C+WtfW89ZOdaNaSsA44q5dKJwxEtxy1WKgVhJQmFxW9A=='
    'microsoft.netcore.app.host.win-x64' = 'FA8DSWVEJ9Skq8/aHvJjddf8/yeOthgNK0EO82vMq+y9vr7hlLAD8ZA3Nw6IQU0kyWF2aLfo2yt9eZL/U3IvZA=='
    'microsoft.netcore.app.runtime.nativeaot.win-x64' = '6Kd3q0lsxK1YpVmCe8/1C7pT3PesT5t5iOV8jtTuoJpBedk9pI+b2XbSAVPfffB8m+JLmg7yXK1rAd/J1bLmiw=='
    'runtime.win-x64.microsoft.dotnet.ilcompiler' = 'RY/nfkRjl1XrYQqd8yBH+UsQTHWFlOiZjcELwGRJIsHDV7wo9kYa2Vz4inLsNopHCK+QoHtCLNAQ2lm+RCGsxw=='
    'microsoft.dotnet.ilcompiler' = '9IOis59P2OpV3aM+Yb2OI0nCQyKpftpaTWrQ26ycZlOoQ7meLGBka4sSYCVvkWo79arW4mH1kYF5H8706Qsgig=='
}
$openvpnVersion = '2.7.10-I001'
$driverVersion = '2.8.15'
$tapVersion = '9.27.0'
$downloads = @{
    OpenVpn = @('https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.10-I001-amd64.msi', '77b20c83628280422ca04d8979ff61e5871592283231b258eec63afd1e8f3bc3')
    # What OpenVPN's package is built with, version.m4 in openvpn-build.
    Driver = @('https://github.com/OpenVPN/ovpn-dco-win/releases/download/2.8.15/ovpn-dco-win-2.8.15-amd64.zip', 'a12f690000b6d9232fa929f2e8a9a3a1f07aa99f29b821aac9d36e08528d5701')
    TapDriver = @('https://github.com/OpenVPN/tap-windows6/releases/download/9.27.0/dist.win10.zip', '36e2609b7ceefedcb978ce5c48caf9e0e5af83423717c4e2e3c1d7ebca8f62a5')
    OpenVpnSource = @('https://swupdate.openvpn.org/community/releases/openvpn-2.7.10.tar.gz', '0584613ade97a5ab67bf3e7b99feaaf6a70d50f8a2600a66cc32ed2458d64d63')
    LzoSource = @('https://www.oberhumer.com/opensource/lzo/download/lzo-2.10.tar.gz', 'c0f892943208266f9b6543b3ae308fab6284c5c90e627931446fb49b4221a072')
    Lz4Source = @('https://github.com/lz4/lz4/releases/download/v1.11.1/lz4-1.11.1.tar.gz', '683fed08a844ad012196381e40badf80c0bbe4962959761416d41c9e67d77ec7')
    Pkcs11Source = @('https://github.com/OpenSC/pkcs11-helper/releases/download/pkcs11-helper-1.31.0/pkcs11-helper-1.31.0.tar.bz2', '46f0067bccd7be2c28f88b8bca775172b9e52fb6fc1280b44ca8bb831433fef9')
}
# Who has signed what is not ours. The whole name, because anybody can get a certificate that has one of these words somewhere in it.
$openvpnSigner = '^CN=OpenVPN Inc\., O=OpenVPN Inc\., L=[^,=]+, S=[^,=]+, C=US(,|$)'
$microsoft = 'O=Microsoft Corporation, L=Redmond, S=Washington, C=US$'
$microsoftSigner = "^CN=(Microsoft Corporation|Microsoft Windows Software Compatibility Publisher), $microsoft"
$driverSigner = "^CN=Microsoft Windows Hardware Compatibility Publisher, $microsoft"
# A commit's name is the hash of its content. With what is taken of it, if not everything.
$repositories = @{
    'openvpn-build' = @('https://github.com/OpenVPN/openvpn-build', 'e212936879e7f25ae08c85ca839d60109c5bb963')
    'ovpn-dco-win' = @('https://github.com/OpenVPN/ovpn-dco-win', 'a9e9f5d546c2beebb07b29867e42692b6241eeb5')
    'tap-windows6' = @('https://github.com/OpenVPN/tap-windows6', '0cad8664c2a51832df61f2e1853b6da317d1c129')
    # How LZO and LZ4 are built: the commit that openvpn-build has as src/vcpkg.
    'vcpkg' = @('https://github.com/microsoft/vcpkg', 'fc552522c802fb725096eae0db11a108133b08e7',
        'LICENSE.txt', 'ports/lzo', 'ports/lz4', 'ports/vcpkg-cmake', 'ports/vcpkg-cmake-config')
}

# ---------------------------------------------------------------- tools

# A build takes long until it gets to the files, so what is wrong with them is collected and told at once.
$problems = [Collections.Generic.List[string]]::new()

# What a part sets, it alone sees.
function Invoke-Part([scriptblock]$Part) {
    try { & $Part | Out-Host } catch { $problems.Add($_.Exception.Message) }
}

function Assert-NoProblem([string]$Stage) {
    if ($problems.Count) { throw "${Stage}, problems: $($problems.Count)`n$($problems -join "`n")" }
}

function Get-Pinned([string]$Name) {
    $url, $hash = $downloads[$Name]
    $file = Join-Path $Work ([IO.Path]::GetFileName(([Uri]$url).LocalPath))
    if (!(Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $hash) {
        Write-Host "Downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $file -TimeoutSec 180 -MaximumRetryCount 3 -RetryIntervalSec 5 -UserAgent 'curl/8'
    }
    $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ($actual -ne $hash) { throw "$url has the SHA-256 $actual, not $hash." }
    $file
}

function New-EmptyFolder([string]$Path) {
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force }
    (New-Item -ItemType Directory -Force -Path $Path).FullName
}

function Assert-Signature([string]$Path, [string]$Signer) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    $subject = if ($signature.SignerCertificate) { $signature.SignerCertificate.Subject } else { 'nobody' }
    if ($signature.Status -ne 'Valid' -or $subject -cnotmatch $Signer) { throw "$Path is signed by $subject ($($signature.Status)), expected $Signer." }
    Write-Host "$([IO.Path]::GetFileName($Path)) is signed by $subject"
}

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with $LASTEXITCODE." }
}

function Add-Signature([string]$Path) {
    if (!$SignWith) { return }
    & $SignWith $Path | Out-Host
    $status = (Get-AuthenticodeSignature -LiteralPath $Path).Status
    if ($status -ne 'Valid') { throw "$Path was not signed ($status)." }
}

# ---------------------------------------------------------------- our programs

$build = New-EmptyFolder (Join-Path $Work "build-$Version")
$payload = New-EmptyFolder (Join-Path $build 'payload')
$framework = 'net10.0-windows'
$packages = Join-Path $Work 'packages'

# The newest SDK on a computer can be a later one, with other rules. `dotnet` looks for this file in the folder it is started in.
Set-Content -LiteralPath (Join-Path $build 'global.json') -Value '{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }' -Encoding ascii
Push-Location $build
try {
    Write-Host ".NET SDK $(& dotnet --version)"
    # Not `-r`, which means something else for `restore` than for `publish`.
    $settings = @('-p:RuntimeIdentifier=win-x64', "-p:Version=$Version", "-p:PassTunnelFramework=$framework", "-p:RuntimeFrameworkVersion=$dotnetVersion",
        # Otherwise the runtimes of ASP.NET and Windows Forms are downloaded too, and not used.
        '-p:DisableTransitiveFrameworkReferenceDownloads=true',
        # News about a package must not stop a release. The other builds tell about it, as errors.
        '-p:WarningsNotAsErrors=NU1901%3BNU1902%3BNU1903%3BNU1904', "-p:RestorePackagesPath=$packages", '--artifacts-path', (Join-Path $build 'artifacts'), '--nologo')
    # Always given, also the empty one: otherwise an environment variable with such a name would choose.
    $updateKeyFile = if ($UpdateKey) { $UpdateKey } else { "$root/windows/Shared/update-key.pem" }
    $settings += "-p:PassTunnelUpdateKey=$updateKeyFile", "-p:PassTunnelUpdateServer=$UpdateServer"
    $programs = 'PassTunnel.App', 'PassTunnel.Service', 'PassTunnel.Setup'
    foreach ($program in $programs) {
        $selfContained = @(if ($program -ne 'PassTunnel.Setup') { '-p:SelfContained=true' })
        # Fails if a package is not in the lock file, or has another hash.
        Invoke-Part { Invoke-Dotnet (@('restore', "$root/windows/$program/$program.csproj", '--locked-mode') + $selfContained + $settings) }
    }
    Assert-NoProblem 'The lock files (windows/Directory.Build.props says how to renew them)'
    $locked = @{}
    foreach ($file in Get-ChildItem -Path "$root/windows/*/packages.$framework.win-x64.lock.json") {
        foreach ($group in (Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json -AsHashtable)['dependencies'].Values) {
            foreach ($name in $group.Keys) { if ($group[$name]['contentHash']) { $locked["$name $($group[$name]['resolved'])".ToLowerInvariant()] = $group[$name]['contentHash'] } }
        }
    }
    # Whatever is there and not pinned was not expected.
    foreach ($folder in Get-ChildItem -LiteralPath $packages -Directory | ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory }) {
        Invoke-Part {
            $name = $folder.Parent.Name
            $restored = $folder.Name
            $actual = (Get-Content -Raw -LiteralPath (Join-Path $folder.FullName "$name.$restored.nupkg.sha512")).Trim()
            if ($dotnetPackages.ContainsKey($name)) {
                if ($restored -ne $dotnetVersion) { throw "The build uses $name $restored, not $dotnetVersion." }
                if ($actual -cne $dotnetPackages[$name]) { throw "$name has the SHA-512 $actual." }
            } else {
                if (!$locked.ContainsKey("$name $restored")) { throw "The build uses the package $name $restored, which has no pinned hash. Its SHA-512 is $actual." }
                # Without the signature of nuget.org, as lock files have it.
                $content = (Get-Content -Raw -LiteralPath (Join-Path $folder.FullName '.nupkg.metadata') | ConvertFrom-Json).contentHash
                if ($content -cne $locked["$name $restored"]) { throw "$name $restored has another hash than in the lock file." }
            }
            Write-Host "$name $restored has the pinned hash"
        }
    }
    Invoke-Part { if (!(Test-Path -LiteralPath (Join-Path $packages 'microsoft.netcore.app.runtime.win-x64'))) { throw 'The runtime does not come from its package.' } }
    Assert-NoProblem 'The packages'
    if ($PackagesOnly) { return }
    foreach ($program in $programs) {
        $selfContained = @(if ($program -ne 'PassTunnel.Setup') { '-p:SelfContained=true' })
        Invoke-Part { Invoke-Dotnet (@('publish', "$root/windows/$program/$program.csproj", '-c', 'Release', '--no-restore', '-o', (Join-Path $build $program)) + $selfContained + $settings) }
    }
    Assert-NoProblem 'Our programs'
} finally { Pop-Location }

# App and service share one runtime. What both have must be the same.
foreach ($program in 'PassTunnel.App', 'PassTunnel.Service') {
    $from = Join-Path $build $program
    foreach ($file in Get-ChildItem -LiteralPath $from -File -Recurse | Where-Object Extension -ne '.pdb') {
        $target = Join-Path $payload ([IO.Path]::GetRelativePath($from, $file.FullName))
        if (Test-Path -LiteralPath $target) {
            if ((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { $problems.Add("App and service have different files $($file.Name).") }
            continue
        }
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $target)
        Copy-Item -LiteralPath $file.FullName -Destination $target
    }
}
Copy-Item -LiteralPath (Join-Path $build 'PassTunnel.Setup/PassTunnel.Setup.exe') -Destination $payload
Copy-Item -LiteralPath $ServiceCore -Destination (Join-Path $payload 'PassTunnelServiceCore.dll')
Copy-Item -LiteralPath $AppCore -Destination (Join-Path $payload 'PassTunnelAppCore.dll')

# From here to the installer, one stage does not need the one before. What is missing after all of them is told together.

# ---------------------------------------------------------------- Visual C++

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$studio = & $vswhere -latest -products '*' -property installationPath
if (!$studio) { throw 'There is no Visual Studio.' }
$runtime = Get-ChildItem -LiteralPath (Join-Path $studio 'VC\Redist\MSVC') -Directory | Where-Object Name -match '^\d+\.\d+\.\d+$' |
    Sort-Object { [Version]$_.Name } -Descending | ForEach-Object { Get-ChildItem -Path (Join-Path $_.FullName 'x64\Microsoft.VC14*.CRT') -Directory } | Select-Object -First 1
if (!$runtime) { throw 'Visual Studio has no Visual C++ runtime.' }
foreach ($name in 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll') {
    Invoke-Part {
        $file = Join-Path $runtime.FullName $name
        Assert-Signature $file $microsoftSigner
        Copy-Item -LiteralPath $file -Destination $payload
    }
}
$runtimeVersion = (Get-Item -LiteralPath (Join-Path $payload 'vcruntime140.dll') -ErrorAction Ignore).VersionInfo.ProductVersion

# ---------------------------------------------------------------- OpenVPN

$unpacked = New-EmptyFolder (Join-Path $build 'openvpn')
Invoke-Part {
    $package = Get-Pinned OpenVpn
    Assert-Signature $package $openvpnSigner
    # "Administrative": unpacks the files and installs nothing.
    $process = Start-Process -FilePath msiexec.exe -ArgumentList "/a `"$package`" /qn TARGETDIR=`"$unpacked`"" -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "msiexec failed with $($process.ExitCode)." }
}
$openvpn = (New-Item -ItemType Directory -Path (Join-Path $payload 'openvpn')).FullName
# ssl\modules\legacy.dll stays out: OpenVPN loads it only for the option `providers`, which no profile may have.
foreach ($name in 'openvpn.exe', 'tapctl.exe', 'libcrypto-3-x64.dll', 'libssl-3-x64.dll', 'libpkcs11-helper-1.dll', 'vcruntime140.dll') {
    Invoke-Part {
        $file = Join-Path $unpacked "OpenVPN\bin\$name"
        if (!(Test-Path -LiteralPath $file)) { throw "OpenVPN's package has no $file, but $(@(Get-ChildItem -LiteralPath $unpacked -Filter $name -File -Recurse).FullName -join ', ')." }
        Assert-Signature $file $(if ($name -eq 'vcruntime140.dll') { $microsoftSigner } else { $openvpnSigner })
        Copy-Item -LiteralPath $file -Destination $openvpn
    }
}

# ---------------------------------------------------------------- the program for AnyConnect

# Exactly the files that its build has listed.
$listed = @(Get-Content -LiteralPath (Join-Path $Connect 'SHA256SUMS') | ForEach-Object {
    if ($_ -cnotmatch '^([0-9a-f]{64}) [ *](?:\./)?(?:connect/)?([A-Za-z0-9._+-]+)$') { throw "SHA256SUMS of the program for AnyConnect has the line '$_'." }
    [pscustomobject]@{ Hash = $Matches[1]; Name = $Matches[2] }
})
$there = @(Get-ChildItem -LiteralPath (Join-Path $Connect 'connect') -Recurse -Force)
if (!$listed -or (($there.Name | Sort-Object) -join '|') -cne (($listed.Name | Sort-Object) -join '|')) { throw "The program for AnyConnect has other files than its list: $($there.Name -join ', ')." }
$program = (New-Item -ItemType Directory -Path (Join-Path $payload 'connect')).FullName
foreach ($file in $listed) {
    Invoke-Part {
        $from = Join-Path $Connect "connect/$($file.Name)"
        if ((Get-FileHash -LiteralPath $from -Algorithm SHA256).Hash -ne $file.Hash) { throw "$($file.Name) has another hash than in the list of its build." }
        Copy-Item -LiteralPath $from -Destination $program
    }
}

# ---------------------------------------------------------------- the drivers

# Unpacking leaves the drivers out, because the package offers them only after a look at the Windows it is installed on. So they come from
# their own releases, this one with the variants for both.
$drivers = New-EmptyFolder (Join-Path $build 'ovpn-dco')
Invoke-Part { Expand-Archive -LiteralPath (Get-Pinned Driver) -DestinationPath $drivers }
foreach ($system in 'win10', 'win11') {
    $target = (New-Item -ItemType Directory -Force -Path (Join-Path $payload "driver\$system")).FullName
    foreach ($name in 'ovpn-dco.inf', 'ovpn-dco.cat', 'ovpn-dco.sys') { Invoke-Part { Copy-Item -LiteralPath (Join-Path $drivers "$system\$name") -Destination $target } }
    # The catalog has the hashes of the other two, which Windows checks when the driver is added.
    Invoke-Part { Assert-Signature (Join-Path $target 'ovpn-dco.cat') $driverSigner }
    Invoke-Part {
        if ((Get-Content -Raw -LiteralPath (Join-Path $target 'ovpn-dco.inf')) -notmatch "(?m)^\s*DriverVer\s*=.*,\s*$([regex]::Escape($driverVersion))\b") { throw "The driver for $system is not $driverVersion." }
    }
}

# The one for AnyConnect. OpenVPN's package has the same files inside its installer's code.
$drivers = New-EmptyFolder (Join-Path $build 'tap-windows6')
Invoke-Part { Expand-Archive -LiteralPath (Get-Pinned TapDriver) -DestinationPath $drivers }
$target = (New-Item -ItemType Directory -Force -Path (Join-Path $payload 'driver\tap')).FullName
foreach ($name in 'OemVista.inf', 'tap0901.cat', 'tap0901.sys') { Invoke-Part { Copy-Item -LiteralPath (Join-Path $drivers "dist.win10\amd64\$name") -Destination $target } }
foreach ($name in 'tap0901.cat', 'tap0901.sys') { Invoke-Part { Assert-Signature (Join-Path $target $name) $driverSigner } }
Invoke-Part {
    if ((Get-Content -Raw -LiteralPath (Join-Path $target 'OemVista.inf')) -notmatch "(?m)^\s*DriverVer\s*=.*,\s*$([regex]::Escape($tapVersion))\b") { throw "The driver tap-windows6 is not $tapVersion." }
}

# ---------------------------------------------------------------- licenses

$licenses = (New-Item -ItemType Directory -Path (Join-Path $payload 'licenses')).FullName
Copy-Item -Path "$root/packaging/windows/licenses/*.txt", "$root/packaging/linux/licenses/*.txt" -Destination $licenses
Copy-Item -LiteralPath "$root/LICENSE" -Destination (Join-Path $licenses 'LICENSE.txt')
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $Connect 'licenses') -File) {
    if (Test-Path -LiteralPath (Join-Path $licenses $file.Name)) { $problems.Add("There are two license texts $($file.Name).") }
    Copy-Item -LiteralPath $file.FullName -Destination $licenses
}

function Copy-PackageLicense([string]$Package, [string]$File, [string]$Name) {
    Invoke-Part {
        $versions = @(Get-ChildItem -LiteralPath (Join-Path $packages $Package) -Directory)
        if ($versions.Count -ne 1) { throw "$($versions.Count) versions of $Package were restored." }
        Copy-Item -LiteralPath (Join-Path $versions[0].FullName $File) -Destination (Join-Path $licenses $Name)
    }
}
Copy-PackageLicense 'microsoft.netcore.app.runtime.win-x64' 'LICENSE.TXT' 'dotnet-LICENSE.txt'
Copy-PackageLicense 'microsoft.netcore.app.runtime.win-x64' 'THIRD-PARTY-NOTICES.TXT' 'dotnet-THIRD-PARTY-NOTICES.txt'
Copy-PackageLicense 'avalonia.angle.windows.natives' 'LICENSE' 'ANGLE-LICENSE.txt'
Copy-PackageLicense 'skiasharp.nativeassets.win32' 'LICENSE.txt' 'SkiaSharp-LICENSE.txt'
Copy-PackageLicense 'skiasharp.nativeassets.win32' 'THIRD-PARTY-NOTICES.txt' 'SkiaSharp-THIRD-PARTY-NOTICES.txt'
Copy-PackageLicense 'harfbuzzsharp.nativeassets.win32' 'LICENSE.txt' 'HarfBuzzSharp-LICENSE.txt'
Copy-PackageLicense 'harfbuzzsharp.nativeassets.win32' 'THIRD-PARTY-NOTICES.txt' 'HarfBuzzSharp-THIRD-PARTY-NOTICES.txt'

function Copy-SourceLicense([string]$Archive, [string]$Member, [string]$Name) {
    $folder = New-EmptyFolder (Join-Path $build 'license')
    & $tar -xf $Archive -C $folder $Member
    if ($LASTEXITCODE -ne 0) { throw "tar failed with $LASTEXITCODE for $Member." }
    Copy-Item -LiteralPath (Join-Path $folder $Member) -Destination (Join-Path $licenses $Name)
}
Invoke-Part { Copy-SourceLicense (Get-Pinned OpenVpnSource) 'openvpn-2.7.10/COPYING' 'OpenVPN-COPYING.txt' }
Invoke-Part { Copy-SourceLicense (Get-Pinned OpenVpnSource) 'openvpn-2.7.10/COPYRIGHT.GPL' 'OpenVPN-COPYRIGHT.GPL.txt' }
Invoke-Part { Copy-SourceLicense (Get-Pinned Pkcs11Source) 'pkcs11-helper-1.31.0/COPYING.BSD' 'pkcs11-helper-COPYING.BSD.txt' }
if (!$NoSource) { foreach ($name in 'LzoSource', 'Lz4Source') { Invoke-Part { $null = Get-Pinned $name } } }

$sources = Join-Path $Work 'sources'
$null = New-Item -ItemType Directory -Force -Path $sources
foreach ($name in $repositories.Keys) {
    Invoke-Part {
        $url, $commit, $paths = $repositories[$name]
        $paths = @($paths | Where-Object { $_ })
        $archive = Join-Path $sources "$name-$($commit.Substring(0, 12)).zip"
        if (Test-Path -LiteralPath $archive) { return }
        $clone = New-EmptyFolder (Join-Path $Work "clone-$name")
        & git init --quiet $clone
        & git -C $clone fetch --quiet --depth 1 $url $commit
        if ($LASTEXITCODE -ne 0) { throw "git fetch of $url failed with $LASTEXITCODE." }
        & git -c core.autocrlf=false -C $clone archive --format=zip "--prefix=$name/" -o $archive $commit @paths
        if ($LASTEXITCODE -ne 0) { throw "git archive of $name failed with $LASTEXITCODE." }
    }
}
Invoke-Part {
    $archive = Join-Path $sources "ovpn-dco-win-$($repositories['ovpn-dco-win'][1].Substring(0, 12)).zip"
    Copy-SourceLicense $archive 'ovpn-dco-win/COPYRIGHT.MIT' 'ovpn-dco-win-COPYRIGHT.MIT.txt'
}
Invoke-Part {
    $archive = Join-Path $sources "tap-windows6-$($repositories['tap-windows6'][1].Substring(0, 12)).zip"
    Copy-SourceLicense $archive 'tap-windows6/COPYING' 'tap-windows6-COPYING.txt'
    Copy-SourceLicense $archive 'tap-windows6/COPYRIGHT.GPL' 'tap-windows6-COPYRIGHT.GPL.txt'
}

$nsis = Join-Path $build 'nsis'
$nsisWork = Join-Path $Work 'nsis'
Invoke-Part {
    & "$PSScriptRoot/build-nsis-windows.ps1" -Output $nsis -Work $nsisWork
    Copy-Item -LiteralPath (Join-Path $nsis 'COPYING') -Destination (Join-Path $licenses 'NSIS-COPYING.txt')
}
$nsisVersion = Get-Content -Raw -LiteralPath (Join-Path $nsis 'BUILT-WITH.txt') -ErrorAction Ignore

$notices = [IO.File]::ReadAllText("$root/packaging/windows/THIRD_PARTY_NOTICES.md") + @"

## Versions of this build

| Component | Version |
|---|---|
| PassTunnel | $Version |
| OpenVPN | $openvpnVersion |
| ovpn-dco-win | $driverVersion |
| tap-windows6 | $tapVersion |
| .NET | $dotnetVersion |
| Microsoft Visual C++ runtime | $runtimeVersion |
| NSIS | $nsisVersion |
"@
[IO.File]::WriteAllText((Join-Path $licenses 'THIRD_PARTY_NOTICES.md'), $notices.Replace("`r`n", "`n") + "`n")
foreach ($match in [regex]::Matches($notices, '`([^`\\]+\.txt)`')) {
    if (!(Test-Path -LiteralPath (Join-Path $licenses $match.Groups[1].Value))) { $problems.Add("The license text $($match.Groups[1].Value) is missing.") }
}

# ---------------------------------------------------------------- is anything missing

# This computer has more in System32 than others: a library of Visual C++ or Swift that is not in the folder would not be noticed here.
$dumpbin = Get-ChildItem -Path (Join-Path $studio 'VC\Tools\MSVC\*\bin\Hostx64\x64\dumpbin.exe') | Select-Object -Last 1
if (!$dumpbin) { $problems.Add('Visual Studio has no dumpbin.exe.') } else {
    foreach ($file in Get-ChildItem -LiteralPath $payload -Recurse -File | Where-Object Extension -in '.dll', '.exe') {
        $needed = & $dumpbin.FullName /nologo /dependents $file.FullName | ForEach-Object { if ($_ -match '^\s+(\S+\.dll)\s*$') { $Matches[1] } }
        foreach ($name in $needed | Where-Object { $_ -match '^(lib|vcruntime|msvcp|concrt|vcomp|vccorlib|swift|_?Foundation|BlocksRuntime|dispatch)' }) {
            if (!(Test-Path -LiteralPath (Join-Path $file.DirectoryName $name))) { $problems.Add("$($file.Name) needs $name, which is not beside it.") }
        }
    }
}

# Which updates the finished programs take, whatever the build was told: only those of this key, from GitHub.
$latin = [Text.Encoding]::Latin1
$expected = if (Test-Path -LiteralPath $updateKeyFile) { $latin.GetString([IO.File]::ReadAllBytes($updateKeyFile)).Trim() } else { '' }
foreach ($name in 'PassTunnel.dll', 'PassTunnel.Setup.exe') {
    Invoke-Part {
        $content = $latin.GetString([IO.File]::ReadAllBytes((Join-Path $payload $name)))
        $keys = @([regex]::Matches($content, '-----BEGIN PUBLIC KEY-----[A-Za-z0-9+/=\s]+-----END PUBLIC KEY-----') | ForEach-Object Value)
        if (($keys -join '|') -cne $expected) { throw "$name has $($keys.Count) keys for updates, or another one than $updateKeyFile." }
        # As the attribute has it: the length, the name, the length, the address.
        $servers = @([regex]::Matches($content, "\x0CUpdateServer.(http[!-~]+)") | ForEach-Object { $_.Groups[1].Value })
        if (($servers -join '|') -cne $(if ($name -eq 'PassTunnel.dll') { $UpdateServer } else { '' })) { throw "$name looks for updates at $($servers -join ', ')." }
    }
}
Invoke-Part { & "$PSScriptRoot/assert-windows-x64.ps1" -Path $payload }
Invoke-Part { & "$PSScriptRoot/assert-windows-icon.ps1" -Path (Join-Path $payload 'PassTunnel.exe') }

# ---------------------------------------------------------------- signatures, the list of files, the installer

# Nothing is signed while a problem is known. Without signing the installer is still made, though not published, to hear what NSIS says.
if ($SignWith) { Assert-NoProblem 'The files' }
foreach ($name in 'PassTunnel.exe', 'bin/passtunnel.exe', 'PassTunnel.dll', 'PassTunnel.Service.exe', 'PassTunnel.Service.dll', 'PassTunnel.ServiceClient.dll', 'PassTunnel.Setup.exe',
    'PassTunnelAppCore.dll', 'PassTunnelServiceCore.dll', 'connect/passtunnel-connect.exe') { Invoke-Part { Add-Signature (Join-Path $payload $name) } }
if ($SignWith) { Assert-NoProblem 'The signatures' }

$files = @(Get-ChildItem -LiteralPath $payload -Recurse -File)
$lines = $files | ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $([IO.Path]::GetRelativePath($payload, $_.FullName).Replace('\', '/'))" }
[IO.File]::WriteAllText((Join-Path $payload 'FILES.sha256'), ($lines -join "`n") + "`n")
$size = [int](($files | Measure-Object Length -Sum).Sum / 1024)
Write-Host "$($files.Count) files, $size KiB"

$installer = Join-Path $build "PassTunnel-$Version-Windows-x64.exe"
$options = @('/V2', '/WX', "/DVERSION=$Version", "/DNUMBERS=$($Version.Split('-')[0])", "/DPAYLOAD=$payload", "/DOUTPUT=$installer", "/DICON=$root\windows\PassTunnel.App\Assets\PassTunnel.ico", "/DSIZE=$size")
# NSIS makes the uninstaller itself, and calls this for it.
if ($SignWith) { $options += "/DSIGN=`"$((Get-Process -Id $PID).Path)`" -NoProfile -NonInteractive -File `"$SignWith`"" }
Invoke-Part {
    & (Join-Path $nsis 'makensis.exe') @options "$root\packaging\windows\PassTunnel.nsi" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "makensis failed with $LASTEXITCODE. What it says is above." }
    # The uninstaller has the same start file, and the plug-ins come from the folder for that kind.
    & "$PSScriptRoot/assert-windows-x64.ps1" -Path $installer
}
Assert-NoProblem 'The installer'
Add-Signature $installer
$installer = (Move-Item -LiteralPath $installer -Destination $Output -Force -PassThru).FullName

$published = @($installer)
if (!$NoSource) {
    $bundle = New-EmptyFolder (Join-Path $build 'source')
    foreach ($name in 'OpenVpnSource', 'LzoSource', 'Lz4Source', 'Pkcs11Source') { Copy-Item -LiteralPath (Get-Pinned $name) -Destination $bundle }
    foreach ($name in $repositories.Keys) { Copy-Item -LiteralPath (Join-Path $sources "$name-$($repositories[$name][1].Substring(0, 12)).zip") -Destination $bundle }
    # Only the pinned one: an old work folder has others too. BUILT-WITH.txt begins with its version.
    Copy-Item -LiteralPath (Join-Path $nsisWork "nsis-$($nsisVersion.Split(',')[0])-src.tar.bz2") -Destination $bundle
    Copy-Item -LiteralPath (Join-Path $Connect 'source') -Destination (Join-Path $bundle 'connect') -Recurse
    [IO.File]::WriteAllText((Join-Path $bundle 'README.txt'), @"
Source code of the programs beside PassTunnel $Version for Windows, which it uses unchanged from the official releases:
OpenVPN $openvpnVersion with LZO (GPL-2.0), LZ4 and pkcs11-helper, and the drivers ovpn-dco-win $driverVersion and tap-windows6 $tapVersion (GPL-2.0).
openvpn-build has the scripts OpenVPN's package is built with, and vcpkg the ones for LZO and LZ4.
nsis has the source of the installer's start file and plug-ins, which scripts/build-nsis-windows.ps1 of PassTunnel builds from it.
connect has the source of the libraries of passtunnel-connect.exe, and the script that builds them all from it.
"@)
    $archive = Join-Path $Output "PassTunnel-$Version-Windows-third-party-source.zip"
    Compress-Archive -Path "$bundle\*" -DestinationPath $archive -Force
    $published += $archive
}
$sums = $published | ForEach-Object { "$((Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($_))" }
[IO.File]::WriteAllText((Join-Path $Output "PassTunnel-$Version-Windows-SHA256SUMS.txt"), ($sums -join "`n") + "`n")
$sums | Out-Host
