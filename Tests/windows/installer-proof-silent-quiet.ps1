# The part "silent" (installer-proof-silent.ps1): what a user sees of an update that installs itself, which is nothing.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Publish-Update $BetaVersion
$seat = Open-Seat $alice 'alice'

# First, because all that follows is built on it.
Step 'the service says to the setup that somebody is connected, and does not stop' {
    Assert-ServiceClosed $bob
    $tunnel, $service = (Connect-Seat $seat), (Get-ServiceId)
    # As Windows hands it on: 170 is ERROR_BUSY. 120 would be a service that does not know the code, or does not listen to it.
    $said = & $appStart ask code 128
    if ($said -ne '170') { throw "With a connection the code 128 gives $said, not 170." }
    $null = Assert-Tunnel $seat $tunnel
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
    Disconnect-Seat $seat
    # And in the setup itself: nobody is connected when it looks first, and somebody is when it wants to stop the service.
    $hanging = Start-HangingCommand $alice
    try {
        $skip = @(Get-Content -LiteralPath $setupLog).Count
        $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $BetaVersion) + '--background') 300
        Wait-SetupWaits $skip
        $tunnel = Connect-Seat $seat
    } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
    $null = Assert-Said (Get-Said $sent).said 'send_installer, update_started'
    Wait-Update $BetaVersion 27
    $null = Wait-Logged $skip '170, somebody is connected' 5
    Assert-Tunnel $seat $tunnel
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
    Assert-Installed $OldVersion
    Disconnect-Seat $seat
    'the code 128 gives 170, and the setup ends with 27'
}
Step 'the watch sees a window, a question of Windows and nothing else' {
    Start-Watch $seat
    Start-Sleep 5
    Assert-NothingSeen $seat 'nothing'
    Start-Watch $seat
    Start-App $seat
    Invoke-Window $seat 'close'
    Stop-AppOf $seat
    if (!@(Stop-Watch $seat 'the window of the app, on purpose' | Where-Object program -eq 'PassTunnel').Count) { throw 'It has not seen the window of the app.' }
    Show-Question $seat
}
Step 'an app that was not open is not opened' {
    Start-Watch $seat
    Assert-Said (Invoke-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $BetaVersion) + '--background') 0 300).said 'send_installer, update_started'
    Wait-Update $BetaVersion 0
    Assert-ByService $BetaVersion
    # Longer than the end of an update takes.
    Start-Sleep 20
    if (@(Get-Process -Name PassTunnel -ErrorAction SilentlyContinue).Count) { throw 'It was opened.' }
    Assert-NothingSeen $seat 'an update without the app'
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
    if (Test-Path -LiteralPath $staged) { throw "$staged is left." }
}
Step 'the app finds the next version, downloads it and has it installed, with no click and nothing to see' {
    # The app with a choice that is not the usual one.
    Initialize-App $seat 'Get beta versions' 'off'
    $before = @(Get-Mine)
    if ($before.Count -lt 2 -or "$before" -notmatch '"Betas":false') { throw 'There is no profile, or the choice was not saved.' }
    $asked = @(Get-Content -LiteralPath $requests).Count
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    Set-Releases (New-Release $NewVersion)
    Start-App $seat '--background'
    Assert-InTray $seat
    $old = (Get-App $seat)[0].ProcessId
    Start-Watch $seat
    # Meanwhile a program of another user tries what it can.
    $attacker = Start-Script $bob 'attack.ps1' @($installDir, $setupLog)
    try { Wait-Silent $NewVersion 0 } finally { $null = New-Item -ItemType File -Path $stop }
    $result = Wait-Output $attacker | ConvertFrom-Json
    $null = Wait-Logged $skip 'accepted, it stops' 5
    Assert-InTray $seat
    Start-Sleep 10
    Assert-NothingSeen $seat 'the app updates itself'
    if ((Get-App $seat)[0].ProcessId -eq $old) { throw 'It is still the old app.' }
    if ($result.works -ne 7) { throw "In his own folder the other user could do $($result.works) of 7 things." }
    if (@($result.done).Count) { throw "The other user could: $($result.done -join ', ')" }
    Assert-Installed $NewVersion
    Assert-Updated $NewVersion
    if (($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
    Assert-NothingLeft
    if (Test-Path -LiteralPath $staged) { throw "$staged is left." }
    if ((Get-DownloadCount $NewVersion) -ne 1) { throw "The installer was downloaded $(Get-DownloadCount $NewVersion) times." }
    "$(@(Get-Content -LiteralPath $requests).Count - $asked) requests, the profile and the settings as before"
}
Step 'the new version connects' {
    # The setup has let it go.
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
}
Step 'the requests say nothing about the user or the version' {
    $lines = @(Get-Content -LiteralPath $requests)
    foreach ($line in $lines) {
        if ($line -cnotmatch '^GET (/repos/PassTunnel/passtunnel/releases(\?per_page=100&page=1|/assets/[0-9]+)|/files/[0-9]+) \| ') { throw "Not expected: $line" }
        foreach ($header in ($line -split ' \| ' | Select-Object -Skip 1)) {
            if ($header -cnotmatch "^(Host: 127\.0\.0\.1:$UpdatePort|User-Agent: PassTunnel|Accept: application/(vnd\.github\+json|octet-stream)|Connection: Keep-Alive)$") { throw "Not expected: $header" }
        }
    }
    "$($lines.Count) requests"
}
