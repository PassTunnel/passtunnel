# The part "silent-connections" (installer-proof-silent.ps1): nobody loses a connection, and another user of the PC notices nothing.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Add-LocalGroupMember -Name $groupName -Member $bob.Name
Publish-Update $BetaVersion
Publish-Update $NewVersion
$seat = Open-Seat $alice 'alice'
$other = Open-Seat $bob 'bob'

# Of the setup: from here on it waits for `passtunnel` to end, and then stops the service.
function Wait-SetupWaits([int]$Skip) {
    for ($i = 0; $i -lt 900; $i++) {
        if (@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $Skip) -like '*Waiting until PassTunnel is closed*') { return }
        Start-Sleep -Milliseconds 100
    }
    throw "The setup did not get that far. $(Get-SetupLogEnd)"
}
function Get-InstalledVersion { (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Version }

Step 'it waits for a connection of the user and of another user, and for the app of another user' {
    Initialize-App $seat
    $tunnel = Connect-Seat $seat
    Set-Releases (New-Release $BetaVersion)
    Start-Watch $other
    Start-Watch $seat
    Start-App $seat '--background'
    Wait-Download $BetaVersion
    Assert-Waits 'the user is connected'
    Assert-Tunnel $seat $tunnel
    Disconnect-Seat $seat
    $tunnel = Connect-Seat $other
    Assert-Waits 'another user is connected'
    Assert-Tunnel $other $tunnel
    # Before the other one ends, so that there is no moment without.
    Start-App $other '--background'
    Disconnect-Seat $other
    Assert-Waits 'another user has the app open'
    Assert-InTray $other
    # Also for a program that does not look first.
    Assert-Said (Invoke-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $BetaVersion) + '--background') 0 300).said 'send_installer, app_open'
    if (Get-LastUpdate) { throw "An update was written down: $(Get-LastUpdate)" }
    Stop-AppOf $other
    Wait-Silent $BetaVersion 0
    Assert-InTray $seat
    Assert-NothingSeen $seat 'waiting, and then the update'
    Assert-NothingSeen $other 'waiting, and then the update of somebody else'
    if (@(Get-App $other).Count) { throw 'The app of the other user was opened.' }
    Assert-Installed $BetaVersion
    Stop-AppOf $seat
}
Step 'who connects while the setup waits keeps the connection' {
    $hanging = Start-HangingCommand $alice
    try {
        $skip = @(Get-Content -LiteralPath $setupLog).Count
        $service = Get-ServiceId
        $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $NewVersion) + '--background') 300
        Wait-SetupWaits $skip
        $tunnel = Connect-Seat $other
    } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
    Assert-Said (Get-Said $sent).said 'send_installer, update_started'
    Wait-Update $NewVersion 27
    Assert-Tunnel $other $tunnel
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
    Assert-Installed $BetaVersion
    Disconnect-Seat $other
}
# The service decides in one step whether it stops or connects. The connect begins at different moments around that one. However it ends, whoever was told
# "connected" is connected. The first ones should keep the service from stopping, and the last one meets the new service, which waits for the setup.
$ends = [System.Collections.Generic.List[string]]::new()
foreach ($delay in 0, 250, 600, 3000) {
    if ((Get-InstalledVersion) -ne $BetaVersion) { break }
    Step "somebody connects $delay ms after nothing is in the way of the setup any more" {
        $go = Join-Path $shareDir "go-$delay"
        $hanging = Start-HangingCommand $alice
        try {
            $skip = @(Get-Content -LiteralPath $setupLog).Count
            $connects = Send-Seat $other 'run' $appStart @('ask', 'connect-again', $profilePath, $go, '150') 400
            $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $NewVersion) + '--background') 300
            Wait-SetupWaits $skip
        } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
        Start-Sleep -Milliseconds $delay
        $null = New-Item -ItemType File -Path $go
        Assert-Said (Get-Said $sent).said 'send_installer, update_started'
        $answers = (Get-Said $connects).said -replace '\s*\r?\n\s*', ', '
        # It connects once and then stops, so a connection that is lost is not there now.
        if ($answers -notmatch ': connected') { throw "It was never connected: $answers" }
        $null = Assert-Tunnel $other (Get-Tunnel)
        for ($i = 0; $i -lt 300 -and ((Get-LastUpdate) -like '* - *' -or (Test-Path -LiteralPath $updateDir)); $i++) { Start-Sleep 1 }
        $code = (Get-LastUpdate).Split(' ')[1]
        if ($code -notin '0', '27') { throw "The update ended with $code. $(Get-SetupLogEnd)" }
        Assert-Installed $(if ($code -eq '0') { $NewVersion } else { $BetaVersion })
        $null = Assert-Tunnel $other (Get-Tunnel)
        Disconnect-Seat $other
        $ends.Add($code)
        "the update ended with $code, and the one who connects heard: $answers"
    }
}
if ('27' -notin $ends) { $notShown.Add('a connection that keeps the service from stopping in the last moment, in the race') }
if ('0' -notin $ends) { $notShown.Add('a connect that comes too late, in the race') }
