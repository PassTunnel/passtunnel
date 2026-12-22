# Runs the start probe on a computer where everything works, and checks that it would tell what does not: ./check.ps1 -Probe FOLDER
# Only for a runner that is thrown away: it makes a user who is an administrator, and removes it.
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

# As a person starts it: an administrator whose programs do not have the rights until Windows has asked. This runner says yes by itself
# (ConsentPromptBehaviorAdmin 0). `runas /trustlevel` would not do: Windows cannot give such a program the rights.
$policy = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
if ($policy.EnableLUA -ne 1 -or $policy.ConsentPromptBehaviorAdmin -ne 0) { throw 'This computer would ask, or never asks.' }
$user = 'alice'
$password = ConvertTo-SecureString "Aa1!$([guid]::NewGuid())" -AsPlainText -Force
$null = New-LocalUser -Name $user -Password $password
Add-LocalGroupMember -SID 'S-1-5-32-544' -Member $user
$folder = Join-Path $env:PUBLIC "start-probe-$PID"
$null = New-Item -ItemType Directory -Path $folder
& icacls.exe $folder /grant "${user}:(OI)(CI)M" | Out-Null
Copy-Item -LiteralPath (Join-Path $Probe 'Start-probe.exe') -Destination $folder
$log = Join-Path $folder 'Start-probe-log.txt'
try {
    # Not with the environment of the runner, which names the temporary folder of somebody else.
    $process = Start-Process -FilePath "$folder\Start-probe.exe" -WorkingDirectory $folder -Credential ([pscredential]::new($user, $password)) -UseNewEnvironment -PassThru
    $text = ''
    for ($i = 0; $i -lt 300 -and $text -notmatch 'NOT DONE|The part with administrator rights ended'; $i++) {
        Start-Sleep -Seconds 1
        if (Test-Path -LiteralPath $log) {
            $reader = [IO.StreamReader]::new([IO.FileStream]::new($log, 'Open', 'Read', 'ReadWrite'))
            $text = $reader.ReadToEnd()
            $reader.Dispose()
        }
    }
    $text -split "`r?`n" | Where-Object { $_ -match '^[^ ]' } | Out-Host
    # It waits for the Enter key.
    Stop-Process -Id $process.Id -ErrorAction Ignore
    if ($text -match 'NOT DONE|PROBLEM' -or !$text.Contains('The part with administrator rights ended with 0.')) { throw 'The second part did not run as administrator.' }
    if ($text.Contains($user, 'OrdinalIgnoreCase') -or $text.Contains('C:\')) { throw 'The log has a private word.' }
    $parts = $text -split '======== Second part, as administrator'
    foreach ($part in @{ Text = $parts[0]; Rights = 'no administrator' }, @{ Text = $parts[1]; Rights = 'administrator' }) {
        $summary = $part.Text.Substring($part.Text.LastIndexOf('Summary'))
        $good = [regex]::Matches($summary, "(?m)^\S+( with a debugger)?: window shown.*\[$($part.Rights)\]").Count
        if ($good -ne 12) { throw "$good of 12 starts showed a window with the rights `"$($part.Rights)`"." }
        if (!$summary.Contains('The folder for the programs is deleted.')) { throw 'A folder stays behind.' }
    }
    if (Get-ChildItem -Path "$env:ProgramFiles\PassTunnel.probe-*") { throw 'A folder stays behind.' }
} finally {
    Remove-LocalUser -Name $user
}
Write-Host 'With the question: 12 of 12 starts without administrator rights, and 12 of 12 with them.'
