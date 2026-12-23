$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$url = 'https://download.swift.org/swift-6.4.1-release/windows10/swift-6.4.1-RELEASE/swift-6.4.1-RELEASE-windows10.exe'
# Swift.Toolchain 6.4.1 x64 SHA-256, WinGet listing: https://pkgs.win/packages/s/SwiftToolchain/
$expected = '9382E14919EEAE5E7B5DBFE0575452FE2154178E089A595C8B44D03960D91D59'
$installer = Join-Path $env:RUNNER_TEMP 'swift-6.4.1-windows.exe'
Invoke-WebRequest -Uri $url -OutFile $installer
$actual = (Get-FileHash -Path $installer -Algorithm SHA256).Hash
if ($actual -ne $expected) {
  throw "Swift installer SHA-256 mismatch. Expected $expected, got $actual"
}
$swiftRoot = Join-Path $env:LOCALAPPDATA 'Programs\Swift'
$log = Join-Path $env:RUNNER_TEMP 'swift-install.log'
# Now and then it ends with 0 and has left out the toolchain. Then it is taken away and installed once more.
foreach ($try in 1, 2) {
  $process = Start-Process -FilePath $installer -ArgumentList '/quiet', '/norestart', '/log', $log -Wait -PassThru
  if ($process.ExitCode -ne 0) { throw "Swift installer failed with exit code $($process.ExitCode)" }
  $swift = Get-ChildItem -Path $swiftRoot -Filter swift.exe -File -Recurse -ErrorAction SilentlyContinue |
    Where-Object FullName -Match '\\Toolchains\\6\.4\.1\+[^\\]+\\usr\\bin\\swift\.exe$' |
    Select-Object -First 1
  if ($swift) { break }
  Write-Output "::warning::Try $try to install Swift left out the toolchain."
  Get-Content -Path $log -ErrorAction SilentlyContinue | Select-String -Pattern 'error|toolchain|bld\.' | Select-Object -Last 40 | Out-Host
  if ($try -eq 1) { Start-Process -FilePath $installer -ArgumentList '/uninstall', '/quiet', '/norestart' -Wait }
}
if ($null -eq $swift) {
  $folders = Get-ChildItem -Path $swiftRoot -Directory -Recurse -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName
  if ($null -eq $folders) { $folders = '(none)' }
  throw "swift.exe was not found after installation under $swiftRoot. Folders found:`n$($folders -join [Environment]::NewLine)"
}

$toolchainBin = $swift.Directory.FullName
$runtimeBin = Get-ChildItem -Path (Join-Path $swiftRoot 'Runtimes') -Directory -ErrorAction SilentlyContinue |
  ForEach-Object { Join-Path $_.FullName 'usr\bin' } |
  Where-Object { Test-Path -Path (Join-Path $_ 'swiftCore.dll') } |
  Select-Object -First 1
$sdkRoot = [Environment]::GetEnvironmentVariable('SDKROOT', 'User')
if ([string]::IsNullOrWhiteSpace($sdkRoot)) {
  $sdkRoot = if ($runtimeBin) { Split-Path (Split-Path $runtimeBin -Parent) -Parent } else { $null }
}

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
$pathEntries = @($toolchainBin, $runtimeBin, ($userPath -split ';')) |
  Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
  Select-Object -Unique
$swiftPathEntries = @($toolchainBin, $runtimeBin, ($userPath -split ';' |
    Where-Object { $_ -like "$swiftRoot*" })) |
  Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
  Select-Object -Unique
$env:PATH = (($pathEntries + ($env:PATH -split ';')) | Select-Object -Unique) -join ';'
if ($sdkRoot) { $env:SDKROOT = $sdkRoot }

if ($env:GITHUB_PATH) {
  $swiftPathEntries | Out-File -FilePath $env:GITHUB_PATH -Encoding utf8 -Append
}
if ($env:GITHUB_ENV -and $sdkRoot) {
  "SDKROOT=$sdkRoot" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
}
& $swift.FullName --version
