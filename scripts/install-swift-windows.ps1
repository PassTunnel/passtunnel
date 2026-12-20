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
$process = Start-Process -FilePath $installer -ArgumentList '/quiet', '/norestart' -Wait -PassThru
if ($process.ExitCode -ne 0) { throw "Swift installer failed with exit code $($process.ExitCode)" }
$swift = Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA 'Programs\Swift') -Filter swift.exe -Recurse |
  Where-Object FullName -Match '6\.4\.1-RELEASE' | Select-Object -First 1
if ($null -eq $swift) { throw 'swift.exe was not found after installation' }
$swift.Directory.FullName | Out-File -FilePath $env:GITHUB_PATH -Encoding utf8 -Append
& $swift.FullName --version
