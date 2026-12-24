# The part of run-installer-proof.ps1 for updates that the app and `passtunnel update` install (issue #430). It runs inside that script and uses its
# functions. The old version and the beta are test builds: they look for updates at update-server.ps1 and take a key that was made for this run alone.
# The new version is what a release would have, and knows neither.

$updateDir = "$installDir.update"
$mine = Join-Path $env:LOCALAPPDATA 'PassTunnel'
$download = Join-Path $mine 'update'
$serverDir = (New-Item -ItemType Directory -Force -Path (Join-Path $proofRoot 'update-server')).FullName
$requests = Join-Path $serverDir 'requests.log'
$otherKey = Join-Path $Installers 'other-key'
$tampered = Join-Path $serverDir 'tampered.exe'

function Get-Statement([string]$Version, [string]$Folder = $Installers) { Join-Path $Folder "PassTunnel-$Version-Windows-x64.update" }

# What the server says there is. First always a release for the Mac alone, the newest of all. What the app has seen before is forgotten.
function Set-Releases([object[]]$Releases) {
    Remove-Item -LiteralPath (Join-Path $mine 'updates.json') -ErrorAction SilentlyContinue
    $files = @{}
    $number = 100
    $list = @(@{ tag_name = 'v0.98.0'; draft = $false; prerelease = $false; assets = @(@{ id = 1; name = 'PassTunnel-0.98.0.dmg' }) })
    foreach ($release in $Releases) {
        $assets = foreach ($pair in @("PassTunnel-$($release.Version)-Windows-x64.exe", $release.Installer), @("PassTunnel-$($release.Version)-Windows-x64.update", $release.Statement)) {
            $files["$((++$number))"] = $pair[1]
            @{ id = $number; name = $pair[0] }
        }
        $list += @{ tag_name = "v$($release.Version)"; draft = $false; prerelease = $release.Version -like '*-*'; assets = @($assets) }
    }
    ConvertTo-Json -Depth 5 -InputObject $files | Set-Content -LiteralPath (Join-Path $serverDir 'files.json')
    ConvertTo-Json -Depth 5 -InputObject $list | Set-Content -LiteralPath (Join-Path $serverDir 'releases.json')
}
function New-Release([string]$Version, [string]$Installer = (Get-Installer $Version), [string]$Statement = (Get-Statement $Version)) {
    @{ Version = $Version; Installer = $Installer; Statement = $Statement }
}

# The user of this script, who is at the desktop. Without anybody to answer a question.
function Invoke-Update([string[]]$Words, [int]$Expected) {
    $info = [Diagnostics.ProcessStartInfo]::new("$installDir\bin\passtunnel.exe")
    foreach ($word in @('update') + $Words) { $info.ArgumentList.Add($word) }
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $process = [Diagnostics.Process]::Start($info)
    $process.StandardInput.Close()
    $said = Wait-Output $process 180
    if ($process.ExitCode -ne $Expected) { throw "passtunnel update $Words ended with $($process.ExitCode), expected ${Expected}: $said" }
    ConvertFrom-Json $said
}

# What the installed Setup gets from the app, which has put both files there for this user. The administrator's question is off on this computer.
function Invoke-Setup([string]$Installer, [string]$Statement, [string]$Chosen, [string]$Hash = (Get-FileHash -LiteralPath (Get-Installer $Chosen)).Hash.ToLowerInvariant(), [string[]]$More = @()) {
    $null = New-Item -ItemType Directory -Force -Path $download
    Copy-Item -LiteralPath $Installer -Destination (Join-Path $download 'installer.exe')
    if ($Statement) { Copy-Item -LiteralPath $Statement -Destination (Join-Path $download 'statement') }
    $code = Invoke-Program (Join-Path $installDir 'PassTunnel.Setup.exe') (@('update', $Chosen, $Hash) + $More)
    Remove-Item -LiteralPath $download -Recurse -Force
    $code
}

function Connect-Here {
    $line = & $client connect $profilePath | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
    Assert-Reply (ConvertFrom-Json $line) 'connected' '10.77.0.2/24, *'
}

function Invoke-Clicks([string[]]$Arguments) {
    & $appStart update @Arguments | ForEach-Object { Write-Evidence "  $_" }
    if ($LASTEXITCODE -ne 0) { throw "The clicks did not lead where they should ($LASTEXITCODE)." }
}

function Stop-App { Get-Process -Name PassTunnel -ErrorAction SilentlyContinue | Stop-Process -Force -PassThru | ForEach-Object { $null = $_.WaitForExit(10000) } }

function Get-LastUpdate { "$((Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').LastUpdate)" }

# After the command has ended: until the installer has, too.
function Wait-Update([string]$Version, [int]$Expected) {
    for ($i = 0; $i -lt 300; $i++) {
        $last = Get-LastUpdate
        if ($last -like "$Version *" -and $last -notlike "$Version - *" -and !(Test-Path -LiteralPath $updateDir)) { break }
        Start-Sleep 1
    }
    if ($last -notlike "$Version $Expected *") { throw "The last update is `"$last`", expected $Version with $Expected. $(Get-SetupLogEnd)" }
    if (Test-Path -LiteralPath $updateDir) { throw "$updateDir is left." }
    "written down: $last"
}

function Assert-NothingLeft {
    foreach ($left in $updateDir, $download) { if (Test-Path -LiteralPath $left) { throw "$left is left: $((Get-ChildItem -LiteralPath $left).Name)" } }
}

# The profiles, by their hashes, and what the user has chosen.
function Get-Mine {
    Get-ChildItem -LiteralPath (Join-Path $mine 'profiles') -Recurse -File | ForEach-Object { "$($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }
    Get-Content -LiteralPath (Join-Path $mine 'settings.json') -Raw -ErrorAction SilentlyContinue
}

if (Test-Path -LiteralPath $mine) { throw 'This user has the app already.' }
$bytes = [IO.File]::ReadAllBytes((Get-Installer $NewVersion))
# One bit, far from the beginning, and the same size.
$bytes[$bytes.Length - 100000] = $bytes[$bytes.Length - 100000] -bxor 1
[IO.File]::WriteAllBytes($tampered, $bytes)
Set-Releases @()
$server = Start-Process -FilePath (Get-Process -Id $PID).Path -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-NonInteractive', '-File', "`"$PSScriptRoot/update-server.ps1`"", '-Port', $UpdatePort, '-Folder', "`"$serverDir`"")
try {
    for ($i = 0; $i -lt 60; $i++) {
        try { $null = Invoke-WebRequest "http://127.0.0.1:$UpdatePort/repos/PassTunnel/passtunnel/releases?per_page=100&page=1" -TimeoutSec 5; break } catch { Start-Sleep 1 }
    }
    Remove-Item -LiteralPath $requests

    Step 'a stable version is not offered a beta, nor a release for the Mac alone' {
        Invoke-Installer $OldVersion 0 @("/USER=$env:USERNAME")
        Assert-Installed $OldVersion
        Set-Releases (New-Release $BetaVersion)
        $said = Invoke-Update @('--check', '--json') 0
        if ($said.status -cne 'up_to_date' -or $said.version -cne $OldVersion -or $said.new_version) { throw "It says $said." }
        Invoke-Clicks @("$installDir\PassTunnel.exe", $pictures, $BetaVersion, 'none')
        'neither by the command nor by the app'
    }
    Step 'what an administrator is asked for is checked again, whatever the app has said' {
        $service = (Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId
        $cases = @(
            @('one bit changed', $tampered, (Get-Statement $NewVersion), $NewVersion, 23),
            @('signed with another key', (Get-Installer $NewVersion), (Get-Statement $NewVersion $otherKey), $NewVersion, 23),
            @('another true installer', (Get-Installer $BetaVersion), (Get-Statement $NewVersion), $NewVersion, 23),
            @('another true installer with its own true statement', (Get-Installer $BetaVersion), (Get-Statement $BetaVersion), $NewVersion, 23),
            @('the version that is installed', (Get-Installer $OldVersion), (Get-Statement $OldVersion), $OldVersion, 20),
            @('no statement', (Get-Installer $NewVersion), $null, $NewVersion, 1))
        foreach ($case in $cases) {
            $code = Invoke-Setup $case[1] $case[2] $case[3]
            if ($code -ne $case[4]) { throw "$($case[0]): $code, expected $($case[4]). $(Get-SetupLogEnd)" }
            if (Test-Path -LiteralPath $updateDir) { throw "$($case[0]): $updateDir is left." }
            "$($case[0]): $code"
        }
        $code = Invoke-Program (Join-Path $installDir 'PassTunnel.Setup.exe') @('update')
        if ($code -ne 2) { throw "Without a version: $code." }
        # Left by one that was ended in the middle. Nobody has checked it, although it is a true one.
        $null = New-Item -ItemType Directory -Path $updateDir
        Copy-Item -LiteralPath (Get-Installer $NewVersion) -Destination (Join-Path $updateDir 'installer.exe')
        $code = Invoke-Program (Join-Path $installDir 'PassTunnel.Setup.exe') @('finish-update', $NewVersion, (Get-FileHash -LiteralPath (Get-Installer $NewVersion)).Hash.ToLowerInvariant())
        Remove-Item -LiteralPath $updateDir -Recurse -Force
        if ($code -ne 1) { throw "With an installer that was left: $code. $(Get-SetupLogEnd)" }
        "an installer that was left: $code"
        # A true one, but the program that has started the copy is gone: nobody would hear how it went.
        $null = New-Item -ItemType Directory -Force -Path $download, $updateDir
        Copy-Item -LiteralPath (Get-Installer $NewVersion) -Destination (Join-Path $download 'installer.exe')
        Copy-Item -LiteralPath (Get-Statement $NewVersion) -Destination (Join-Path $download 'statement')
        $words = "finish-update $NewVersion $((Get-FileHash -LiteralPath (Get-Installer $NewVersion)).Hash.ToLowerInvariant())"
        $code = Invoke-Program "$system32\cmd.exe" @('/d', '/s', '/c', "`"`"$installDir\PassTunnel.Setup.exe`" $words <nul`"")
        $wasChecked = Test-Path -LiteralPath (Join-Path $updateDir 'installer.exe')
        Remove-Item -LiteralPath $download, $updateDir -Recurse -Force
        if ($code -ne 1 -or !$wasChecked) { throw "Without the program that has started it: $code, checked: $wasChecked. $(Get-SetupLogEnd)" }
        "without the program that has started it: $code"
        # Nobody would see whom it lets connect.
        $code = Invoke-Program (Get-Installer $NewVersion) @('/S', '/UPDATE', "/USER=$($alice.Name)")
        if ($code -ne 2) { throw "/UPDATE with /USER=: $code. $(Get-SetupLogEnd)" }
        if (@(Get-LocalGroupMember -Name $groupName).Name -match "\\$($alice.Name)$") { throw 'A user got into the group whom nobody has seen.' }
        "/UPDATE with /USER=: $code"
        if ((Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId -ne $service) { throw 'The service was stopped.' }
        if (Get-LastUpdate) { throw "An update was written down: $(Get-LastUpdate)" }
        Assert-Installed $OldVersion
    }
    Step 'a download that is not the update is refused by the app and by the command' {
        Set-Releases (New-Release $NewVersion $tampered)
        Invoke-Clicks @("$installDir\PassTunnel.exe", $pictures, $NewVersion, 'refused')
        Assert-NothingLeft
        foreach ($release in (New-Release $NewVersion $tampered), (New-Release $NewVersion -Statement (Get-Statement $NewVersion $otherKey)), (New-Release $NewVersion (Get-Installer $BetaVersion) (Get-Statement $BetaVersion))) {
            Set-Releases $release
            $said = Invoke-Update @('--yes', '--json') 9
            if ($said.error.code -cne 'update_failed' -or $said.error.message -notlike '*https://github.com/PassTunnel/passtunnel/releases*') { throw "It says $($said.error)." }
            Assert-NothingLeft
        }
        if (Get-LastUpdate) { throw "An update was written down: $(Get-LastUpdate)" }
        Assert-Installed $OldVersion
    }
    Step 'one click in the app: from a stable version to a beta, for somebody who wants betas' {
        Set-Releases (New-Release $BetaVersion)
        $before = @(Get-Mine | Where-Object { $_ -notlike '{*' })
        Invoke-Clicks @("$installDir\PassTunnel.exe", $pictures, $BetaVersion, 'betas')
        Wait-Update $BetaVersion 0
        Assert-Installed $BetaVersion
        if (!$before.Count -or ($before -join '|') -cne (@(Get-Mine | Where-Object { $_ -notlike '{*' }) -join '|')) { throw 'The profiles have changed.' }
        if ((Get-Content -LiteralPath (Join-Path $mine 'settings.json') -Raw) -notmatch '"Betas":true') { throw 'The choice of betas is gone.' }
        if (Test-Path -LiteralPath $download) { throw "$download is left." }
        $said = Invoke-Update @('--check', '--json') 0
        if ($said.last_update.status -cne 'installed' -or $said.last_update.version -cne $BetaVersion) { throw "It says $($said.last_update)." }
        'the profiles and the choice are as before'
    }
    Stop-App
    Step 'the setup sees a connection that is only being prepared' {
        $said, $reply = (Join-Path $proofRoot 'update-hold.txt'), (Join-Path $proofRoot 'update-connect.txt')
        # The service tries for some seconds to get the adapter, and has not started OpenVPN yet.
        $holder = Start-Process -FilePath $client -ArgumentList 'adapter', 'PassTunnel', 'hold' -PassThru -RedirectStandardOutput $said
        try {
            for ($i = 0; $i -lt 50 -and !(Get-Content -LiteralPath $said -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 200 }
            if ((Get-Content -LiteralPath $said) -ne 'held') { throw "The adapter is not held: $(Get-Content -LiteralPath $said)" }
            $connect = Start-Process -FilePath $client -ArgumentList 'connect', "`"$profilePath`"" -PassThru -RedirectStandardOutput $reply
            Start-Sleep 1
            # There are no files for it, so it says 23 when it sees nothing.
            $code = Invoke-Program (Join-Path $installDir 'PassTunnel.Setup.exe') @('install', $NewVersion, '--update')
            $isEarly = !$connect.HasExited -and !@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count
            if (!$connect.WaitForExit(60000)) { $connect.Kill($true); throw 'The connect did not end.' }
        } finally { if (!$holder.HasExited) { $holder.Kill($true); $holder.WaitForExit() } }
        Assert-Reply (Get-Content -LiteralPath $reply | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1 | ConvertFrom-Json) 'adapter_in_use'
        if (!$isEarly) { throw "The setup ended with $code, but too late to show anything." }
        if ($code -ne 27) { throw "The setup ended with $code. $(Get-SetupLogEnd)" }
        # And no longer afterwards.
        $code = Invoke-Program (Join-Path $installDir 'PassTunnel.Setup.exe') @('install', $NewVersion, '--update')
        if ($code -ne 23) { throw "Without a connection it ended with $code. $(Get-SetupLogEnd)" }
        Assert-Installed $BetaVersion
    }
    Step 'another program with the name of the setup is not an update' {
        $before = Get-LastUpdate
        # Even the end of its path is the same.
        $decoy = Join-Path $proofRoot 'Program Files\PassTunnel.update\PassTunnel.Setup.exe'
        $null = New-Item -ItemType Directory -Force -Path (Split-Path $decoy)
        Copy-Item -LiteralPath "$system32\cmd.exe" -Destination $decoy
        $process = Start-Process -FilePath $decoy -ArgumentList '/d', '/c', "$system32\ping.exe -n 600 127.0.0.1 >nul" -PassThru -WindowStyle Hidden
        try {
            # As if the power had gone off during an update.
            Set-ItemProperty 'HKLM:\SOFTWARE\PassTunnel' LastUpdate "0.98.9 - $([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))"
            $said = Invoke-Update @('--check', '--json') 0
            if ($process.HasExited) { throw 'The other program has ended.' }
            if ($said.last_update.status -cne 'failed' -or $said.last_update.version -cne '0.98.9') { throw "It says $($said.last_update)." }
        } finally {
            if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
            Set-ItemProperty 'HKLM:\SOFTWARE\PassTunnel' LastUpdate $before
        }
        "$($said.last_update)"
    }
    Step 'a way back that does not work is said, and the next installer finishes it' {
        # As soon as the new files are in place, something has one of them open, so that the folder cannot be moved away.
        $held = [hashtable]::Synchronized(@{})
        $job = Start-ThreadJob {
            $held, $folder = $using:held, $using:installDir
            for ($clock = [Diagnostics.Stopwatch]::StartNew(); !$held.File -and $clock.Elapsed.TotalSeconds -lt 240; Start-Sleep -Milliseconds 5) {
                if (Test-Path -LiteralPath "$folder.old") { try { $held.File = [IO.File]::OpenRead("$folder\PassTunnel.Setup.exe") } catch { } }
            }
        }
        try {
            Invoke-Installer $BrokenVersion 31
            if (!$held.File) { throw 'No file was held.' }
            $record = Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel'
            if ($null -eq $record.Unfinished) { throw 'The record says that all is well.' }
            if (!(Test-Path -LiteralPath "$installDir.old\PassTunnel.exe")) { throw 'The version before is gone.' }
        } finally {
            $null = $job | Wait-Job -Timeout 5
            $job | Remove-Job -Force
            if ($held.File) { $held.File.Dispose() }
        }
        # As if the power had gone off while the end of a good installation was written down: the number is there, and the word "unfinished" still too.
        Set-ItemProperty 'HKLM:\SOFTWARE\PassTunnel' Version $BrokenVersion
        # One that is refused still goes back first.
        Invoke-Installer $OldVersion 20
        if ($null -ne (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'The record still says "unfinished".' }
        Assert-Installed $BetaVersion
    }
    Step 'an update that fails leaves the version that was there, and the command tells it afterwards' {
        Set-Releases (New-Release $BrokenVersion)
        $said = Invoke-Update @('--json') 10
        if ($said.status -cne 'installing' -or $said.new_version -cne $BrokenVersion) { throw "It says $said." }
        # The installer's message is open now, or in a moment. Until somebody has read it, nobody says that the update has failed.
        for ($i = 0; $i -lt 120 -and (Get-SetupLogEnd) -notlike '*could not be installed*'; $i++) { Start-Sleep 1 }
        Start-Sleep 2
        $said = Invoke-Update @('--check', '--json') 8
        if ($said.last_update.status -cne 'installing' -or (Get-LastUpdate) -notlike "$BrokenVersion - *") { throw "With the message open it says $($said.last_update), written down: $(Get-LastUpdate)." }
        Invoke-Clicks @($pictures, 'message')
        Wait-Update $BrokenVersion 30
        Assert-Installed $BetaVersion
        $said = Invoke-Update @('--check', '--json') 8
        if ($said.last_update.status -cne 'failed' -or $said.last_update.exit_code -ne 30) { throw "It says $($said.last_update)." }
        Connect-Here
    }
    Step 'the command asks before it ends a connection, and changes nothing without an answer' {
        Set-Releases (New-Release $NewVersion)
        $said = Invoke-Update @('--check', '--json') 8
        if ($said.new_version -cne $NewVersion -or $said.ends_connections -ne $true) { throw "It says $said." }
        $said = Invoke-Update @('--json') 4
        if ($said.error.code -cne 'input_required') { throw "It says $($said.error)." }
        # As if it had come up while Windows asked: the installer stops by itself.
        $openvpn = (Get-Process -Name openvpn).Id
        $code = Invoke-Setup (Get-Installer $NewVersion) (Get-Statement $NewVersion) $NewVersion
        if ($code -ne 0) { throw "The installer did not start: $code. $(Get-SetupLogEnd)" }
        Invoke-Clicks @($pictures, 'message', 'connection')
        Wait-Update $NewVersion 27
        if ((Get-Process -Name openvpn -ErrorAction SilentlyContinue).Id -ne $openvpn) { throw 'The connection has ended.' }
        Assert-NothingLeft
        Assert-Installed $BetaVersion
    }
    Step 'it says that another user is connected, and no more' {
        & $client disconnect | Out-Null
        for ($i = 0; $i -lt 30 -and @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
        $said = Invoke-Update @('--check', '--json') 8
        if ($said.ends_connections -ne $false) { throw "Without a connection it says $said." }
        Add-LocalGroupMember -Name $groupName -Member $alice.Name
        Connect-User $alice
        $said = Invoke-Update @('--json') 4
        if ($said.error.code -cne 'input_required' -or $said.error.message -notlike 'Another user of this PC is connected.*' -or $said.error.message -like "*$($alice.Name)*") { throw "It says $($said.error)." }
        $null = Invoke-Client $alice @('disconnect')
        Remove-LocalGroupMember -Name $groupName -Member $alice.Name
        Assert-NothingLeft
        Assert-Installed $BetaVersion
        Connect-Here
    }
    Step 'the command updates while connected, and another user can change nothing meanwhile' {
        $before = @(Get-Mine)
        $attacker = Start-Script $alice 'attack.ps1' @($installDir, $setupLog)
        Start-Sleep 3
        $said = Invoke-Update @('--yes', '--json') 10
        if ($said.status -cne 'installing' -or $said.new_version -cne $NewVersion -or $said.version -cne $BetaVersion -or $said.ends_connections -ne $true) { throw "It says $said." }
        Wait-Update $NewVersion 0
        $null = New-Item -ItemType File -Path $stop
        $result = Wait-Output $attacker | ConvertFrom-Json
        if ($result.works -ne 7) { throw "In her own folder she could do $($result.works) of 7 things." }
        if (@($result.done).Count) { throw "She could: $($result.done -join ', ')" }
        if ($updateDir -notin $result.seen) { throw "She was never in $updateDir." }
        Assert-Installed $NewVersion
        if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN still runs.' }
        if (@(Get-Process -Name PassTunnel -ErrorAction SilentlyContinue).Count) { throw 'An app that was closed was opened.' }
        if (($before -join '|') -cne (@(Get-Mine) -join '|')) { throw 'The profiles or the settings have changed.' }
        Assert-NothingLeft
        "nothing written, renamed or deleted in $($result.seen -join ', ')"
    }
    Step 'the version for everybody does not take what the test builds take' {
        $code = Invoke-Setup (Get-Installer $BrokenVersion) (Get-Statement $BrokenVersion) $BrokenVersion
        # 23: signed with another key. 1 would mean that this build has none, and could never be updated.
        if ($code -ne 23) { throw "It ended with $code. $(Get-SetupLogEnd)" }
        Assert-Installed $NewVersion
        Get-SetupLogEnd
    }
    Step 'the requests say nothing about the user or the version' {
        $lines = @(Get-Content -LiteralPath $requests)
        if ($lines.Count -lt 10) { throw "There are only $($lines.Count)." }
        foreach ($line in $lines) {
            if ($line -cnotmatch '^GET (/repos/PassTunnel/passtunnel/releases(\?per_page=100&page=1|/assets/[0-9]+)|/files/[0-9]+) \| ') { throw "Not expected: $line" }
            foreach ($header in ($line -split ' \| ' | Select-Object -Skip 1)) {
                if ($header -cnotmatch "^(Host: 127\.0\.0\.1:$UpdatePort|User-Agent: PassTunnel|Accept: application/(vnd\.github\+json|octet-stream)|Connection: Keep-Alive)$") { throw "Not expected: $header" }
            }
        }
        "$($lines.Count) requests"
    }
    Step 'the uninstaller leaves nothing of the updates' {
        Invoke-Uninstaller
        Assert-NoTraceOfUs
        Assert-Same $clean { Get-MachineState }
    }
} finally {
    Stop-App
    if (!$server.HasExited) { $server.Kill() }
    if (Test-Path -LiteralPath $requests) { Copy-Item -LiteralPath $requests -Destination (Join-Path $results 'update-requests.log') }
}
Remove-Rest
if (Test-Path -LiteralPath $mine) { Remove-Item -LiteralPath $mine -Recurse -Force }
