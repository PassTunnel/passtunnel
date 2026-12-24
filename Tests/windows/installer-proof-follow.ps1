# Runs a part of run-installer-proof.ps1 in the background, and follows it from several steps of a workflow. When a machine is lost, its log is gone with it
# ("A lost runner", docs/WINDOWS_PRIVILEGED_SERVICE.md), but GitHub still knows when the last step that ended did so.
[CmdletBinding()]
param(
    # Begins, with these for run-installer-proof.ps1.
    [hashtable]$Begin,
    # Returns when the proof has printed a line like this. Without it when the proof has ended.
    [string]$Until,
    [int]$Minutes = 60
)
$ErrorActionPreference = 'Stop'
$folder = Join-Path $env:RUNNER_TEMP 'passtunnel-proof-background'
$output, $errors, $ended, $state, $id = 'output.txt', 'errors.txt', 'ended.txt', 'state.json', 'process.txt' | ForEach-Object { Join-Path $folder $_ }

if ($Begin) {
    $null = New-Item -ItemType Directory -Path $folder
    function Get-Quoted([string]$Text) { "'" + $Text.Replace("'", "''") + "'" }
    $words = foreach ($name in $Begin.Keys) { "-$name " + (Get-Quoted $Begin[$name]) }
    $proof, $end = (Get-Quoted (Join-Path $PSScriptRoot 'run-installer-proof.ps1')), (Get-Quoted $ended)
    $run, $start, $shell = (Join-Path $folder 'run.ps1'), (Join-Path $folder 'start.ps1'), (Get-Process -Id $PID).Path
    @(
        "try { & $proof $words; `$end = 'passed' } catch { [string]`$_; `$end = 'failed' }"
        "[IO.File]::WriteAllText($end, `$end)"
    ) | Set-Content -LiteralPath $run
    # Whatever a step starts itself is gone when the step ends. A task is not, but knows nothing of this environment. It is at the same desktop, with the same rights.
    @(
        "`$env:RUNNER_TEMP = $(Get-Quoted $env:RUNNER_TEMP)"
        "`$env:PATH = $(Get-Quoted $env:PATH)"
        "Set-Location -LiteralPath $(Get-Quoted (Get-Location).Path)"
        "`$words = '-NoProfile', '-NonInteractive', '-File', '`"$run`"'"
        "`$process = Start-Process -FilePath $(Get-Quoted $shell) -ArgumentList `$words -PassThru -WindowStyle Hidden -RedirectStandardOutput $(Get-Quoted $output) -RedirectStandardError $(Get-Quoted $errors)"
        "[IO.File]::WriteAllText($(Get-Quoted $id), `$process.Id)"
        '$process.WaitForExit()'
    ) | Set-Content -LiteralPath $start
    $action = New-ScheduledTaskAction -Execute $shell -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -File `"$start`""
    # As urgent as a program that somebody starts: a task is less so.
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Priority 4
    $null = Register-ScheduledTask -TaskName PassTunnelProof -Action $action -Settings $settings -Principal (New-ScheduledTaskPrincipal -UserId "$env:COMPUTERNAME\$env:USERNAME" -LogonType Interactive -RunLevel Highest)
    Start-ScheduledTask -TaskName PassTunnelProof
    for ($i = 0; $i -lt 60 -and !(Test-Path -LiteralPath $id); $i++) { Start-Sleep 1 }
    if (!(Test-Path -LiteralPath $id)) { throw "It did not start: $((Get-ScheduledTaskInfo -TaskName PassTunnelProof).LastTaskResult)" }
    Start-Sleep 1
    $process = [int](Get-Content -LiteralPath $id -Raw)
    ConvertTo-Json @{ Process = $process; Offset = 0 } | Set-Content -LiteralPath $state
    "started as process $process"
    return
}

$known = Get-Content -LiteralPath $state -Raw | ConvertFrom-Json
$clock = [Diagnostics.Stopwatch]::StartNew()
while ($true) {
    # Asked before the output is read, so that nothing is missed at the end.
    $isRunning = [bool](Get-Process -Id $known.Process -ErrorAction SilentlyContinue)
    $isThere = $false
    $file = [IO.File]::Open($output, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        $file.Position = $known.Offset
        $bytes = [byte[]]::new($file.Length - $known.Offset)
        $file.ReadExactly($bytes, 0, $bytes.Length)
    } finally { $file.Dispose() }
    # Whole lines, but for the last one of all. What comes after the line that is waited for is for the next step.
    for ($from = 0; $from -lt $bytes.Length -and !$isThere; $from = $to) {
        $to = [Array]::IndexOf($bytes, [byte]10, $from) + 1
        if (!$to) {
            if ($isRunning) { break }
            $to = $bytes.Length
        }
        $line = [Text.Encoding]::UTF8.GetString($bytes, $from, $to - $from).TrimEnd()
        $line
        $known.Offset += $to - $from
        if ($Until -and $line -match $Until) { $isThere = $true }
    }
    $known | ConvertTo-Json | Set-Content -LiteralPath $state
    if ($isThere) { return }
    if (!$isRunning) {
        Get-Content -LiteralPath $errors
        $end = if (Test-Path -LiteralPath $ended) { Get-Content -LiteralPath $ended -Raw } else { 'gone without a word' }
        if ($end -cne 'passed') { throw "The proof: $end." }
        return
    }
    if ($clock.Elapsed.TotalMinutes -gt $Minutes) {
        Stop-Process -Id $known.Process -Force
        throw "It did not get there in $Minutes minutes. The last line says where it was."
    }
    Start-Sleep 1
}
