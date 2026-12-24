# The part "silent-failures" (installer-proof-silent.ps1): a version that does not start, and an installation that somebody ends in the middle.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Publish-Update $BetaVersion
$seat = Open-Seat $alice 'alice'

# Until the last one is written down as ended, whatever its code.
function Wait-Failed([string]$Version) {
    for ($i = 0; $i -lt 120 -and ((Get-LastUpdate) -like '* - *' -or (Test-Path -LiteralPath $updateDir)); $i++) { Start-Sleep 1 }
    if ((Get-LastUpdate) -notmatch "^$([regex]::Escape($Version)) (?!0 |- )-?\d+ ") { throw "Written down: $(Get-LastUpdate). $(Get-SetupLogEnd)" }
    if (Test-Path -LiteralPath $updateDir) { throw "$updateDir is left." }
}
# By the program that waited for the installer, and by nobody else: none was started here.
function Assert-WentBack([int]$Skip, [string]$Version, [string]$To) {
    $null = Wait-Logged $Skip 'The last installation did not finish. Going back to the version before' 60
    Wait-Failed $Version
    if ($null -ne (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'The record still says "unfinished".' }
    Assert-Installed $To
}

# Nobody has moved the new files, so they are there until the next installer.
function Remove-New {
    if (Test-Path -LiteralPath "$installDir.new") { "left until the next installer: $installDir.new"; Remove-Item -LiteralPath "$installDir.new" -Recurse -Force }
}

# Has the beta installed, and ends the installer as soon as the new files are in the place of the old ones. With -AtStop already when it stops the service.
# With -All also the program that waits for it. With -Lock another installer seems to be at work from that moment on, until that is disposed. With -Hold a file of
# the new version is open from then on, in the same way.
function Invoke-CutOff([switch]$All, [switch]$AtStop, [switch]$Lock, [switch]$Hold, [string]$Version = $BetaVersion) {
    $shared = [hashtable]::Synchronized(@{ Lock = $null; File = $null })
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    $sent = Send-Seat $seat 'run' $appStart (@('ask', 'update') + (Get-Shared $Version) + '--background') 300
    $job = Start-ThreadJob {
        $folder, $all, $atStop, $shared = $using:installDir, $using:All, $using:AtStop, $using:shared
        for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 240; Start-Sleep -Milliseconds 5) {
            if ($atStop) { if (!(@(Get-Content -LiteralPath $using:setupLog | Select-Object -Skip $using:skip) -like '*Stopping the service*')) { continue } }
            elseif (!(Test-Path -LiteralPath "$folder.old") -or !(Test-Path -LiteralPath "$folder\PassTunnel.exe")) { continue }
            if ($using:Hold) { try { $shared.File = [IO.File]::Open("$folder\licenses\LICENSE.txt", 'Open', 'Read', 'ReadWrite') } catch { continue } }
            # The installer first: with it goes its lock.
            foreach ($name in 'installer', 'PassTunnel.Setup') {
                foreach ($process in Get-Process -Name $name -ErrorAction SilentlyContinue) {
                    $path = $process.Path
                    if (!$path -or (!$all -and $path -eq "$folder.update\PassTunnel.Setup.exe")) { continue }
                    try { $process.Kill(); $path } catch { "$path was not ended: $($_.Exception.Message)" }
                }
                for ($i = 0; $using:Lock -and !$shared.Lock -and $i -lt 1000; $i++) {
                    try { $shared.Lock = [IO.FileStream]::new("$folder.setup\lock", 'OpenOrCreate', 'Write', 'None', 1, 'DeleteOnClose') } catch { Start-Sleep -Milliseconds 1 }
                }
            }
            return
        }
    }
    $ended = @($job | Wait-Job -Timeout 300 | Receive-Job)
    $job | Remove-Job -Force
    $script:lock, $script:file = $shared.Lock, $shared.File
    if ("$ended" -notlike '*installer.exe*' -or "$ended" -like '*was not ended*') { throw "Ended: $($ended -join ', ')" }
    if ($Lock -and !$script:lock) { throw 'The lock of the installer was not free.' }
    # Without these, somebody is just going back.
    if ($All -or $Lock) {
        Start-Sleep 2
        if (!(Test-Path -LiteralPath "$installDir.old") -or $null -eq (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'It was ended too early or too late to show anything.' }
    }
    $null = Get-Said $sent
    "ended: $($ended -join ', ')"
}

Step 'a new version that does not start: the old one runs again, app included, and it is not tried again' {
    Initialize-App $seat
    $before = @(Get-Mine)
    Set-Releases (New-Release $BrokenVersion)
    Start-Watch $seat
    Start-App $seat '--background'
    Wait-Silent $BrokenVersion 30
    Assert-Installed $OldVersion
    Assert-InTray $seat
    if ((Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Updated) { throw 'It is written down as one that worked.' }
    if (($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
    $last = Get-LastUpdate
    # The app has it still, and looks every 5 seconds.
    Assert-Waits 'one that has failed' 240
    if ((Get-LastUpdate) -cne $last) { throw 'It was tried again.' }
    Assert-NothingSeen $seat 'an update that fails'
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
    Stop-AppOf $seat
}
Step 'the pause is there for everybody, and after a restart of the service too' {
    Assert-Said (Invoke-Ask $alice (@('update') + (Get-Shared $BetaVersion))) 'update_later'
    Stop-ServiceAndWait PassTunnel
    Start-Service PassTunnel
    Start-Sleep 3
    Assert-Said (Invoke-Ask $alice (@('update') + (Get-Shared $BetaVersion))) 'update_later'
    Start-App $seat '--background'
    Assert-Waits 'the app was started again'
    Stop-AppOf $seat
}
Step 'the installer is ended in the middle: the version before is back by itself, without another installer' {
    Set-LastUpdateBack
    Start-Watch $seat
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    Invoke-CutOff
    Assert-WentBack $skip $BetaVersion $OldVersion
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
    Assert-NothingSeen $seat 'an installer that was ended'
}
Step 'the installer is ended while it stops the service: the service comes back' {
    Set-LastUpdateBack
    Start-Watch $seat
    Invoke-CutOff -AtStop
    Wait-Failed $BetaVersion
    Remove-New
    Assert-Installed $OldVersion
    if ($null -ne (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'The record still says "unfinished".' }
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
    Assert-NothingSeen $seat 'an installer that was ended while it stopped the service'
}
Step 'another installer is at work when this one was ended: nothing is touched until that one is done' {
    Set-LastUpdateBack
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    Invoke-CutOff -Lock
    try {
        $state = (Get-Service PassTunnel).Status
        for ($i = 0; $i -lt 20; $i++) {
            Start-Sleep 1
            if ((Get-Service PassTunnel).Status -ne $state) { throw "The service was $state, and is $((Get-Service PassTunnel).Status)." }
            if (!(Test-Path -LiteralPath "$installDir.old") -or (Get-LastUpdate) -notlike "$BetaVersion - *") { throw "It went on beside the other installer: $(Get-SetupLogEnd)" }
        }
    } finally { $lock.Dispose() }
    Assert-WentBack $skip $BetaVersion $OldVersion
    "the service stayed $state meanwhile"
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
}
Step 'everything is ended in the middle, as when the power goes off: after the next start of Windows the app finishes it with the same version' {
    Set-LastUpdateBack
    Invoke-CutOff -All
    # What Windows does at its start: the service, and nothing else.
    if ((Get-Service PassTunnel).Status -ne 'Stopped') { Stop-ServiceAndWait PassTunnel }
    Start-Service PassTunnel
    Start-Sleep 3
    if ((Get-LastUpdate) -notlike "$BetaVersion - *") { throw "Written down: $(Get-LastUpdate)" }
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
    # The files are the new ones already, and the record says that they are not done. So the app takes the same version once more, by itself.
    Set-Releases (New-Release $BetaVersion)
    Start-Watch $seat
    Start-App $seat '--background'
    for ($i = 0; $i -lt 420 -and (Get-LastUpdate) -notmatch "^$([regex]::Escape($BetaVersion)) \d"; $i++) { Start-Sleep 1 }
    Wait-Update $BetaVersion 0
    Assert-ByService $BetaVersion
    Assert-InTray $seat
    Assert-NothingSeen $seat 'the app finishes an update that was cut off'
    if ($null -ne (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'The record still says "unfinished".' }
    Assert-Installed $BetaVersion
    Assert-Updated $BetaVersion
}
Step 'the installer is ended between the two renames, when there is no installed folder: the version before is back by itself, with the app' {
    Stop-AppOf $seat
    Set-Releases (New-Release $NewVersion)
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    # Between the two is only an instant. So a file in the new folder is open, and the setup tries the second one again and again, for 15 seconds.
    $job = Start-ThreadJob {
        $folder, $held = $using:installDir, $null
        try {
            for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 600; Start-Sleep -Milliseconds 20) {
                # The last one that the installer writes there.
                if (!$held) { try { $held = [IO.File]::Open("$folder.new\Uninstall.exe", 'Open', 'Read', 'ReadWrite') } catch { continue } }
                if (!(Test-Path -LiteralPath "$folder.old") -or (Test-Path -LiteralPath $folder)) { continue }
                $ended = foreach ($process in Get-Process -Name installer, PassTunnel.Setup -ErrorAction SilentlyContinue) {
                    $path = $process.Path
                    if (!$path -or $path -eq "$folder.update\PassTunnel.Setup.exe") { continue }
                    try { $process.Kill(); $path } catch { "$path was not ended: $($_.Exception.Message)" }
                }
                if (Test-Path -LiteralPath "$folder.new") { return $ended }
                return 'The new folder was gone.'
            }
        } finally { if ($held) { $held.Dispose() } }
    }
    Start-Watch $seat
    Start-App $seat '--background'
    $old = (Get-App $seat)[0].ProcessId
    try { $ended = @($job | Wait-Job -Timeout 630 | Receive-Job) } finally { $job | Remove-Job -Force }
    if ("$ended" -notlike '*installer.exe*' -or "$ended" -notlike '*PassTunnel.Setup.exe*' -or "$ended" -like '*was not ended*') { throw "Ended: $($ended -join ', '). $(Get-SetupLogEnd)" }
    Remove-New
    Assert-WentBack $skip $NewVersion $BetaVersion
    Assert-InTray $seat
    if ((Get-App $seat)[0].ProcessId -eq $old) { throw 'The app had not left, so this shows less than it says.' }
    Assert-NothingSeen $seat 'an installer that was ended between the renames'
    $id = Connect-Seat $seat
    Assert-Tunnel $seat $id
    Disconnect-Seat $seat
}
Step 'the installer is ended in the middle, and a file of the new version stays open: that version stays whole and runs, and the next installer goes back' {
    Stop-AppOf $seat
    Set-LastUpdateBack
    Publish-Update $NewVersion
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    $whole = { @(Get-ChildItem -LiteralPath $installDir -Recurse -File | Where-Object FullName -notlike "$installDir\state\*" | ForEach-Object FullName | Sort-Object) -join '|' }
    try {
        Invoke-CutOff -Hold -Version $NewVersion
        $before = & $whole
        $null = Wait-Logged $skip 'The last installation did not finish. Going back to the version before' 60
        Wait-Failed $NewVersion
        if ($null -eq (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'The record says that all is well.' }
        if (!(Test-Path -LiteralPath "$installDir.old\PassTunnel.exe")) { throw 'The version before is gone.' }
        if ((& $whole) -cne $before) { throw 'Files of the new version are gone.' }
        if ((Get-Item -LiteralPath $app).VersionInfo.FileVersion -ne "$NewVersion.0") { throw 'It is not the new version.' }
        # No installer is at work any more, so it connects.
        $id = Connect-Seat $seat
        Assert-Tunnel $seat $id
        Disconnect-Seat $seat
    } finally { if ($file) { $file.Dispose() } }
    $skip = @(Get-Content -LiteralPath $setupLog).Count
    Invoke-Installer $NewVersion 0
    $null = Wait-Logged $skip 'Going back to the version before' 1
    Assert-Installed $NewVersion
}
