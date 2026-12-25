# The part "published" (installer-proof-silent.ps1): the first published beta itself, updated to this code. Its updater takes only what our real key has
# signed, which no proof has. So the installer is started here as its setup would do it, and installer-proof-published-updater.ps1 has the updater.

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
    Connect-Second $alice
    $null = Invoke-Client $alice @('disconnect')
    Assert-NothingInTheWay
    Invoke-Uninstaller
}
Remove-Rest

# The second one, as its service has the update installed.
Step 'the published beta 1.9.2-beta.1, updated to this code without a window' {
    $second = Join-Path $proofRoot 'PassTunnel-1.9.2-beta.1-Windows-x64.exe'
    Invoke-WebRequest 'https://github.com/PassTunnel/passtunnel/releases/download/v1.9.2-beta.1/PassTunnel-1.9.2-beta.1-Windows-x64.exe' -OutFile $second -TimeoutSec 180 -MaximumRetryCount 3 -RetryIntervalSec 5
    if ((Get-FileHash -LiteralPath $second).Hash -ne '582b90c08e08e54d704e3829cd08fe6cf50d632939657b732c6ad55a14d0645d') { throw 'The published installer has another hash.' }
    $code = Invoke-Program $second @('/S', "/USER=$($alice.Name)")
    if ($code -ne 0) { throw "The published installer ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed '1.9.2-beta.1'
    $code = Invoke-Program (Get-Installer $NextVersion) @('/S', '/UPDATE')
    if ($code -ne 0) { throw "The update ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $NextVersion
    Connect-User $alice
    $null = Invoke-Client $alice @('disconnect')
    Invoke-Uninstaller
}
Remove-Rest

# The service of the first one knows nothing of all this. So the setup keeps the log of the connection open while it stops the service, and nobody can begin one meanwhile.
# Without windows, as then nobody is asked, and with a command that hangs, so that the setup waits at a known place.
function Install-Published {
    $code = Invoke-Program $original @('/S', "/USER=$($alice.Name)")
    if ($code -ne 0) { throw "The published installer ended with $code. $(Get-SetupLogEnd)" }
}
Step 'what a crash of the published service has left is removed by the new one' {
    if (!(Test-Path -LiteralPath $installDir)) { Install-Published }
    # It has a route and a rule for names.
    $null = Assert-Reply (Invoke-Client $alice @('connect', $secondProfile)) 'connected' '10.81.0.2/24, *'
    $journal = Join-Path $installDir 'state\journal.json'
    $rules = 'HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig'
    $null = & "$system32\sc.exe" failure PassTunnel reset= 0 actions= ''
    $id = (Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId
    Stop-Process -Id $id -Force
    for ($i = 0; $i -lt 50 -and (Get-Process -Name openvpn, PassTunnel.Service -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 200 }
    if ((Get-Service PassTunnel).Status -ne 'Stopped') { throw 'The service is running again, so this shows nothing.' }
    $left = [IO.File]::ReadAllText($journal)
    if (!@(Get-ChildItem -LiteralPath $rules -ErrorAction SilentlyContinue | Where-Object PSChildName -like 'PassTunnel-*').Count) { throw 'No rule for names was left, so this shows nothing.' }
    "left behind: $($left.Length) characters, $($left -replace '\s+', ' ')"
    $code = Invoke-Program (Get-Installer $NextVersion) @('/UPDATE')
    if ($code -ne 0) { throw "The update ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $NextVersion
    if (Test-Path -LiteralPath $journal) { throw 'The journal is still there.' }
    if (@(Get-NetRoute -DestinationPrefix '10.99.0.0/24' -ErrorAction SilentlyContinue).Count) { throw 'The route is still there.' }
    Assert-NothingInTheWay
    Connect-User $alice
    Connect-Second $alice
    $null = Invoke-Client $alice @('disconnect')
    Assert-NothingInTheWay
    Invoke-Uninstaller
}
Remove-Rest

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
