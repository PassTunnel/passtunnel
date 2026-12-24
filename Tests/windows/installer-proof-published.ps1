# The part "published" (installer-proof-silent.ps1): from the first published beta, which asks for an administrator.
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
    # What its setup starts, with a window that shows the progress.
    $code = Invoke-Program (Get-Installer $NextVersion) @('/UPDATE')
    if ($code -ne 0) { throw "The update ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $NextVersion
    Assert-NothingInTheWay
    Connect-User $alice
    $null = Invoke-Client $alice @('disconnect')
    Assert-NothingInTheWay
    Invoke-Uninstaller
}
Remove-Rest

# Its service knows nothing of all this. So the setup keeps the log of the connection open while it stops the service, and nobody can begin one meanwhile.
# Without windows, as then nobody is asked, and with a command that hangs, so that the setup waits at a known place.
function Install-Published {
    $code = Invoke-Program $original @('/S', "/USER=$($alice.Name)")
    if ($code -ne 0) { throw "The published installer ended with $code. $(Get-SetupLogEnd)" }
}
function Start-Next {
    $installer = Start-Process -FilePath (Get-Installer $NextVersion) -ArgumentList '/S', '/UPDATE' -PassThru
    $null = $installer.Handle
    $installer
}
function Get-NextCode($Installer) {
    if (!$Installer.WaitForExit(300000)) { $Installer.Kill($true); throw 'The installer did not end.' }
    $Installer.ExitCode
}
foreach ($moment in 'up', 'being made', 'ending') {
    Step "the published service is not stopped when a connection is $moment in the last moment" {
        if (!(Test-Path -LiteralPath $installDir)) { Install-Published }
        Assert-Holds $moment $alice { Start-Next } {
            param($Installer)
            $code = Get-NextCode $Installer
            if ($code -ne 27) { throw "The update ended with $code. $(Get-SetupLogEnd)" }
        }
        Assert-Installed $published
    }
}
Step 'somebody connects with the published beta while its service is stopped: no connection is lost' {
    if (!(Test-Path -LiteralPath $installDir)) { Install-Published }
    $go = Join-Path $shareDir 'go-published'
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    $hanging = Start-HangingCommand $alice
    try {
        $connects = Start-As $alice $appStart @('ask', 'connect-again', $profilePath, $go, '150')
        $installer = Start-Next
        Wait-SetupWaits $skip
        # As soon as it is in the log.
        $watch = Start-ThreadJob {
            for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 120; Start-Sleep -Milliseconds 2) {
                if (@(Get-Content -LiteralPath $using:setupLog | Select-Object -Skip $using:skip) -like '*Stopping the service*') { $null = New-Item -ItemType File -Path $using:go; return 'said' }
            }
        }
    } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
    $said = $watch | Wait-Job -Timeout 130 | Receive-Job
    $watch | Remove-Job -Force
    if ($said -ne 'said') { throw "The setup did not stop the service. $(Get-SetupLogEnd)" }
    $code = Get-NextCode $installer
    $answers = (Wait-Output $connects 200) -replace '\s*\r?\n\s*', ', '
    # It connects once and then stops, so a connection that is lost is not there now.
    if ($answers -notmatch ': connected') { throw "It was never connected: $answers" }
    $null = Get-Tunnel
    if ($code -notin 0, 27) { throw "The update ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $(if ($code) { $published } else { $NextVersion })
    if ($code) { $notShown.Add('a connect while the setup stops the service of the published beta: it came too early') }
    $null = Invoke-Client $alice @('disconnect')
    $null = Assert-NothingInTheWay
    "the update ended with $code, and the one who connects heard: $answers"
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
