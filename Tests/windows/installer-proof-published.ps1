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

# Its service does not know the question whether it is idle. So the setup keeps the log of the connection open while it stops the service, and nobody can begin one.
# Without windows, as nobody is asked then, and with a command that hangs, so that the setup waits at a known place.
foreach ($moment in 'before the service is asked', 'while the service is stopped') {
    Step "somebody connects with the published beta ${moment}: no connection is lost" {
        $code = Invoke-Program $original @('/S', "/USER=$($alice.Name)")
        if ($code -ne 0) { throw "The published installer ended with $code. $(Get-SetupLogEnd)" }
        $isBefore = $moment -like 'before*'
        $go = Join-Path $shareDir "go-$([int]$isBefore)"
        $skip = @(Get-Content -LiteralPath $setupLog).Count
        $hanging = Start-HangingCommand $alice
        try {
            $connects = Start-As $alice $appStart @('ask', 'connect-again', $profilePath, $go, '150')
            $installer = Start-Process -FilePath (Get-Installer $NextVersion) -ArgumentList '/S', '/UPDATE' -PassThru
            $null = $installer.Handle
            Wait-SetupWaits $skip
            if ($isBefore) {
                $null = New-Item -ItemType File -Path $go
                for ($i = 0; $i -lt 300 -and !@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep -Milliseconds 100 }
            } else {
                # As soon as it is in the log.
                $watch = Start-ThreadJob {
                    for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 120; Start-Sleep -Milliseconds 2) {
                        if (@(Get-Content -LiteralPath $using:setupLog | Select-Object -Skip $using:skip) -like '*120, it does not know it*') { $null = New-Item -ItemType File -Path $using:go; return 'said' }
                    }
                }
            }
        } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
        if (!$isBefore) {
            $said = $watch | Wait-Job -Timeout 130 | Receive-Job
            $watch | Remove-Job -Force
            if ($said -ne 'said') { throw "The setup did not say that the service does not know the code. $(Get-SetupLogEnd)" }
        }
        if (!$installer.WaitForExit(300000)) { $installer.Kill($true); throw 'The installer did not end.' }
        $answers = (Wait-Output $connects 200) -replace '\s*\r?\n\s*', ', '
        # It connects once and then stops, so a connection that is lost is not there now.
        if ($answers -notmatch ': connected') { throw "It was never connected: $answers" }
        $null = Get-Tunnel
        $null = Wait-Logged $skip '120, it does not know it' 5
        $expected = if ($isBefore) { @(27) } else { 0, 27 }
        if ($installer.ExitCode -notin $expected) { throw "The update ended with $($installer.ExitCode). $(Get-SetupLogEnd)" }
        Assert-Installed $(if ($installer.ExitCode) { $published } else { $NextVersion })
        if (!$isBefore -and $installer.ExitCode) { $notShown.Add('a connect while the setup stops the service of the published beta: it came too early') }
        $null = Invoke-Client $alice @('disconnect')
        "the update ended with $($installer.ExitCode), and the one who connects heard: $answers"
    }
    Remove-Rest
}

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
