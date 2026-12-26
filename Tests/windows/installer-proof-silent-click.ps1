# The part "silent-click" (installer-proof-silent.ps1): the button in the window and `passtunnel update`, for a standard user.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
$seat = Open-Seat $alice 'alice'
$command = Join-Path $installDir 'bin\passtunnel.exe'

# Our window may be there. Nothing else, and no question.
# -Message: but what an app says that is opened during an update. Windows shows it, because that app has to end.
function Assert-OnlyOurs([string]$Title, [switch]$Message) {
    $seen = @(Stop-Watch $seat $Title | Where-Object program -ne 'PassTunnel')
    if ($Message) {
        $said = @($seen | Where-Object { $_.program -eq 'csrss' -and $_.title -ceq 'PassTunnel' })
        $seen = @($seen | Where-Object { $_ -notin $said })
    }
    $words = $seen | ForEach-Object { "$($_.at) $($_.program) '$($_.title)' $($_.class)" }
    if ($seen.Count) { throw "She saw: $($words -join '; ')" }
    if ($Message -and $said.Count -ne 1) { throw "The message was there $($said.Count) times." }
    "no question of Windows, and no window but the app$(if ($Message) { ' and its message' })"
}

# The setup unpacks and looks at everything first, and nothing else shows that it works. So the app stays until it is in the way (issue #462).
function Assert-StaysUntilAsked([int]$Skip) {
    $null = Wait-Logged $Skip 'The installer has started' 300
    Start-Sleep 3
    # In this order: whoever is gone before the setup waits has left too early.
    $isThere = @(Get-App $seat).Count -eq 1
    $isAsked = @(Get-Content -LiteralPath $setupLog | Select-Object -Skip $Skip) -like '*Waiting until PassTunnel is closed*'
    if (!$isThere -and !$isAsked) { throw 'The app has left before the setup waits for it.' }
    if (!$isThere) { $notShown.Add('that the app stays while the setup unpacks, which was too fast') }
    Wait-SetupWaits $Skip
    for ($i = 0; $i -lt 100 -and @(Get-App $seat).Count; $i++) { Start-Sleep -Milliseconds 200 }
    if (@(Get-App $seat).Count) { throw 'The app stays, and the setup waits for it.' }
}

Step 'when the service does not run, Windows asks for an administrator, and without an answer nothing changes' {
    Show-Question $seat
    Set-Releases (New-Release $NewVersion)
    Stop-ServiceAndWait PassTunnel
    try {
        Start-Watch $seat
        $sent = Send-Seat $seat 'run' $command @('update', '--yes', '--json') 240
        # It downloads first.
        Close-Question 120
        $reply = Get-Said $sent
        $seen = @(Stop-Watch $seat 'the command without the service' | Where-Object program -eq 'consent')
        if ($reply.code -in 0, 10) { throw "It says $($reply.said)." }
        # The question is ended from outside, and Windows then tells the app another error than after "No".
        if ($seen.Count -and $reply.said -notmatch 'auth_cancelled|update_failed') { throw "After the question it says $($reply.said)." }
        if (!$seen.Count) { $notShown.Add('the question of Windows when the service does not run') }
    } finally { Start-Service PassTunnel }
    if (Get-LastUpdate) { throw "An update was written down: $(Get-LastUpdate)" }
    Assert-Installed $OldVersion
    "asked: $($seen.Count), the command ended with $($reply.code)"
}
Step 'somebody else is connected: without a yes nothing happens, nor without an answer to Windows' {
    Add-LocalGroupMember -Name $groupName -Member $bob.Name
    Set-Releases (New-Release $NewVersion)
    $null = Connect-User $bob
    $tunnel, $service = (Get-Tunnel), (Get-ServiceId)
    Start-Watch $seat
    $reply = Get-Said (Send-Seat $seat 'run' $command @('update', '--json') 240)
    if ($reply.code -ne 4 -or $reply.said -notmatch 'input_required') { throw "Without a yes it says $($reply.said)." }
    Assert-NothingSeen $seat 'the command, while somebody else is connected'
    # With one it is a matter for an administrator: the service ends nobody's connection for somebody else.
    Start-Watch $seat
    $sent = Send-Seat $seat 'run' $command @('update', '--yes', '--json') 240
    Close-Question 120
    $reply = Get-Said $sent
    $seen = @(Stop-Watch $seat 'the command with a yes, while somebody else is connected' | Where-Object program -eq 'consent')
    if ($reply.code -in 0, 10) { throw "It says $($reply.said)." }
    if (!$seen.Count) { $notShown.Add('the question of Windows before the connection of somebody else ends') }
    if ((Get-Tunnel) -ne $tunnel -or (Get-ServiceId) -ne $service) { throw 'The connection of the other user has ended.' }
    if (Get-LastUpdate) { throw "An update was written down: $(Get-LastUpdate)" }
    $null = Invoke-Client $bob @('disconnect')
    for ($i = 0; $i -lt 30 -and @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
    Assert-Installed $OldVersion
}
Step 'one click in the window, and Windows asks nothing' {
    Set-Releases (New-Release $BetaVersion)
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    Start-Watch $seat
    try {
        $sent = Send-Seat $seat 'run' $appStart @('update', $app, $seat.Folder, $BetaVersion, 'betas') 420
        $problem = $null
        # What the clicks say about it comes first.
        try { $null = Assert-StaysUntilAsked $skip } catch { $problem = $_ }
        $reply = Get-Said $sent
        if ($reply.code) { throw "The clicks: $($reply.said)" }
        if ($problem) { throw $problem }
    } finally { Get-ChildItem -LiteralPath $seat.Folder -Filter '*.png' | Move-Item -Destination $pictures -Force }
    $reply.said -split '\r?\n' | ForEach-Object { Write-Evidence "  $_" }
    Wait-Update $BetaVersion 0
    Assert-ByService $BetaVersion
    Assert-OnlyOurs 'the click'
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
    Invoke-Window $seat 'close'
}
Step 'the command, while the user is connected and the app is open. An app that is opened while the setup waits says so and ends, and the update goes on' {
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
        $reply = Invoke-Seat $seat 'run' $command @('update', '--yes', '--json') 10 240
        if ($reply.said -notmatch '"installing"') { throw "It says $($reply.said)." }
        Assert-StaysUntilAsked $skip
        $null = Invoke-Seat $seat 'start' $app
        Start-Sleep 5
        if (@(Get-App $seat).Count) { throw 'The app that was opened meanwhile is in the way of the setup.' }
        if ($hanging.HasExited -or (Get-LastUpdate) -notlike "$NewVersion - *") { throw "It was too late to show anything: $(Get-LastUpdate)" }
    } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
    Wait-Update $NewVersion 0
    Assert-ByService $NewVersion
    for ($i = 0; $i -lt 60 -and !@(Get-App $seat).Count; $i++) { Start-Sleep 1 }
    if (@(Get-App $seat).Count -ne 1) { throw 'The app was not opened again.' }
    Assert-OnlyOurs 'the command' -Message
    Assert-Installed $NewVersion
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN still runs.' }
    if (($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
}
