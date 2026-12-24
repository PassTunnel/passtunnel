# The part "silent-waits" (installer-proof-silent.ps1): as long as the user does something with the app, nothing is installed.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
$seat = Open-Seat $alice 'alice'

Step 'the window is open, minimized, or a dialog is' {
    # A stable version here, so without betas.
    Initialize-App $seat @()
    Set-Releases (New-Release $NewVersion)
    Start-App $seat
    Wait-Download $NewVersion
    Assert-Waits 'the window is open'
    Invoke-Window $seat 'minimize'
    Assert-Waits 'the window is minimized'
    # A second start shows the window again.
    $null = Invoke-Seat $seat 'start' $app
    Start-Sleep 3
    Invoke-Window $seat 'edit'
    Invoke-Window $seat 'close'
    Assert-Waits 'the window is closed with a dialog in it'
}
Step 'the setting is off' {
    $null = Invoke-Seat $seat 'start' $app
    Start-Sleep 3
    Invoke-Window $seat 'cancel'
    Invoke-Window $seat 'switch', 'Install updates automatically', 'off'
    Invoke-Window $seat 'close'
    Assert-Waits '"Install updates automatically" is off'
    # What was downloaded for it is gone.
    if (Test-Path -LiteralPath (Join-Path $download 'installer.exe')) { throw 'The download is still there.' }
}
Step 'afterwards it is installed, also after a restart of the app and with one download' {
    Stop-AppOf $seat
    Start-App $seat
    Invoke-Window $seat 'switch', 'Install updates automatically', 'on'
    Invoke-Window $seat 'close'
    Stop-AppOf $seat
    # Forgets when it has looked, so it looks a minute later.
    Set-Releases (New-Release $NewVersion)
    $count = Get-DownloadCount $NewVersion
    Start-App $seat '--background'
    Wait-Download $NewVersion
    # Before the two minutes are over.
    Stop-AppOf $seat
    Start-Watch $seat
    Start-App $seat '--background'
    Wait-Silent $NewVersion 0
    Assert-InTray $seat
    Assert-NothingSeen $seat 'the app updates itself after it had waited'
    if ((Get-DownloadCount $NewVersion) -ne $count + 1) { throw "The installer was downloaded $((Get-DownloadCount $NewVersion) - $count) times." }
    Assert-Installed $NewVersion
    Assert-Updated $NewVersion
    Assert-NothingLeft
}
