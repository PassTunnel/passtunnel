# Runs the start probe on a computer where everything works, and checks that it would tell what does not: ./check.ps1 -Probe FOLDER
# Needs an administrator. The question for administrator rights itself cannot be answered here.
param([Parameter(Mandatory)] [string]$Probe)
$ErrorActionPreference = 'Stop'
$log = Join-Path $Probe 'Start-probe-log.txt'
function Get-Left { @(Get-ChildItem -Path "$([IO.Path]::GetTempPath())passtunnel-probe-*", "$env:ProgramFiles\PassTunnel.probe-*").Count }
function Invoke-Probe([string[]]$Words) {
    # Nothing to read, so it cannot wait for somebody.
    $null | & (Join-Path $Probe 'Start-probe.exe') @Words | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The probe ended with $LASTEXITCODE." }
    $text = Get-Content -Raw -LiteralPath $log
    Remove-Item -LiteralPath $log
    $text | Out-Host
    foreach ($private in $env:USERNAME, $env:COMPUTERNAME, 'Users\', 'C:\') { if ($private -and $text.Contains($private, 'OrdinalIgnoreCase')) { throw 'The log has a private word.' } }
    if ($text.Contains('PROBLEM')) { throw 'The probe has a problem.' }
    if (Get-Left) { throw 'A folder stays behind.' }
    $text
}
if (Get-Left) { throw 'There is a folder of a probe already.' }

$null | & (Join-Path $Probe 'Start-probe.exe') | Out-Host
if ($LASTEXITCODE -ne 1 -or (Test-Path -LiteralPath $log)) { throw 'Started as administrator, the probe writes a log where others can change it.' }

foreach ($name in 'control-32.exe', 'control-64.exe') {
    foreach ($test in @{ Word = 'nx'; Place = 'private memory of no known module, allocation 0x[0-9a-f]+\+0xf80, protection 0x4 ' }, @{ Word = 'unloaded'; Place = '.*UNLOADED cabinet\.dll\+0x' }) {
        $text = Invoke-Probe '--one', $name, $test.Word
        foreach ($pattern in 'EXCEPTION 0xc0000005', 'ran memory that must not run', "that is $($test.Place)", "stack +0: 0x[0-9a-f]+, $([regex]::Escape($name))\+0x[0-9a-f]+, called") {
            if ($text -notmatch $pattern) { throw "$name $($test.Word): the log does not have `"$pattern`"." }
        }
        if ([regex]::Matches($text.Substring($text.LastIndexOf('Summary')), '(?m)^control-\S+( with a debugger)?: CRASHED 0xc0000005 before its window').Count -ne 2) { throw "$name $($test.Word): not both starts crashed." }
    }
}

$text = Invoke-Probe '--as-is'
$parts = $text -split '======== Second part, as administrator'
if ($parts.Count -ne 2) { throw 'There is no second part.' }
foreach ($part in $parts) {
    $summary = $part.Substring($part.LastIndexOf('Summary'))
    if ([regex]::Matches($summary, '(?m)^(control|shell|bare)-\S+( with a debugger)?: window shown.*\[administrator\]').Count -ne 12) { throw 'Not all 12 starts showed a window as administrator.' }
    if ([regex]::Matches($summary, '(?m)^shell-.*last step: page').Count -ne 6) { throw 'A shell did not reach its first page.' }
    if (!$summary.Contains('RESULT: both windows open as administrator')) { throw 'The result is wrong.' }
}
if (!$text.Contains('The part with administrator rights ended with 0.')) { throw 'The second part did not end well.' }

# As a person starts it: without administrator rights, and it asks Windows for them. A runner can be set up so that nobody is asked.
$policy = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
Write-Host "EnableLUA $($policy.EnableLUA), ConsentPromptBehaviorAdmin $($policy.ConsentPromptBehaviorAdmin)"
& runas.exe /trustlevel:0x20000 "`"$((Resolve-Path (Join-Path $Probe 'Start-probe.exe')).Path)`"" | Out-Host
$text = ''
for ($i = 0; $i -lt 300 -and $text -notmatch 'NOT DONE|PROBLEM|The part with administrator rights ended'; $i++) {
    Start-Sleep -Seconds 1
    if (Test-Path -LiteralPath $log) {
        $reader = [IO.StreamReader]::new([IO.FileStream]::new($log, 'Open', 'Read', 'ReadWrite'))
        $text = $reader.ReadToEnd()
        $reader.Dispose()
    }
}
# It waits for the Enter key.
Get-Process -Name 'Start-probe' -ErrorAction Ignore | Stop-Process
$text -split "`n" | Where-Object { $_ -notmatch '^    ' } | Out-Host
$first, $second = $text -split '======== Second part, as administrator'
if ([regex]::Matches($first.Substring($first.LastIndexOf('Summary')), '(?m)^\S+( with a debugger)?: window shown.*\[no administrator\]').Count -ne 12) { throw 'Not all 12 starts showed a window without administrator rights.' }
if (!$first.Contains('The folder for the programs is deleted.')) { throw 'A folder stays behind.' }
Write-Host "Starts as administrator after the question: $([regex]::Matches($second, '(?m)^\S+( with a debugger)?: window shown.*\[administrator\]').Count / 2) of 12"
