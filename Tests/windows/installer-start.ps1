# Starts the finished installer on a Windows 11 that it does not support: ./installer-start.ps1 -Installer FILE
#
# GitHub has Windows 11, the client, only for ARM64. There Windows translates the installer, and the installer stops at the end, because PassTunnel's
# driver is for x64. So this shows that the program starts, calls its plug-ins, opens its first page and runs its helper on a Windows client. It does
# not show an installation, and nothing about a PC with other security settings or software.
param([Parameter(Mandatory)] [string]$Installer)
$ErrorActionPreference = 'Stop'
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'Arm64') { throw 'This would install it.' }
Write-Host "$((Get-CimInstance Win32_OperatingSystem).Caption) $([Environment]::OSVersion.Version)"
$trace = Join-Path $env:SystemRoot 'Logs\PassTunnel\installer.log'
function Get-Last { if (Test-Path -LiteralPath $trace) { @(Get-Content -LiteralPath $trace)[-1] } else { 'nothing' } }

$process = Start-Process -FilePath $Installer -PassThru
$null = $process.Handle
try {
    for ($i = 0; $i -lt 240 -and !$process.HasExited -and $process.MainWindowTitle -notlike 'PassTunnel*'; $i++) { Start-Sleep -Milliseconds 500; $process.Refresh() }
    if ($process.HasExited) { throw "It ended with 0x$($process.ExitCode.ToString('x')) before its window came. The trace ends with: $(Get-Last)" }
    if ($process.MainWindowTitle -notlike 'PassTunnel*') { throw "No window came. The trace ends with: $(Get-Last)" }
    if ((Get-Last) -notlike 'going to the first page*') { throw "The trace ends with: $(Get-Last)" }
    Write-Host "The window `"$($process.MainWindowTitle)`" is open"
} finally { if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() } }

$process = Start-Process -FilePath $Installer -ArgumentList '/S' -PassThru
$null = $process.Handle
if (!$process.WaitForExit(300000)) { $process.Kill($true); throw 'It did not end.' }
Get-Content -LiteralPath $trace | Out-Host
if ($process.ExitCode -ne 24 -or (Get-Last) -ne 'the helper ended with 24') { throw "Without windows it ended with $($process.ExitCode), not 24." }
foreach ($left in 'PassTunnel', 'PassTunnel.new', 'PassTunnel.old', 'PassTunnel.undone', 'PassTunnel.setup') { if (Test-Path -LiteralPath (Join-Path $env:ProgramFiles $left)) { throw "$left is left." } }
Write-Host 'Without windows it says that this processor is not supported, and leaves nothing'
