# The part "published-updater" (installer-proof-silent.ps1): the source of the first published beta, built with the key and the server of this run. Its own
# updater installs a version with the new one, and that one the next by itself. The runner's own user, an administrator, clicks: the old way needs one.

$seat = Open-OwnSeat
Step 'an update from one adapter to four that fails leaves the one' {
    $null = Invoke-Installer $FromVersion 0 @("/USER=$env:USERNAME")
    Assert-Installed $FromVersion
    $with = @(Get-MachineState | Where-Object { $_ -match '^(adapter|adapter entry|network device|driver .*|service) ' })
    Invoke-Installer $BrokenVersion 30
    Get-SetupLogEnd
    Assert-Installed $FromVersion
    Assert-Same $with { Get-MachineState | Where-Object { $_ -match '^(adapter|adapter entry|network device|driver .*|service) ' } }
    if ($null -ne (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').MoreAdapters) { throw 'The record has more adapters.' }
}
Step 'the updater of the published beta installs a version with the new one' {
    $null = Invoke-Installer $FromVersion 0 @("/USER=$env:USERNAME")
    Assert-Installed $FromVersion
    Set-Releases (New-Release $OldVersion)
    & $appStart update $app $pictures $OldVersion install | ForEach-Object { Write-Evidence "  $_" }
    if ($LASTEXITCODE -ne 0) { throw "The clicks did not lead where they should ($LASTEXITCODE)." }
    Wait-Update $OldVersion 0
    Assert-NotByService $OldVersion
    Assert-Installed $OldVersion
    # The old program that waits opens it.
    for ($i = 0; $i -lt 60 -and @(Get-App $seat).Count -ne 1; $i++) { Start-Sleep 1 }
    if (@(Get-App $seat).Count -ne 1) { throw "After it the app runs $(@(Get-App $seat).Count) times." }
    Stop-AppOf $seat
}
Step 'and from there on it goes by itself, and the app comes back' {
    # The service, and so the program that opens the app again, is in session 0.
    if (!$seat.Session) { throw 'This desktop is in the session of the service, so this shows less than it says.' }
    "the desktop is in session $($seat.Session)"
    $before = @(Get-Mine)
    Set-Releases (New-Release $NewVersion)
    Start-App $seat '--background'
    Assert-InTray $seat
    Start-Watch $seat
    Wait-Silent $NewVersion 0
    Assert-InTray $seat
    Assert-NothingSeen $seat 'the first update by itself'
    Assert-Installed $NewVersion
    Assert-Updated $NewVersion
    if (!$before.Count -or ($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
    Assert-NothingLeft
}
