# The part "silent-obstacles" (installer-proof-silent.ps1): the user turns it off while the service has the installer already, a file stays open for good, and
# somebody is connected when the setup wants to go back.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Publish-Update $NewVersion
$seat = Open-Seat $alice 'alice'
$attempts = Join-Path $mine 'attempts.json'

# What the app has written down about the one that has ended.
function Get-Attempts {
    for ($i = 0; $i -lt 30; $i++) {
        $found = Get-Content -LiteralPath $attempts -Raw -ErrorAction SilentlyContinue
        if ($found -and !($found | ConvertFrom-Json).IsRunning) { return $found | ConvertFrom-Json }
        Start-Sleep 1
    }
    throw "The app has not written down how it ended: $found"
}
# As if the pause were over. The app reads it at its start only, so it must not run.
function Set-PauseOver {
    $text = [IO.File]::ReadAllText($attempts)
    $new = $text -replace '"NotBefore":"[^"]*"', "`"NotBefore`":`"$([DateTime]::UtcNow.AddMinutes(-1).ToString('yyyy-MM-ddTHH:mm:ss'))+00:00`""
    if ($new -ceq $text) { throw "There is no pause in it: $text" }
    [IO.File]::WriteAllText($attempts, $new)
}
# The next one that begins, also when the last one was to the same version.
function Wait-Next([string]$Version, [int]$Expected, [int]$Seconds = 420) {
    $last = Get-LastUpdate
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ((Get-LastUpdate) -ceq $last) {
        if ($clock.Elapsed.TotalSeconds -gt $Seconds) { throw "No update to $Version began in $Seconds s." }
        Start-Sleep -Milliseconds 500
    }
    Wait-Update $Version $Expected
}

Step 'the user turns it off while the service has the installer already: the app stays, and nothing is installed' {
    Initialize-App $seat
    Set-Releases (New-Release $BetaVersion)
    Start-App $seat '--background'
    $id, $service = (Get-App $seat)[0].ProcessId, (Get-ServiceId)
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); !(Test-Path -LiteralPath $staged); Start-Sleep -Milliseconds 20) {
        if ($clock.Elapsed.TotalSeconds -gt 420) { throw 'The app gave the service nothing in 420 s.' }
    }
    # The open window keeps the app here until the setting is off.
    $null = Invoke-Seat $seat 'start' $app
    Invoke-Window $seat 'wait'
    Invoke-Window $seat 'switch', 'Install updates automatically', 'off'
    Invoke-Window $seat 'close'
    if ("$((Get-App $seat).ProcessId)" -ne "$id") { throw 'The app had left before the window was there, so this shows nothing.' }
    # The setup waits for a minute.
    if ((Get-LastUpdate) -notlike "$BetaVersion - *") { throw "It was too late to show anything: $(Get-LastUpdate)" }
    Wait-Update $BetaVersion 28
    if ("$((Get-App $seat).ProcessId)" -ne "$id") { throw 'The app has left all the same.' }
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
    Assert-Installed $OldVersion
    Assert-Waits '"Install updates automatically" is off'
    if (Test-Path -LiteralPath (Join-Path $download 'installer.exe')) { throw 'The download is still there.' }
    Stop-AppOf $seat
}
Step 'a program keeps a file open for good: the app closes for it seldom, and more and more so' {
    Start-App $seat
    Invoke-Window $seat 'switch', 'Install updates automatically', 'on'
    Invoke-Window $seat 'close'
    Stop-AppOf $seat
    Remove-Item -LiteralPath $attempts -ErrorAction SilentlyContinue
    Set-Releases (New-Release $BetaVersion)
    # Its count of installers in an hour begins anew.
    Stop-ServiceAndWait PassTunnel
    Start-Service PassTunnel
    $holder = Start-Script $bob 'hold.ps1' @((Join-Path $installDir 'licenses\LICENSE.txt'))
    if ($holder.StandardOutput.ReadLine() -ne 'open') { throw 'He could not open the file.' }
    try {
        Start-Watch $seat
        $leaves = 0
        foreach ($minutes in 10, 60, 360) {
            Start-App $seat '--background'
            $id, $service = (Get-App $seat)[0].ProcessId, (Get-ServiceId)
            Wait-Next $BetaVersion 25
            Assert-InTray $seat
            if ((Get-App $seat)[0].ProcessId -eq $id) { throw 'The app had not left, so this does not show the pauses after that.' }
            if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
            $tries = Get-Attempts
            $pause = ([DateTimeOffset]$tries.NotBefore - [DateTimeOffset]::UtcNow).TotalMinutes
            if ($tries.Leaves -ne ++$leaves -or $pause -gt $minutes -or $pause -lt $minutes - 3) { throw "After $leaves times: $($tries.Leaves), and a pause of $($pause.ToString('0')) minutes, not $minutes." }
            "after $leaves times it waits for $($pause.ToString('0')) minutes"
            # That it holds.
            if ($leaves -eq 1) { Assert-Waits 'the pause' 240 }
            Stop-AppOf $seat
            Set-PauseOver
        }
        if ($holder.HasExited) { throw 'The program was ended.' }
    } finally {
        $null = New-Item -ItemType File -Force -Path $stop
        $null = Wait-Output $holder
    }
    Start-App $seat '--background'
    Wait-Next $BetaVersion 0
    Assert-InTray $seat
    Assert-NothingSeen $seat 'a file that was open, and then the update'
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
    if (Test-Path -LiteralPath $attempts) { throw 'The app still counts.' }
    Stop-AppOf $seat
}

Add-Type -Namespace PassTunnelProof -Name Pause -MemberDefinition @'
[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(System.IntPtr process);
[DllImport("ntdll.dll")] public static extern int NtResumeProcess(System.IntPtr process);
'@

# The setup hangs after it has started the new service, for longer than that waits. Then it cannot write down that it is done, and wants to go back.
Step 'somebody is connected with the new version when the setup fails: that connection stays, and the next installer finishes' {
    $record = 'HKLM:\SOFTWARE\PassTunnel'
    $denied = [Security.AccessControl.RegistryAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-5-18'), 'SetValue, CreateSubKey', 'Deny')
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    $old = Get-ServiceId
    $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $NewVersion) + '--background') 300
    $setup, $isDenied = $null, $false
    try {
        # It looks at the new service for two seconds before it goes on.
        for ($clock = [Diagnostics.Stopwatch]::StartNew(); !$setup; Start-Sleep -Milliseconds 20) {
            if ($clock.Elapsed.TotalSeconds -gt 240) { throw "The setup did not start the service. $(Get-SetupLogEnd)" }
            if (!(@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $skip) -like '*Starting the service*')) { continue }
            $service = Get-Service PassTunnel
            if ($service.Status -ne 'Running') { continue }
            $setup = Get-Process -Name PassTunnel.Setup | Where-Object Path -eq "$setupDir\PassTunnel.Setup.exe"
        }
        if (@($setup).Count -ne 1) { throw "There are $(@($setup).Count) setups." }
        if ([PassTunnelProof.Pause]::NtSuspendProcess($setup.Handle)) { throw 'The setup could not be held.' }
        if ($null -eq (Get-ItemProperty $record).Unfinished) { throw 'It was done already, so this shows nothing.' }
        $new, $refused = (Get-ServiceId), 0
        if ($new -eq $old) { throw 'It is still the old service.' }
        for ($clock.Restart(); ; Start-Sleep 5) {
            $reply = Invoke-SeatClient $seat @('connect', $profilePath)
            if ($reply.code -cne 'updating') { break }
            $refused++
            if ($clock.Elapsed.TotalSeconds -gt 180) { throw 'The service still connects nobody after 3 minutes.' }
        }
        $null = Assert-Reply $reply 'connected' '10.77.0.2/24, *'
        if ($refused -lt 10) { throw "Only $refused refusals: the new service did not wait for the setup." }
        "connected after $refused refusals, $($clock.Elapsed.TotalSeconds.ToString('0')) s"
        $tunnel = Get-Tunnel
        $list = Get-Acl -LiteralPath $record
        $list.AddAccessRule($denied)
        Set-Acl -LiteralPath $record -AclObject $list
        $isDenied = $true
        $null = [PassTunnelProof.Pause]::NtResumeProcess($setup.Handle)
        # Only for this one step: the program that waits for it is to write down how it ended.
        for ($clock.Restart(); !(@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $skip) -like '*Failed: *'); Start-Sleep -Milliseconds 5) {
            if ($clock.Elapsed.TotalSeconds -gt 60) { throw "The setup did not fail. $(Get-SetupLogEnd)" }
        }
    } finally {
        if ($isDenied) {
            $list = Get-Acl -LiteralPath $record
            $null = $list.RemoveAccessRule($denied)
            Set-Acl -LiteralPath $record -AclObject $list
        }
        if ($setup -and !$setup.HasExited) { $null = [PassTunnelProof.Pause]::NtResumeProcess($setup.Handle) }
    }
    Assert-Said (Get-Said $sent).said 'send_installer, update_started'
    Wait-Update $NewVersion 31
    $null = Wait-Logged $skip 'somebody is connected with it, so the new version stays for now' 5
    Assert-Tunnel $seat $tunnel
    if ((Get-ServiceId) -ne $new) { throw 'The service was stopped.' }
    if ((Get-ItemProperty $record).Unfinished -ne $BetaVersion) { throw "The record says: $((Get-ItemProperty $record).Unfinished)" }
    Disconnect-Seat $seat
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    if ($null -ne (Get-ItemProperty $record).Unfinished) { throw 'The record still says "unfinished".' }
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
}
