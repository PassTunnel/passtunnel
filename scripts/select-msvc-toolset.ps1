$ErrorActionPreference = 'Stop'

# Swift 6.4.1 ships a clang-cl older than the VS 18 STL. VS 18's yvals_core.h
# deliberately rejects that combination. Use the installed VS 2022-compatible
# toolset when the runner image provides it, and export the vcvars environment to
# subsequent GitHub Actions steps.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) { throw "vswhere.exe was not found at $vswhere" }
$installations = @(& $vswhere -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
$choice = foreach ($candidate in $installations) {
  $toolsets = Get-ChildItem (Join-Path $candidate 'VC\Tools\MSVC') -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^14\.4[0-9]+$' } |
    Sort-Object Name -Descending
  if ($toolsets) { [PSCustomObject]@{ Installation = $candidate; Version = $toolsets[0].Name } }
}
if (-not $choice) {
  # windows-2025 currently ships only VS 18 / MSVC 14.52. Swift 6.4.1's
  # clang-cl is ABI-compatible with this STL, but its advertised clang version
  # predates the STL guard. This switch disables only that diagnostic. It does
  # not alter code generation or ABI and is the documented MSVC escape hatch.
  '_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH=1' | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
  'CXXFLAGS=-D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH' | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
  'No older MSVC toolset found. Allowing the known clang-cl/MSVC STL version guard.'
  exit 0
}
$installation = $choice[0].Installation
$version = $choice[0].Version
$vsdevcmd = Join-Path $installation 'Common7\Tools\VsDevCmd.bat'
$dump = cmd /c "`"$vsdevcmd`" -arch=x64 -host_arch=x64 -vcvars_ver=$version && set"
foreach ($line in $dump) {
  if ($line -match '^([A-Za-z_][A-Za-z0-9_]*)=(.*)$') {
    "$($matches[1])=$($matches[2])" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
  }
}
"Using MSVC toolset $version from $installation"
