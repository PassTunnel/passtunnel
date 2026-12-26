# The parts of run-installer-proof.ps1 for updates that install themselves (issue #449, docs/WINDOWS_INSTALLER.md, "By itself"). It runs inside that script
# and uses its functions. Each part has a runner of its own, because the app waits for minutes:
#   silent               with nothing to see, and an app that is closed stays closed. installer-proof-silent-quiet.ps1
#   silent-waits         an open window, a minimized one, a dialog, the setting. installer-proof-silent-waits.ps1
#   silent-connections   a connection, another user, and who connects in the last moment. installer-proof-silent-connections.ps1
#   silent-refused       what the service does not take. installer-proof-silent-refused.ps1
#   silent-failures      a version that does not start, and one that is cut off in the middle. installer-proof-silent-failures.ps1
#   silent-obstacles     the setting turned off in the last moment, a file that somebody keeps open, a service that dies before the setup is done. installer-proof-silent-obstacles.ps1
#   silent-click         the button and the command, without a question of Windows. installer-proof-silent-click.ps1
#   command              no update: the installed `passtunnel` connects (issue #466). installer-proof-command.ps1
#   published            from the first published beta, by its installer. installer-proof-published.ps1
#   published-updater    from the same source as a test build, by its own updater, which is the older one. installer-proof-published-updater.ps1

$file = @{ silent = 'silent-quiet'; published = 'published'; 'published-updater' = 'published-updater' }[$Part] ?? $Part
$app = Join-Path $installDir 'PassTunnel.exe'
$staged = Join-Path $installDir 'state\update'
# Of the one whose app it is. For the administrator of the runner in the part "published-updater" alone.
$mine = if ($Part -eq 'published-updater') { Join-Path $env:LOCALAPPDATA 'PassTunnel' } else { Join-Path (Split-Path $env:PUBLIC) "$($alice.Name)\AppData\Local\PassTunnel" }
$download = Join-Path $mine 'update'
# The app waits until all has held for two minutes, and looks every 5 seconds.
$longerThanQuiet = 160
. "$PSScriptRoot/installer-proof-server.ps1"
. "$PSScriptRoot/installer-proof-seat.ps1"

# What the clients of the users send. They cannot read where the runner has the installers.
function Publish-Update([string]$Version) {
    Copy-Item -LiteralPath (Get-Installer $Version), (Get-Statement $Version) -Destination $shareDir
}
function Get-Shared([string]$Version) { (Join-Path $shareDir "PassTunnel-$Version-Windows-x64.update"), (Join-Path $shareDir "PassTunnel-$Version-Windows-x64.exe") }

# Of the installed app in that Windows session.
function Get-App($Seat) { @(Get-CimInstance Win32_Process -Filter "Name='PassTunnel.exe' AND SessionId=$($Seat.Session)" | Where-Object ExecutablePath -eq $app) }
function Start-App($Seat, [string[]]$Words = @()) {
    $null = Invoke-Seat $Seat 'start' $app $Words
    for ($i = 0; $i -lt 60; $i++) {
        # The second would only tell the first one.
        if (@(Get-App $Seat).Count -eq 1) { if (!$Words) { Invoke-Window $Seat 'wait' }; return }
        Start-Sleep 1
    }
    throw 'The app did not start.'
}
function Stop-AppOf($Seat) {
    foreach ($one in Get-App $Seat) {
        $process = Get-Process -Id $one.ProcessId -ErrorAction SilentlyContinue
        if ($process) { $process.Kill(); if (!$process.WaitForExit(10000)) { throw 'The app does not end.' } }
    }
}
function Get-Sid($User) { [Security.Principal.NTAccount]::new($env:COMPUTERNAME, $(if ($User) { $User.Name } else { $env:USERNAME })).Translate([Security.Principal.SecurityIdentifier]).Value }

# The icon alone, with the rights of the user whose screen it is.
function Assert-InTray($Seat) {
    for ($i = 0; $i -lt 60; $i++) {
        $found = @(Get-App $Seat)
        if ($found.Count -eq 1) {
            $tray = Invoke-Seat $Seat 'tray'
            if ($tray.said -ceq 'icon') { break }
        }
        Start-Sleep 1
    }
    if ($found.Count -ne 1) { throw "The app runs $($found.Count) times in the session of $($Seat.Name)." }
    if ($tray.said -cne 'icon') { throw 'There is no icon in the notification area.' }
    if (@($tray.seen).Count) { throw "The app shows a window: $($tray.seen -join ', ')" }
    if ($found[0].CommandLine -notmatch '--background\s*$') { throw "The app was started as $($found[0].CommandLine)." }
    $owner = (Invoke-CimMethod -InputObject $found[0] -MethodName GetOwnerSid).Sid
    if ($owner -ne (Get-Sid $Seat.User)) { throw "The app runs as $owner." }
    'the app is an icon in the notification area'
}

# Complete, as the app keeps it. The look is a minute after the start.
function Wait-Download([string]$Version) {
    $size = (Get-Item -LiteralPath (Get-Installer $Version)).Length
    for ($i = 0; $i -lt 300; $i++) {
        $there = Get-Item -LiteralPath (Join-Path $download 'installer.exe') -ErrorAction SilentlyContinue
        if ($there -and $there.Length -eq $size -and (Test-Path -LiteralPath (Join-Path $download 'statement'))) { return "downloaded after $i s" }
        Start-Sleep 1
    }
    throw "The app has not downloaded $Version in 5 minutes."
}
# Of whole installers.
function Get-DownloadCount([string]$Version) {
    $number = (Get-Content -LiteralPath (Join-Path $serverDir 'files.json') -Raw | ConvertFrom-Json -AsHashtable).GetEnumerator() | Where-Object Value -eq (Get-Installer $Version) | Select-Object -First 1
    @(Get-Content -LiteralPath $requests | Where-Object { $_.StartsWith("GET /files/$($number.Key) ") }).Count
}

function Get-ServiceId { (Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId }

# Nothing happens for longer than the app waits when nothing is in the way.
function Assert-Waits([string]$Why, [int]$Seconds = $longerThanQuiet) {
    $service, $last, $running = (Get-ServiceId), (Get-LastUpdate), (@(Get-CimInstance Win32_Process -Filter "Name='PassTunnel.exe'").ProcessId | Sort-Object)
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt $Seconds; Start-Sleep 5) {
        if ((Get-LastUpdate) -cne $last) { throw "${Why}, and an update began after $($clock.Elapsed.TotalSeconds.ToString('0')) s: $(Get-LastUpdate)" }
        if (Test-Path -LiteralPath $updateDir) { throw "${Why}, and $updateDir is there." }
    }
    if ((Get-ServiceId) -ne $service) { throw "${Why}, and the service was started again." }
    if ("$(@(Get-CimInstance Win32_Process -Filter "Name='PassTunnel.exe'").ProcessId | Sort-Object)" -ne "$running") { throw "${Why}, and the app has ended or was started again." }
    "${Why}: nothing for $Seconds s"
}

# Until the app has begun by itself and it is over.
function Wait-Silent([string]$Version, [int]$Expected, [int]$Seconds = 420) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ((Get-LastUpdate) -notlike "$Version *") {
        if ($clock.Elapsed.TotalSeconds -gt $Seconds) { throw "No update to $Version began in $Seconds s. In the folder of the app: $((Get-ChildItem -LiteralPath $mine -Recurse -File -ErrorAction SilentlyContinue).Name -join ', ')" }
        Start-Sleep 1
    }
    "began after $($clock.Elapsed.TotalSeconds.ToString('0')) s"
    Wait-Update $Version $Expected
    Assert-ByService $Version
}

# "VERSION TIME" of the last one that worked, from this run.
function Assert-Updated([string]$Version) {
    $done, $last = "$((Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Updated)", (Get-LastUpdate)
    if ($done -cnotmatch "^$([regex]::Escape($Version)) (\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ)$") { throw "Written down as the last one that worked: `"$done`"." }
    if ($last -cne "$Version 0 $($Matches[1])") { throw "Written down: `"$last`", and as the last one that worked `"$done`"." }
    "Updated: $done"
}

# As a program of the user that is not our app.
function Invoke-Ask($User, [string[]]$Words, [int]$Seconds = 240) { Wait-Output (Start-As $User $appStart (@('ask') + $Words)) $Seconds }
function Assert-Said([string]$Said, [string[]]$Expected) {
    if (!@($Expected | Where-Object { $Said -clike $_ }).Count) { throw "It says `"$Said`", expected $($Expected -join ' or ')." }
    $Said
}

# The very connection from before, and it still carries something.
function Get-Tunnel {
    $found = @(Get-Process -Name openvpn -ErrorAction SilentlyContinue)
    if ($found.Count -ne 1) { throw "There are $($found.Count) connections." }
    $found[0].Id
}
function Assert-Tunnel($Seat, [int]$Id) {
    if ((Get-Tunnel) -ne $Id) { throw 'It is another connection than before.' }
    for ($i = 1; $i -le 10; $i++) {
        $reply = Get-Said (Send-Seat $Seat 'run' "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', 'http://10.77.0.1:18080/') 20)
        if ($reply.said -ceq "token=$token;source=10.77.0.2") { return 'the same connection still works' }
        Start-Sleep 1
    }
    throw 'The connection carries nothing any more.'
}
function Connect-Seat($Seat) {
    $said = (Get-Said (Send-Seat $Seat 'run' $appStart @('ask', 'connect', $profilePath, 'proof') 90)).said
    if ("$said" -notlike '{*') { throw "The client of $($Seat.Name) says: $said" }
    $null = Assert-Reply (ConvertFrom-Json $said) 'connected' '10.77.0.2/24, *'
    $id = Get-Tunnel
    $null = Assert-Tunnel $Seat $id
    $id
}
function Disconnect-Seat($Seat) {
    $null = Invoke-SeatClient $Seat @('disconnect')
    for ($i = 0; $i -lt 30 -and @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'The connection does not end.' }
}

# Of the setup: from here on it waits for `passtunnel` to end, and then stops the service.
function Wait-SetupWaits([int]$Skip) {
    for ($i = 0; $i -lt 900; $i++) {
        if (@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $Skip) -like '*Waiting until PassTunnel is closed*') { return }
        Start-Sleep -Milliseconds 100
    }
    throw "The setup did not get that far. $(Get-SetupLogEnd)"
}

# Of the setup, which runs on its own.
function Wait-Logged([int]$Skip, [string]$Words, [int]$Seconds) {
    for ($i = 0; $i -lt $Seconds; $i++) {
        $line = @(Get-Content -LiteralPath $setupLog | Select-Object -Skip $Skip) -like "*$Words*" | Select-Object -Last 1
        if ($line) { return $line }
        Start-Sleep 1
    }
    throw "The setup does not say `"$Words`" in $Seconds s. $(Get-SetupLogEnd)"
}

# As if an hour had passed since the last one, for the service.
function Set-LastUpdateBack {
    $version, $code, $null = (Get-LastUpdate).Split(' ')
    Set-ItemProperty 'HKLM:\SOFTWARE\PassTunnel' LastUpdate "$version $code $([DateTime]::UtcNow.AddMinutes(-61).ToString('yyyy-MM-ddTHH:mm:ssZ'))"
}

Add-Type -Namespace PassTunnelProof -Name Pause -MemberDefinition @'
[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(System.IntPtr process);
[DllImport("ntdll.dll")] public static extern int NtResumeProcess(System.IntPtr process);
'@
function Suspend-Program($Process) { if ([PassTunnelProof.Pause]::NtSuspendProcess($Process.Handle)) { throw "$($Process.Name) could not be held." } }
function Resume-Program($Process) { if ($Process -and !$Process.HasExited) { $null = [PassTunnelProof.Pause]::NtResumeProcess($Process.Handle) } }

# Before anything is installed. The addresses that Windows gives itself come and go.
$network = @(Get-NetworkState | Where-Object { $_ -notmatch ' 169\.254\.' })
# Without a connection nothing of one may be left, or it would take the network from this computer: routes, servers for names, rules for names, filters.
function Assert-NothingInTheWay {
    $ours = @(Get-NetAdapter -IncludeHidden | Where-Object Name -like 'PassTunnel*').ifIndex -join '|'
    if ($ours) { $ours = "($ours)" }
    # What Windows gives every adapter.
    $except = if ($ours) { "^dns $ours |^(address|route) $ours (fe80|ff00::/8|224\.0\.0\.0/4|255\.255\.255\.255/32)| 169\.254\." } else { ' 169\.254\.' }
    $null = Assert-Same $network { Get-NetworkState } 60 $except
    $servers = @(Get-NetworkState) -match "^dns $ours \S+ (?!fec0)\S"
    if ($ours -and $servers) { throw "The adapter still has servers for names: $servers" }
    $rules = @(foreach ($place in 'SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig', 'SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig') { Get-ChildItem -LiteralPath "HKLM:\$place" -ErrorAction SilentlyContinue })
    if ($rules) { throw "Rules for names are left: $($rules.Name)" }
    $filters = Join-Path $proofRoot 'filters.xml'
    # A process that was killed can take a moment to be gone.
    for ($i = 0; $i -lt 10; $i++) {
        $null = & "$system32\netsh.exe" wfp show filters "file=$filters"
        if ($LASTEXITCODE -ne 0) { throw "netsh ended with $LASTEXITCODE." }
        $count = @(Select-String -LiteralPath $filters -SimpleMatch '<name>PassTunnel</name>').Count
        Remove-Item -LiteralPath $filters
        if (!$count) { return 'the network is as before, without a filter' }
        Start-Sleep 1
    }
    throw "$count filters of PassTunnel are left."
}

# The setup waits for a command that hangs. Meanwhile somebody's connection comes up, or is just being made, or is just ending, and only then the setup wants to
# stop the service. It must end with 27 and leave all as it is. $Begin starts it, and $End waits for it.
function Assert-Holds([string]$Moment, $User, [scriptblock]$Begin, [scriptblock]$End) {
    $skip, $service, $last, $held = @(Get-Content -LiteralPath $setupLog).Count, (Get-ServiceId), $null, $null
    $hanging = Start-HangingCommand $alice
    try {
        try {
            $sent = & $Begin
            Wait-SetupWaits $skip
            if ($Moment -eq 'being made') {
                # Nobody answers there.
                $slow = Join-Path $shareDir 'slow.ovpn'
                [IO.File]::WriteAllText($slow, [IO.File]::ReadAllText($profilePath).Replace(' 11940', ' 11949'))
                $last = Start-As $User $client @('connect', $slow)
                for ($i = 0; $i -lt 100 -and !@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep -Milliseconds 100 }
            } else {
                $null = Assert-Reply (Invoke-Client $User @('connect', $profilePath)) 'connected' '10.77.0.2/24, *'
            }
            $tunnel = Get-Tunnel
            if ($Moment -eq 'ending') {
                # The service waits 10 seconds for it.
                $held = Get-Process -Id $tunnel
                Suspend-Program $held
                $last = Start-As $User $client @('disconnect')
                Start-Sleep 1
            }
        } finally { if (!$hanging.HasExited) { $hanging.Kill() } }
        $null = Wait-Logged $skip 'Somebody is connected or just connecting, so the service goes on' 8
        if ($Moment -ne 'ending' -and (Get-Tunnel) -ne $tunnel) { throw 'The connection has ended.' }
    } finally { Resume-Program $held }
    $null = & $End $sent
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
    if ($Moment -eq 'up') {
        if ((Get-Tunnel) -ne $tunnel) { throw 'It is another connection than before.' }
        $body = Wait-Output (Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '20', '--retry', '5', '--retry-all-errors', '--silent', 'http://10.77.0.1:18080/'))
        if ($body -cne "token=$token;source=10.77.0.2") { throw 'The connection carries nothing any more.' }
    }
    if ($Moment -ne 'ending') { $null = Invoke-Client $User @('disconnect') }
    $said = if ($last) { Wait-Output $last 120 }
    if ($Moment -eq 'ending' -and "$said" -notmatch 'disconnected') { throw "Whoever disconnects hears: $said" }
    for ($i = 0; $i -lt 30 -and @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'The connection does not end.' }
    # Whoever comes next connects as usual.
    Connect-User $User
    $null = Invoke-Client $User @('disconnect')
    $null = Assert-NothingInTheWay
    "a connection that is ${Moment}: 27, and the service was not stopped"
}

# Has Windows ask an administrator, so that it is known what the watch would have seen. Nobody answers.
function Show-Question($Seat) {
    Start-Watch $Seat
    $sent = Send-Seat $Seat 'elevate' "$system32\cmd.exe" @() 150
    Close-Question 30
    $reply = Get-Said $sent
    $seen = @(Stop-Watch $Seat 'a question of Windows, on purpose' | Where-Object program -eq 'consent')
    if ($reply.code -eq 0) { throw 'Windows has given a standard user the rights of an administrator.' }
    if ($seen.Count) { return "the watch sees a question of Windows" }
    $rules = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
    $notShown.Add('that the watch would see a question of Windows')
    "NOT SHOWN: Windows asks nothing here (error $($reply.code), EnableLUA $($rules.EnableLUA), for users $($rules.ConsentPromptBehaviorUser), for administrators $($rules.ConsentPromptBehaviorAdmin))"
}
# Ends the question as "No" does.
function Close-Question([int]$Seconds) {
    for ($i = 0; $i -lt $Seconds * 5; $i++) {
        $question = @(Get-Process -Name consent -ErrorAction SilentlyContinue)
        if ($question.Count) {
            Start-Sleep 1
            $question | Stop-Process -Force -ErrorAction SilentlyContinue
            return
        }
        Start-Sleep -Milliseconds 200
    }
}

# With a profile, a choice that is not the usual one, and only the icon.
# Whoever has a beta gets betas without the choice, so there the unusual one is "off".
function Initialize-App($Seat, [string[]]$Choices = @('Get beta versions'), [string]$State = 'on') {
    Set-Releases @()
    $null = Invoke-Seat $Seat 'run' $appStart @('store', $app, $Seat.Folder)
    Start-App $Seat
    foreach ($choice in $Choices) { Invoke-Window $Seat 'switch', $choice, $State }
    Invoke-Window $Seat 'close'
    Stop-AppOf $Seat
}

$rules = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
Write-Evidence "The question for an administrator: EnableLUA $($rules.EnableLUA), for users $($rules.ConsentPromptBehaviorUser), for administrators $($rules.ConsentPromptBehaviorAdmin)"
# It is for the first part, and would be a second program of the same user.
if (!$early.HasExited) { $early.Kill($true) }
try {
    Start-UpdateServer
    . "$PSScriptRoot/installer-proof-$file.ps1"
} finally {
    foreach ($name in 'updates.json', 'attempts.json') {
        $left = Join-Path $mine $name
        if (Test-Path -LiteralPath $left) { Copy-Item -LiteralPath $left -Destination (Join-Path $results $name) }
    }
    foreach ($seat in $seats) {
        if ($problems.Count) { try { $null = Invoke-Seat $seat 'run' $appStart @('window', 'picture', (Join-Path $seat.Folder 'last.png')); Copy-Item -LiteralPath (Join-Path $seat.Folder 'last.png') -Destination (Join-Path $pictures "last-$($seat.Name).png") } catch { } }
        try { Stop-AppOf $seat } catch { Write-Evidence "Cleaning up: $($_.Exception.Message)" }
    }
    Close-Seats
    Stop-UpdateServer
    $log = Join-Path $installDir 'state\service.log'
    if (Test-Path -LiteralPath $log) { Copy-Item -LiteralPath $log -Destination (Join-Path $results 'service.log') }
}
Step 'after all of this nothing is left in the network' { if (Get-Process -Name openvpn -ErrorAction SilentlyContinue) { throw 'OpenVPN runs still.' }; Assert-NothingInTheWay }
Step 'the uninstaller leaves nothing of the updates' {
    Invoke-Uninstaller
    if (Test-Path -LiteralPath $updateDir) { throw "$updateDir is left." }
    Assert-NoTraceOfUs
}
Remove-Rest
