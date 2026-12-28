# The part "silent-click" (installer-proof-silent.ps1): the button in the window and `passtunnel update`, for a standard user.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
$seat = Open-Seat $alice 'alice'
$command = Join-Path $installDir 'bin\passtunnel.exe'

# Our window may be there. Nothing else, and no question.
# -Window: and the one that stays during the update, which must have been there once.
function Assert-OnlyOurs([string]$Title, [switch]$Window) {
    $script:watched = @(Stop-Watch $seat $Title)
    # A message box of Windows has this class, whoever has asked for it.
    $seen = @($watched | Where-Object { $_.program -ne 'PassTunnel' -or $_.class -eq '#32770' })
    if ($Window) {
        $between = @($seen | Where-Object program -eq 'PassTunnel.Update')
        if ($between.Count -ne 1) { throw "The window of the update was there $($between.Count) times." }
        $seen = @($seen | Where-Object program -ne 'PassTunnel.Update')
    }
    $words = $seen | ForEach-Object { "$($_.at) $($_.program) '$($_.title)' $($_.class)" }
    if ($seen.Count) { throw "She saw: $($words -join '; ')" }
    "no question of Windows, and no window but the app$(if ($Window) { ', and the one of the update between the two' })"
}

# The setup unpacks and looks at everything first, and nothing else shows that it works. So the app stays until it is in the way (issue #462).
# By its process: the setup can be done, and the next app there, before this looks again.
function Assert-StaysUntilAsked([int]$Skip, $Sent) {
    $old = $null
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); ; Start-Sleep -Milliseconds 100) {
        if ($clock.Elapsed.TotalSeconds -gt 390) { throw "The setup did not get that far. $(Get-SetupLogEnd)" }
        # In this order: whoever is gone before the setup says that it waits has left too early.
        $isGone = $old -and $old.HasExited
        $log = @(Get-Content -LiteralPath $setupLog | Select-Object -Skip $Skip)
        $asked = $log -like '*Waiting until PassTunnel is closed*' | Select-Object -First 1
        if ($asked) { break }
        # It has ended without an update.
        if ((Test-Path -LiteralPath "$($Sent.Path).reply") -and !($log -like '*Updating PassTunnel*')) { throw 'No update began.' }
        if ($log -like '*The installer has started*') {
            if (!$old) { throw 'No app was there when the installer started.' }
            if ($isGone) { throw 'The app has left before the setup waits for it.' }
        } elseif (!$old -or $isGone) {
            # The clicks start it, or it is there already.
            $old = Get-App $seat | Select-Object -First 1 | ForEach-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue }
            # Without it nobody learns later whether it has ended.
            if ($old) { $null = $old.Handle }
        }
    }
    if (!$old) { throw 'The app was not seen.' }
    # It opens the window of the update first, for which it has 15 seconds, and clears what was copied.
    if (!$old.WaitForExit(40000)) { throw 'The app stays, and the setup waits for it.' }
    # For `Get-Gap`. It goes on until the next app is there.
    $script:between = Get-Process -Name PassTunnel.Update -ErrorAction SilentlyContinue | Where-Object SessionId -eq $seat.Session | Select-Object -First 1
    if ($between) { $null = $between.Handle }
    $script:appEnded = $old.ExitTime.ToUniversalTime()
    # Both can have come since the last look. The log has whole seconds.
    if ($appEnded -lt [DateTimeOffset]::Parse($asked.Split(' ')[0]).UtcDateTime) { throw "The app has left at $($appEnded.ToString('HH:mm:ss.fff')), before the setup waits for it: $asked" }
}
# How long the user is without the app, for the evidence: from the end of the app to the window of the next one, and how long the window of the update is there.
# The watch says when a window came, and Windows when a program ended. It is some seconds, also on a slow runner.
function Get-Gap {
    # The watch has the time of day alone.
    function Get-Moment([string]$At) {
        $moment = $appEnded.Date + [TimeSpan]::Parse($At, [cultureinfo]::InvariantCulture)
        if (($moment - $appEnded).TotalHours -gt 12) { $moment.AddDays(-1) } elseif (($appEnded - $moment).TotalHours -gt 12) { $moment.AddDays(1) } else { $moment }
    }
    $update = Get-Moment ($watched | Where-Object program -eq 'PassTunnel.Update' | Select-Object -First 1).at
    $next = $watched | Where-Object program -eq 'PassTunnel' | ForEach-Object { Get-Moment $_.at } | Where-Object { $_ -gt $appEnded } | Select-Object -First 1
    if (!$next) { throw 'The window of the next app came after the watch, or before the end of the old one.' }
    if (!$between -or !$between.WaitForExit(45000)) { throw 'The window of the update stays.' }
    $stayed = $between.ExitTime.ToUniversalTime() - $update
    if (($next - $appEnded).TotalSeconds -gt 45) { throw "The app was away for $(($next - $appEnded).TotalSeconds) s." }
    "MEASURED: the app was away for $(($next - $appEnded).TotalSeconds.ToString('0.0')) s, and the window of the update was there for $($stayed.TotalSeconds.ToString('0.0')) s"
}
# The command says that it cannot, for this reason, and nothing has changed.
function Assert-Refused([string]$Why, [string[]]$Options = @('--yes')) {
    $service, $last = (Get-ServiceId), (Get-LastUpdate)
    $reply = Get-Said (Send-Seat $seat 'run' $command (@('update', '--json') + $Options) 240)
    if ($reply.code -ne 9 -or $reply.said -notmatch '"update_unavailable"' -or $reply.said -notlike "*$Why*") { throw "It ends with $($reply.code) and says $($reply.said)." }
    if ((Get-LastUpdate) -cne $last) { throw "An update was written down: $(Get-LastUpdate)" }
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped or started.' }
    "it ends with $($reply.code): $($reply.said -replace '\s*\r?\n\s*', ' ')"
}
# What starts the update runs meanwhile, because it can end before the installer has unpacked. What it says comes first.
function Invoke-Begin([string]$Program, [string[]]$Words, [int]$Expected, [int]$Seconds) {
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    $sent = Send-Seat $seat 'run' $Program $Words $Seconds
    $problem = $null
    try { Assert-StaysUntilAsked $skip $sent } catch { $problem = $_ }
    $reply = Get-Said $sent
    if ($reply.code -ne $Expected) { throw "$($sent.What): $($reply.code), expected ${Expected}: $($reply.said)" }
    if ($problem) { throw $problem }
    $reply
}

Step 'when the service does not run, the command says that it cannot, and Windows asks nothing' {
    # So that it is known what the watch would have seen.
    Show-Question $seat
    Set-Releases (New-Release $NewVersion)
    Stop-ServiceAndWait PassTunnel
    try {
        Start-Watch $seat
        Assert-Refused 'The PassTunnel service'
        Assert-NothingSeen $seat 'the command without the service'
    } finally { Start-Service PassTunnel }
    Assert-Installed $OldVersion
}
Step 'somebody else is connected: without a yes nothing happens, nor with one' {
    Add-LocalGroupMember -Name $groupName -Member $bob.Name
    Set-Releases (New-Release $NewVersion)
    $null = Connect-User $bob
    $tunnel = Get-Tunnel
    Start-Watch $seat
    Assert-Refused 'Another user' @()
    # The service ends nobody's connection for somebody else, and there is no other way.
    Assert-Refused 'Another user'
    Assert-NothingSeen $seat 'the command, while somebody else is connected'
    if ((Get-Tunnel) -ne $tunnel) { throw 'The connection of the other user has ended.' }
    $null = Invoke-Client $bob @('disconnect')
    for ($i = 0; $i -lt 30 -and @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
    Assert-Installed $OldVersion
}
Step 'one click in the window, and Windows asks nothing' {
    Set-Releases (New-Release $BetaVersion)
    Start-Watch $seat
    try { $reply = Invoke-Begin $appStart @('update', $app, $seat.Folder, $BetaVersion, 'betas') 0 420 }
    finally { Get-ChildItem -LiteralPath $seat.Folder -Filter '*.png' | Move-Item -Destination $pictures -Force }
    $reply.said -split '\r?\n' | ForEach-Object { Write-Evidence "  $_" }
    Wait-Update $BetaVersion 0
    Assert-ByService $BetaVersion
    Assert-OnlyOurs 'the click' -Window
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
    Get-Gap
    Invoke-Window $seat 'close'
}
Step 'the command, while the user is connected and the app is open. An app that is opened while the setup waits opens the window of the update and ends, and the update goes on' {
    Set-Releases (New-Release $NewVersion)
    $before = @(Get-Mine)
    $tunnel = Connect-Seat $seat
    Start-Watch $seat
    $reply = Get-Said (Send-Seat $seat 'run' $command @('update', '--json') 240)
    if ($reply.code -ne 4 -or $reply.said -notmatch 'input_required') { throw "Without a yes it says $($reply.said)." }
    Assert-Tunnel $seat $tunnel
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    # It keeps the setup waiting, for a minute at most.
    $hanging = Start-HangingCommand $alice
    try {
        # 10: it has begun.
        $reply = Invoke-Begin $command @('update', '--yes', '--json') 10 240
        if ($reply.said -notmatch '"installing"') { throw "It says $($reply.said)." }
        $null = Invoke-Seat $seat 'start' $app
        for ($i = 0; $i -lt 20 -and @(Get-App $seat).Count; $i++) { Start-Sleep 1 }
        if (@(Get-App $seat).Count) { throw 'The app that was opened meanwhile is in the way of the setup.' }
        $shown = @(Get-CimInstance Win32_Process -Filter "Name='PassTunnel.Update.exe' AND SessionId=$($seat.Session)")
        if ($shown.Count -ne 1 -or $shown[0].ExecutablePath -notlike '*\AppData\Local\PassTunnel\update-window\*') { throw "The window of the update does not run from its own folder: $($shown.Count)" }
        if ($hanging.HasExited -or (Get-LastUpdate) -notlike "$NewVersion - *") { throw "It was too late to show anything: $(Get-LastUpdate)" }
    } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
    # And once more shortly before the end. It brings that window to the front, or stays, and then nobody has to open another one.
    $null = Wait-Logged $skip 'Starting the service' 120
    $null = Invoke-Seat $seat 'start' $app
    Wait-Update $NewVersion 0
    Assert-ByService $NewVersion
    for ($i = 0; $i -lt 60 -and !@(Get-App $seat).Count; $i++) { Start-Sleep 1 }
    Invoke-Window $seat 'wait'
    $id = @(Get-App $seat).ProcessId
    Start-Sleep 10
    if (@($id).Count -ne 1 -or "$(@(Get-App $seat).ProcessId)" -ne "$id") { throw 'The app was not opened again, or did not stay.' }
    Assert-OnlyOurs 'the command' -Window
    Assert-Installed $NewVersion
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN still runs.' }
    if (($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
}
Step 'when nobody opens the app after an update, the window that is left says so and does it' {
    # As the user: it takes the app of this Windows session for the one that is awaited.
    Get-App $seat | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Start-Sleep 2
    # From another folder, as the app starts it.
    $copy = Join-Path $seat.Folder 'PassTunnel.Update.exe'
    Copy-Item -LiteralPath (Join-Path $installDir 'PassTunnel.Update.exe') -Destination $copy
    try { $reply = Get-Said (Send-Seat $seat 'run' $appStart @('between', $copy, (Join-Path $seat.Folder 'update-not-opened.png')) 180) }
    finally { Get-ChildItem -LiteralPath $seat.Folder -Filter '*.png' | Move-Item -Destination $pictures -Force }
    if ($reply.code -ne 0) { throw $reply.said }
    if (@(Get-App $seat).Count -ne 1) { throw 'The app was not opened.' }
    $reply.said
    # And the one that an app has opened which was started during an update: nobody has to click there.
    Get-App $seat | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Start-Sleep 2
    $reply = Get-Said (Send-Seat $seat 'run' $appStart @('alone', $copy) 120)
    if ($reply.code -ne 0) { throw $reply.said }
    if (@(Get-App $seat).Count -ne 1) { throw 'The app was not opened by itself.' }
    $reply.said
    # After an update that began by itself the setup opens the app without its window. Whoever has opened it meanwhile gets to see it.
    Get-App $seat | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
    Start-Sleep 2
    Start-App $seat @('--after-update', '--background')
    $id = @(Get-App $seat).ProcessId
    Start-Sleep 5
    $reply = Get-Said (Send-Seat $seat 'run' $appStart @('alone', $copy) 120)
    if ($reply.code -ne 0) { throw $reply.said }
    if ("$(@(Get-App $seat).ProcessId)" -ne "$id") { throw 'It is not the app that ran already.' }
}
