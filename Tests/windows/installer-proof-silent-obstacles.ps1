# The part "silent-obstacles" (installer-proof-silent.ps1): the user turns it off while the service has the installer already, a file stays open for good, and
# the new service ends or the setup hangs before the setup is done.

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
Step 'a program keeps a file open for good: the app stays, tries it four times, each after a longer pause, and then no more' {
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
        $count = 0
        # After the last one it gives up, and the pause counts for nothing.
        foreach ($minutes in 10, 60, 360, 0) {
            Start-App $seat '--background'
            $id, $service = (Get-App $seat)[0].ProcessId, (Get-ServiceId)
            Wait-Next $BetaVersion 25
            Assert-InTray $seat
            if ((Get-App $seat)[0].ProcessId -ne $id) { throw 'The app has left, and the setup had found the file open before it needed that.' }
            if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
            $tries = Get-Attempts
            $pause = ([DateTimeOffset]$tries.NotBefore - [DateTimeOffset]::UtcNow).TotalMinutes
            if ($tries.Leaves -ne ++$count -or ($minutes -and ($pause -gt $minutes -or $pause -lt $minutes - 3))) { throw "After $count times: $($tries.Leaves), and a pause of $($pause.ToString('0')) minutes, not $minutes." }
            "after $count times it waits for $($pause.ToString('0')) minutes"
            # That it holds.
            if ($count -eq 1) { Assert-Waits 'the pause' 240 }
            Stop-AppOf $seat
            Set-PauseOver
        }
        Start-App $seat '--background'
        Assert-Waits 'after the fourth time' 240
        Stop-AppOf $seat
        if ($holder.HasExited) { throw 'The program was ended.' }
    } finally {
        $null = New-Item -ItemType File -Force -Path $stop
        $null = Wait-Output $holder
    }
    # As after a click, or with a newer version.
    Remove-Item -LiteralPath $attempts
    Start-App $seat '--background'
    Wait-Next $BetaVersion 0
    Assert-InTray $seat
    Assert-NothingSeen $seat 'a file that was open, and then the update'
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
    if (Test-Path -LiteralPath $attempts) { throw 'The app still counts.' }
    Stop-AppOf $seat
}

Step 'the setup of another installer goes on when that one is ended: the update leaves everything to it' {
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    $other, $setup = (Start-Process -FilePath (Get-Installer $BetaVersion) -ArgumentList '/S' -PassThru), $null
    $null = $other.Handle
    try {
        for ($clock = [Diagnostics.Stopwatch]::StartNew(); !$setup; Start-Sleep -Milliseconds 5) {
            if ($clock.Elapsed.TotalSeconds -gt 240) { throw "The setup did not begin. $(Get-SetupLogEnd)" }
            if (!(@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $skip) -like "*Installing PassTunnel $BetaVersion*")) { continue }
            $setup = Get-Process -Name PassTunnel.Setup -ErrorAction SilentlyContinue | Where-Object Path -eq "$setupDir\PassTunnel.Setup.exe"
        }
        Suspend-Program $setup
        $other.Kill()
        if (!$other.WaitForExit(10000)) { throw 'The other installer did not end.' }
        if ($setup.HasExited) { throw 'The setup ended with its installer, so this shows nothing.' }
        $files, $service = (Get-Item -LiteralPath $app).VersionInfo.FileVersion, (Get-Service PassTunnel).Status
        $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $NewVersion) + '--background') 300
        $null = Wait-Logged $skip 'The installer has started' 240
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep 1
            if ($setup.HasExited) { throw 'The setup of the other installer was ended.' }
            if ((Get-LastUpdate) -notlike "$NewVersion - *") { throw "It did not wait: $(Get-LastUpdate). $(Get-SetupLogEnd)" }
            if ((Get-Item -LiteralPath $app).VersionInfo.FileVersion -ne $files -or (Get-Service PassTunnel).Status -ne $service) { throw 'The files or the service have changed.' }
        }
    } finally { Resume-Program $setup }
    if (!$setup.WaitForExit(120000)) { throw 'The setup of the other installer does not end.' }
    Assert-Said (Get-Said $sent).said 'send_installer, update_started'
    # What it has installed stays, and this one was not installed.
    Wait-Update $NewVersion 1
    Assert-Installed $BetaVersion
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
}

# Holds the setup after it has started the new service, and before it writes down that it is done. Until then it may have to go back.
function Invoke-Held([scriptblock]$Body) {
    $skip, $old, $setup = @(Get-Content -LiteralPath $setupLog).Count, (Get-ServiceId), $null
    $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $NewVersion) + '--background') 300
    try {
        # It looks at the new service for two seconds before it goes on.
        for ($clock = [Diagnostics.Stopwatch]::StartNew(); !$setup; Start-Sleep -Milliseconds 20) {
            if ($clock.Elapsed.TotalSeconds -gt 240) { throw "The setup did not start the service. $(Get-SetupLogEnd)" }
            if (!(@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $skip) -like '*Starting the service*') -or (Get-Service PassTunnel).Status -ne 'Running') { continue }
            $setup = Get-Process -Name PassTunnel.Setup | Where-Object Path -eq "$setupDir\PassTunnel.Setup.exe"
        }
        if (@($setup).Count -ne 1) { throw "There are $(@($setup).Count) setups." }
        # It looks every 200 ms whether the service runs, and notes its process then. That has to be over.
        Start-Sleep -Milliseconds 800
        Suspend-Program $setup
        if ($null -eq (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'It was done already, so this shows nothing.' }
        if ((Get-ServiceId) -eq $old) { throw 'It is still the old service.' }
        & $Body
    } finally { Resume-Program $setup }
    Assert-Said (Get-Said $sent).said 'send_installer, update_started'
}
function Assert-Refuses([int]$Seconds) {
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt $Seconds; Start-Sleep 5) { $null = Assert-Reply (Invoke-SeatClient $seat @('connect', $profilePath)) 'updating' }
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN runs.' }
    "nobody can connect for $Seconds s"
}
function Assert-ConnectsAgain {
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
}

Step 'the new service ends before the setup is done, and Windows starts it again: it still connects nobody, and the setup goes back' {
    Set-LastUpdateBack
    Invoke-Held {
        Assert-Refuses 10
        $id = Get-ServiceId
        Stop-Process -Id $id -Force
        for ($i = 0; $i -lt 60 -and ((Get-ServiceId) -in 0, $id -or (Get-Service PassTunnel).Status -ne 'Running'); $i++) { Start-Sleep 1 }
        if ((Get-ServiceId) -in 0, $id) { throw 'Windows does not start it again.' }
        Start-Sleep 2
        Assert-Refuses 10
        if (@(@(Get-Content -LiteralPath (Join-Path $installDir 'state\service.log')) -like '*an installer is at work, so nobody connects until it is done*').Count -lt 2) { throw 'The service does not say twice at its start that an installer is at work.' }
    }
    # The setup sees that it is not the one it has started.
    Wait-Update $NewVersion 30
    Assert-Installed $BetaVersion
    if ($null -ne (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'The record still says "unfinished".' }
    Assert-ConnectsAgain
}
Step 'the setup hangs before it is done: nobody can connect until it is, and then at once' {
    Set-LastUpdateBack
    # Longer than any limit of the service for this.
    Invoke-Held { Assert-Refuses 150 }
    Wait-Update $NewVersion 0
    Assert-ConnectsAgain
    Assert-Installed $NewVersion
    Assert-Updated $NewVersion
}
