# The part "silent-click" (installer-proof-silent.ps1): the button in the window and `passtunnel update`, for a standard user.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
$seat = Open-Seat $alice 'alice'
$command = Join-Path $installDir 'bin\passtunnel.exe'

# Our window may be there. Nothing else, and no question.
function Assert-OnlyOurs([string]$Title) {
    $seen = @(Stop-Watch $seat $Title | Where-Object program -ne 'PassTunnel')
    $words = $seen | ForEach-Object { "$($_.at) $($_.program) '$($_.title)' $($_.class)" }
    if ($seen.Count) { throw "She saw: $($words -join '; ')" }
    'no question of Windows, and no window but the app'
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
    Start-Watch $seat
    try { $reply = Invoke-Seat $seat 'run' $appStart @('update', $app, $seat.Folder, $BetaVersion, 'betas') 0 420 }
    finally { Get-ChildItem -LiteralPath $seat.Folder -Filter '*.png' | Move-Item -Destination $pictures -Force }
    $reply.said -split '\r?\n' | ForEach-Object { Write-Evidence "  $_" }
    Wait-Update $BetaVersion 0
    Assert-ByService $BetaVersion
    Assert-OnlyOurs 'the click'
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
    Invoke-Window $seat 'close'
}
Step 'the command, while the user is connected and the app is open' {
    Set-Releases (New-Release $NewVersion)
    $before = @(Get-Mine)
    $tunnel = Connect-Seat $seat
    Start-Watch $seat
    $reply = Get-Said (Send-Seat $seat 'run' $command @('update', '--json') 240)
    if ($reply.code -ne 4 -or $reply.said -notmatch 'input_required') { throw "Without a yes it says $($reply.said)." }
    Assert-Tunnel $seat $tunnel
    # 10: it has begun.
    $reply = Invoke-Seat $seat 'run' $command @('update', '--yes', '--json') 10 240
    if ($reply.said -notmatch '"installing"') { throw "It says $($reply.said)." }
    Wait-Update $NewVersion 0
    Assert-ByService $NewVersion
    for ($i = 0; $i -lt 60 -and !@(Get-App $seat).Count; $i++) { Start-Sleep 1 }
    if (@(Get-App $seat).Count -ne 1) { throw 'The app was not opened again.' }
    Assert-OnlyOurs 'the command'
    Assert-Installed $NewVersion
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN still runs.' }
    if (($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
}
