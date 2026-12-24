# The part "published" (installer-proof-silent.ps1): from the first published beta, which asks for an administrator and whose service everybody can send codes.
# Its updater takes only what our real key has signed, which no proof has. So this is in two halves: the published installer itself, updated as its setup
# would do it, and the same source built with the key and the server of this run, whose own updater does it. The runner's own user, an administrator, clicks:
# the old way needs one.

$published = '1.9.1-beta.1'
$original = Join-Path $proofRoot "PassTunnel-$published-Windows-x64.exe"

Step 'the published beta itself, updated to this code' {
    Invoke-WebRequest "https://github.com/PassTunnel/passtunnel/releases/download/v$published/PassTunnel-$published-Windows-x64.exe" -OutFile $original -TimeoutSec 180 -MaximumRetryCount 3 -RetryIntervalSec 5
    # As the release has it.
    if ((Get-FileHash -LiteralPath $original).Hash -ne 'ba4d5632e3f115f954c9209d8620922eed9bdb2fc8d887e23ee12018245c2ca2') { throw 'The published installer has another hash.' }
    $code = Invoke-Program $original @('/S', "/USER=$($alice.Name)")
    if ($code -ne 0) { throw "The published installer ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $published
    Connect-User $alice
    $null = Invoke-Client $alice @('disconnect')
    $said = Invoke-Ask $alice @('code', '128')
    if ($said -eq '5') { throw 'The published service is closed already, so this shows nothing.' }
    "before: a code from an ordinary user reaches the service (error $said)"
    # What its setup starts, with a window that shows the progress.
    $code = Invoke-Program (Get-Installer $NextVersion) @('/UPDATE')
    if ($code -ne 0) { throw "The update ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $NextVersion
    Assert-ServiceClosed $alice
    Connect-User $alice
    $null = Invoke-Client $alice @('disconnect')
    Invoke-Uninstaller
}
Remove-Rest

$seat = Open-OwnSeat
Step 'the updater of the published beta installs a version with the new one' {
    $null = Invoke-Installer $FromVersion 0 @("/USER=$env:USERNAME")
    Assert-Installed $FromVersion
    Set-Releases (New-Release $OldVersion)
    & $appStart update $app $pictures $OldVersion install | ForEach-Object { Write-Evidence "  $_" }
    if ($LASTEXITCODE -ne 0) { throw "The clicks did not lead where they should ($LASTEXITCODE)." }
    Wait-Update $OldVersion 0
    Assert-NotByService $OldVersion
    Assert-Installed $OldVersion
    Assert-ServiceClosed $alice
    Stop-AppOf $seat
}
Step 'and from there on it goes by itself' {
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
