# Checks what the app does behind its views, and its calls to Windows, on a Windows runner (Tests/windows/app). They use the clipboard and
# the notification area of the machine. -Core is PassTunnelAppCore.dll with the Swift runtime linked in, as
# run-core-interface-proof.ps1 leaves it in static/PassTunnelAppCore.
[CmdletBinding()]
param([Parameter(Mandatory)] [string]$Core)
$ErrorActionPreference = 'Stop'

$library = (Resolve-Path -LiteralPath $Core).Path
$artifacts = Join-Path $env:RUNNER_TEMP 'passtunnel-app-checks'
& dotnet build "$PSScriptRoot/app" --configuration Release --artifacts-path $artifacts
if ($LASTEXITCODE -ne 0) { throw 'the checks do not build' }
$checks = (Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin') -Filter 'PassTunnel.App.Checks.exe' -Recurse | Select-Object -First 1).FullName

$failed = @(foreach ($what in $library, 'windows') {
    & $checks $what | Out-Host
    if ($LASTEXITCODE -ne 0) { $what }
})
if ($failed) { throw "failed: $($failed -join ', ')" }
