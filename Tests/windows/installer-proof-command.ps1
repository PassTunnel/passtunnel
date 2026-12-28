# The part "command" (installer-proof-silent.ps1): the installed `passtunnel` connects and disconnects (issue #466), with the app closed and with it open, in
# front of a screen, at a terminal and from another program.

$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Set-Releases @()
$command = Join-Path $installDir 'bin\passtunnel.exe'
$password = Invoke-Linux cat "$linuxRoot/password"

Step 'profiles for the command, as the app stores them' {
    # Nobody answers there.
    $slow = Join-Path $shareDir 'slow.ovpn'
    [IO.File]::WriteAllText($slow, $text.Replace(' 11940', ' 11955'))
    $line = (Wait-Output (Start-As $alice $appChecks @('whole', "$installDir\PassTunnelAppCore.dll", $shareDir, 'stored') $password)) -split '\r?\n' | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
    if (!$line) { throw 'The app said nothing.' }
    Assert-Reply (ConvertFrom-Json $line) 'stored' 'asks second slow work'
}
$seat = Open-Seat $alice 'alice'

# As another program runs it, with pipes. The seat hears nothing if somebody else still has them after the command has ended.
function Read-Said([string]$What, [string]$Said, [switch]$Json) {
    $lines = @($Said -split '\r?\n')
    $value = $null
    if ($Json) {
        if (!$lines[0]) { throw "${What}: the output has nothing, or does not end with the command." }
        $value = ConvertFrom-Json -InputObject $lines[0] -NoEnumerate
        $lines = @($lines | Select-Object -Skip 1)
    }
    [pscustomobject]@{ Value = $value; Lines = $lines -join "`n" }
}
function Invoke-PassTunnel([string]$Words, [int]$Expected = 0, [int]$Seconds = 100) {
    Read-Said $Words (Invoke-Seat $seat 'run' $command (-split $Words) $Expected $Seconds).said -Json:($Words -like '*--json*')
}
# At a terminal, in a sign-in of its own that has no desktop.
function Invoke-Terminal([string[]]$How, [string]$Words, [int]$Expected, [string]$Line) {
    $said = Wait-Output (Start-As $alice $appStart (@('console') + $How + $command + (-split $Words)) $Line) 150
    if ($said.Contains($password)) { throw "$Words shows the password." }
    if ($said -cnotmatch "\nexit $Expected$") { throw "${Words}: $said, expected $Expected." }
    $said
}
function Get-SignIns { @(Invoke-Linux cat "$linuxRoot/sign-ins").Count }
function Get-TunnelCount { @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count }
function Assert-NoTunnel([string]$When) { if (Get-TunnelCount) { throw "$(Get-TunnelCount) connections are there $When." } }
function Assert-Work($Status) {
    if ($Status.id -cne 'work' -or $Status.state -cne 'connected' -or $Status.ip -cnotlike '10.86.0.2*' -or !$Status.since) { throw "It says $(ConvertTo-Json -Compress -InputObject $Status)." }
}
# A page behind the server, in front of her screen.
function Assert-Page {
    for ($i = 1; $i -le 15; $i++) {
        $reply = Get-Said (Send-Seat $seat 'run' "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', 'http://10.99.0.1:18080/') 20)
        if ($reply.said -ceq "token=$token;source=10.86.0.2") { return }
        Start-Sleep 1
    }
    throw 'The connection carries nothing.'
}

Step 'with the app closed it connects, says so, and disconnects' {
    $signIns = Get-SignIns
    Assert-Work (Invoke-PassTunnel 'connect work --no-app --json').Value
    $tunnel = Get-Tunnel
    Assert-Page
    if (@(Get-App $seat).Count) { throw 'It has opened the app.' }
    Assert-Work (Invoke-PassTunnel 'status work --json').Value
    if (@((Invoke-PassTunnel 'status --json').Value | Where-Object state -ceq 'connected').id -cne 'work') { throw 'Of all profiles, it does not say that this one is connected.' }
    $again = Invoke-PassTunnel 'connect work --no-app'
    if ($again.Lines -cne 'Work is already connected.' -or (Get-Tunnel) -ne $tunnel) { throw "A second connect says $($again.Lines)" }
    if ((Get-SignIns) -ne $signIns + 1) { throw "It has signed in $((Get-SignIns) - $signIns) times." }
    $down = (Invoke-PassTunnel 'disconnect work --json').Value
    if ($down.state -cne 'disconnected' -or $down.last_end.reason -cne 'requested') { throw "After the end it says $(ConvertTo-Json -Compress -InputObject $down)." }
    Assert-NoTunnel 'after the end'
    if ((Invoke-PassTunnel 'status work --json' 3).Value.state -cne 'disconnected') { throw 'It is still connected.' }
    if ((Invoke-PassTunnel 'disconnect work').Lines -cne 'Work is not connected.') { throw 'A second disconnect says something else.' }
    'one sign-in, a page behind the server, and nothing left'
}
Step 'who types something wrong hears what to do, and nothing is sent' {
    $signIns = Get-SignIns
    foreach ($case in @('connect nobody --json', 3, 'profile_not_found'), @('connect Second! --json', 3, 'profile_not_found'), @('connect asks --json', 4, 'input_required'), @('connect asks --no-input --json', 4, 'input_required'),
        @('connect --json', 2, 'invalid_argument'), @('conect work --json', 2, 'invalid_argument')) {
        $said = (Invoke-PassTunnel $case[0] $case[1]).Value
        if ($said.error.code -cne $case[2]) { throw "$($case[0]): $($said.error)" }
    }
    Assert-NoTunnel 'after commands that connect nothing'
    if ((Get-SignIns) -ne $signIns) { throw 'Something was sent.' }
}
Step 'it opens the app in the notification area, and that one keeps the connection' {
    Start-Watch $seat
    Assert-Work (Invoke-PassTunnel 'connect work --json').Value
    Assert-InTray $seat
    Assert-Page
    $null = Assert-NothingSeen $seat 'the command connects and opens the app'
    $id = (Get-App $seat)[0].ProcessId
    # The app has not made it, but makes it again when it is lost.
    $tunnel = Get-Tunnel
    Stop-Process -Id $tunnel -Force
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 150; Start-Sleep 1) {
        $reply = Get-Said (Send-Seat $seat 'run' $command @('status', 'work', '--json'))
        if ($reply.code -eq 0 -and (Get-TunnelCount) -eq 1 -and (Get-Tunnel) -ne $tunnel) { break }
    }
    Assert-Work (Invoke-PassTunnel 'status work --json').Value
    Assert-Page
    "the app made it again after $($clock.Elapsed.TotalSeconds.ToString('0')) s"
    $log = (Invoke-PassTunnel 'log work --json').Value
    $log.lines | ForEach-Object { Write-Evidence "  $_" }
    if ($log.source -cne 'activity' -or @($log.events.event) -cnotcontains 'reconnecting') { throw "What happened: $(@($log.events.event) -join ', ')" }
    if ("$($log.lines)" -match [regex]::Escape($password)) { throw 'The password is among what happened.' }
    # And not when it was ended on purpose.
    if ((Invoke-PassTunnel 'disconnect work --json').Value.state -cne 'disconnected') { throw 'It is still connected.' }
    Start-Sleep 15
    Assert-NoTunnel '15 s after `passtunnel disconnect`'
    if ("$((Get-App $seat).ProcessId)" -ne "$id") { throw 'It is not the same app any more.' }
}
Step 'with the app open: two connections, what they both want, and the end of all' {
    $id = (Get-App $seat)[0].ProcessId
    $second = (Invoke-PassTunnel 'connect second --json').Value
    if ($second.state -cne 'connected' -or $second.ip -cnotlike '10.81.0.2*') { throw "The second one: $(ConvertTo-Json -Compress -InputObject $second)" }
    $both = Invoke-PassTunnel 'connect work --json'
    Assert-Work $both.Value
    $warning = @($both.Value.warnings)
    if ($warning.Count -ne 1 -or $warning[0].with -cne 'second' -or $warning[0].routes -cnotcontains '10.99.0.0/24' -or $both.Lines -cnotlike '*overlaps with Second*') { throw "The warning: $(ConvertTo-Json -Compress -InputObject $warning) $($both.Lines)" }
    if ((Get-TunnelCount) -ne 2) { throw "There are $(Get-TunnelCount) connections." }
    # One of the two alone.
    $null = Invoke-PassTunnel 'toggle second'
    $null = Get-Tunnel
    Assert-Work (Invoke-PassTunnel 'status work --json').Value
    $null = Invoke-PassTunnel 'toggle second'
    if ((Get-TunnelCount) -ne 2) { throw "There are $(Get-TunnelCount) connections after the second toggle." }
    $all = (Invoke-PassTunnel 'disconnect --all --json').Value
    if ($all.Count -ne 4 -or @($all | Where-Object state -cne 'disconnected').Count) { throw "After the end of all: $(ConvertTo-Json -Compress -InputObject $all)" }
    Start-Sleep 15
    Assert-NoTunnel '15 s after `passtunnel disconnect --all`'
    if ("$((Get-App $seat).ProcessId)" -ne "$id") { throw 'It is not the same app any more.' }
}
Step 'two commands at the same moment make one connection and use one code' {
    $signIns = Get-SignIns
    $sent = 1..2 | ForEach-Object { Send-Seat $seat 'run' $command @('connect', 'work', '--json') 100 }
    foreach ($one in $sent) {
        $reply = Get-Said $one
        if ($reply.code -ne 0) { throw "One of them ended with $($reply.code): $($reply.said)" }
        Assert-Work (Read-Said $one.What $reply.said -Json).Value
    }
    $null = Get-Tunnel
    if ((Get-SignIns) -ne $signIns + 1) { throw "They have signed in $((Get-SignIns) - $signIns) times." }
    $null = Invoke-PassTunnel 'disconnect work'
    Assert-NoTunnel 'after the end'
    'one connection and one sign-in'
}
Stop-AppOf $seat
Step 'the time that was given ends what the command began, and nothing else' {
    $said = (Invoke-PassTunnel 'connect slow --no-app --timeout 5 --json' 7).Value
    if ($said.error.code -cne 'timeout') { throw "It says $($said.error)." }
    Assert-NoTunnel 'after the time was over'
    $first = Send-Seat $seat 'run' $command @('connect', 'slow', '--no-app', '--json') 100
    for ($i = 0; $i -lt 100 -and !(Get-TunnelCount); $i++) { Start-Sleep -Milliseconds 100 }
    $tunnel = Get-Tunnel
    $other = Invoke-PassTunnel 'connect slow --no-app --timeout 3 --json' 7
    if ($other.Lines -cnotlike 'Already connecting Slow*' -or (Get-Tunnel) -ne $tunnel) { throw "The second one has ended the first: $($other.Lines)" }
    $null = Invoke-PassTunnel 'disconnect slow'
    $reply = Get-Said $first
    if ($reply.code -ne 6 -or (Read-Said $first.What $reply.said -Json).Value.error.failure.kind -cne 'cancelled') { throw "The first one ended with $($reply.code): $($reply.said)" }
    Assert-NoTunnel 'after the end'
}
Step 'at a terminal: a password that nobody sees, and Ctrl-C' {
    $signIns = Get-SignIns
    # The app of this user is closed, and there is no desktop to open it on.
    $said = Invoke-Terminal 'type' 'connect asks' 0 $password
    if ($said -cnotmatch '(?m)^Password:$' -or $said -cnotlike '*Connected: Asks (10.86.0.2*' -or $said -cnotlike '*PassTunnel was not opened in the notification area*') { throw "At the terminal is: $said" }
    if (@(Get-Process -Name PassTunnel -ErrorAction SilentlyContinue).Count) { throw 'The app was opened.' }
    if ((Get-SignIns) -ne $signIns + 1) { throw "It has signed in $((Get-SignIns) - $signIns) times." }
    # Begun in another sign-in, ended from her desktop.
    Assert-Page
    $null = Invoke-PassTunnel 'disconnect asks'
    Assert-NoTunnel 'after the end'
    $said = Invoke-Terminal 'stop', '8' 'connect slow --no-app' 130
    if ($said -cnotlike '*Connecting Slow*Cancelling*') { throw "After Ctrl-C the terminal has: $said" }
    Assert-NoTunnel 'after Ctrl-C'
    'connected with a typed password, and Ctrl-C ended what it had begun'
}
Step 'a profile from its file to its end, with the command alone' {
    $sid = (Get-LocalUser -Name $alice.Name).SID.Value
    $herFolder = (Get-CimInstance Win32_UserProfile -Filter "SID='$sid'").LocalPath
    # In a folder of her own, whose path has no space: `Invoke-PassTunnel` splits its words there.
    $file = Join-Path $herFolder 'proof.ovpn'
    Copy-Item -LiteralPath (Join-Path $shareDir 'app.ovpn') -Destination $file
    $new = (Invoke-PassTunnel "import $file --name Acme --json").Value
    if ($new.id -cne 'acme' -or $new.password_mode -cne 'ask' -or @($new.skipped.reason) -cnotcontains 'windows') { throw "The import says $(ConvertTo-Json -Compress -InputObject $new)" }
    if ((Invoke-PassTunnel 'connect acme --no-app --json' 6).Value.error.code -cne 'credentials_missing') { throw 'It connects without a user name.' }
    $set = (Invoke-PassTunnel 'set acme username=alice name=Office --json').Value
    if ($set.profile.name -cne 'Office' -or $set.profile.username -cne 'alice') { throw "The settings are $(ConvertTo-Json -Compress -InputObject $set)" }
    $said = Invoke-Terminal 'type' 'secret acme password' 0 $password
    if ($said -cnotlike '*Password for Office:*' -or $said -cnotlike '*Password saved*') { throw "At the terminal is: $said" }
    if (!(Invoke-PassTunnel 'show acme --json').Value.password_saved) { throw 'No password is saved.' }
    if ((Invoke-PassTunnel 'default acme').Lines -cne 'Default profile: acme') { throw 'It is not the default profile.' }
    # Without an id and without a question.
    $up = (Invoke-PassTunnel 'connect --no-app --json').Value
    if ($up.id -cne 'acme' -or $up.state -cne 'connected') { throw "It says $(ConvertTo-Json -Compress -InputObject $up)" }
    Assert-Page
    $way = @((Invoke-PassTunnel 'route 10.99.0.1 --json').Value.addresses)[0]
    Write-Evidence "  $(ConvertTo-Json -Compress -InputObject $way)"
    if ($way.via -cne 'tunnel' -or $way.profile_id -cne 'acme' -or $way.route.destination -cne '10.99.0.0' -or $way.route.prefix_length -ne 24) { throw 'It does not find the way through the VPN.' }
    $out = @((Invoke-PassTunnel 'route 192.0.2.1 --json').Value.addresses)[0]
    Write-Evidence "  $(ConvertTo-Json -Compress -InputObject $out)"
    if ($out.via -cne 'outside' -or $out.profile_id) { throw 'It takes the VPN for the way to everything.' }
    $seen = (Invoke-PassTunnel 'diagnose --check-clock --json').Value
    if (!$seen.helper.responding -or @($seen.profiles | Where-Object id -ceq 'acme').ok -ne $true) { throw "It finds $(ConvertTo-Json -Compress -Depth 5 -InputObject $seen)" }
    # A runner may not reach a time server. Then it says that, and nothing else goes wrong.
    if (!$seen.clock -and !$seen.clock_error) { throw 'It says nothing of the clock.' }
    Write-Evidence "  the clock: $(ConvertTo-Json -Compress -InputObject $seen.clock) $($seen.clock_error)"
    $share = Join-Path $herFolder 'acme.passtunnel'
    $null = Invoke-PassTunnel "export acme -o $share"
    # This is another account, and an administrator. The rights of her folder let it read every other file there.
    if (![IO.File]::ReadAllText($file)) { throw 'Her other file cannot be read either, so this shows nothing.' }
    $isRefused = $false
    try { $null = [IO.File]::ReadAllText($share) }
    catch { if (!($isRefused = $_.Exception.GetBaseException() -is [UnauthorizedAccessException])) { throw } }
    if (!$isRefused) { throw 'Another account can read the exported file.' }
    $exported = (Invoke-Seat $seat 'run' "$system32\cmd.exe" @('/d', '/c', 'type', $share)).said
    $config = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((ConvertFrom-Json $exported).files.'config.ovpn'))
    if ($config -cnotmatch 'BEGIN [A-Z ]*PRIVATE KEY') { throw 'The key is not in the exported file.' }
    if ("$exported$config".Contains($password)) { throw 'The password is in the exported file.' }
    if ((Invoke-PassTunnel "import $share --name Again --json").Value.id -cne 'again') { throw 'The exported file does not come back.' }
    # While it is connected.
    if (!(Invoke-PassTunnel 'rm acme -y --json').Value.deleted) { throw 'It is not deleted.' }
    Assert-NoTunnel 'after its profile was deleted'
    $null = Invoke-PassTunnel 'rm again -y'
    if ((Invoke-PassTunnel 'list -q').Lines -cmatch 'acme|again') { throw 'A deleted profile is in the list.' }
    $null = Invoke-PassTunnel 'default' 1
    'imported, set up, connected, looked at, exported and deleted'
}
Step 'a code comes alone, and is cleared from the clipboard after the command has ended' {
    $code = (Invoke-PassTunnel 'code work').Lines
    # The words of a failure must not have it.
    if ($code -cnotmatch '\A\d{6}\z') { throw 'What it prints for a program is not a code alone.' }
    $value = (Invoke-PassTunnel 'code work -c --json').Value
    $paste = @('-NoProfile', '-NonInteractive', '-Command', 'Get-Clipboard')
    $shell = "$system32\WindowsPowerShell\v1.0\powershell.exe"
    $pasted = (Invoke-Seat $seat 'run' $shell $paste).said
    if ($value.code -cnotmatch '\A\d{6}\z' -or $pasted -cne $value.code) { throw 'The code is not on the clipboard.' }
    # The app's setting says 60 s.
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 100; Start-Sleep 5) {
        if (!(Invoke-Seat $seat 'run' $shell $paste).said) { break }
    }
    if ($clock.Elapsed.TotalSeconds -ge 100) { throw 'The code stays on the clipboard.' }
    for ($i = 0; $i -lt 10 -and @(Get-Process -Name passtunnel -ErrorAction SilentlyContinue | Where-Object Path -eq $command).Count; $i++) { Start-Sleep 1 }
    if ($i -eq 10) { throw 'A command goes on.' }
    "cleared after $($clock.Elapsed.TotalSeconds.ToString('0')) s"
}
Step 'an assistant connects and disconnects with the MCP server, which ends with its input, and for an update' {
    Stop-AppOf $seat
    # Returns what each tool gave, by its name.
    function Invoke-Mcp([object[]]$Calls, [scriptblock]$Meanwhile) {
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add('{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"proof","version":"1"}}}')
        $lines.Add('{"jsonrpc":"2.0","method":"notifications/initialized"}')
        for ($i = 0; $i -lt $Calls.Count; $i++) {
            $lines.Add((ConvertTo-Json -Compress -Depth 5 -InputObject @{ jsonrpc = '2.0'; id = $i + 1; method = 'tools/call'; params = @{ name = $Calls[$i][0]; arguments = $Calls[$i][1] } }))
        }
        $sent = Send-Seat $seat 'talk' $command @('mcp', '--allow-connect') 100 -Lines $lines -Stays:($null -ne $Meanwhile)
        if ($Meanwhile) { & $Meanwhile }
        $reply = Get-Said $sent
        if ($reply.code -ne 0) { throw "It ended with $($reply.code): $($reply.said)" }
        if ($reply.said.Contains($password)) { throw 'The password is in what it says.' }
        $all = @($reply.said -split '\n' | Where-Object { $_.Trim() })
        $answers = @($all | Where-Object { $_.StartsWith('{') } | ForEach-Object { ConvertFrom-Json $_ })
        $others = @($all | Where-Object { !$_.StartsWith('{') -and !$_.StartsWith('passtunnel mcp: ') })
        if ($others.Count -or $answers.Count -ne $Calls.Count + 1 -or $answers[0].result.serverInfo.name -cne 'passtunnel') { throw "It says $($reply.said)" }
        $results = @{ errors = ($all | Where-Object { $_.StartsWith('passtunnel mcp: ') }) -join "`n" }
        for ($i = 0; $i -lt $Calls.Count; $i++) {
            $answer = $answers[$i + 1]
            if ($answer.id -ne $i + 1 -or $answer.result.isError -ne $false) { throw "$($Calls[$i][0]): $(ConvertTo-Json -Compress -Depth 8 -InputObject $answer)" }
            $results[$Calls[$i][0]] = $answer.result.structuredContent
        }
        $results
    }
    $signIns = Get-SignIns
    $first = Invoke-Mcp @(@('list_profiles', @{}), @('connect', @{ profile_id = 'work' }))
    if (@($first.list_profiles.profiles.id) -cnotcontains 'work') { throw "The list: $(ConvertTo-Json -Compress -Depth 5 -InputObject $first.list_profiles)" }
    Assert-Work $first.connect
    # The server has ended, and the connection stays. The app that it has opened looks after it.
    Assert-Page
    Assert-InTray $seat
    if ((Get-SignIns) -ne $signIns + 1) { throw "It has signed in $((Get-SignIns) - $signIns) times." }
    $second = Invoke-Mcp @(@('get_status', @{ profile_id = 'work' }), @('route_for', @{ target = '10.99.0.1' }), @('get_logs', @{ profile_id = 'work' }), @('diagnose', @{}), @('disconnect', @{ profile_id = 'work' }))
    Assert-Work $second.get_status.profiles[0]
    if ($second.route_for.addresses[0].profile_id -cne 'work') { throw "The way: $(ConvertTo-Json -Compress -Depth 5 -InputObject $second.route_for)" }
    if (@($second.get_logs.events.event) -cnotcontains 'connected' -or !$second.diagnose.helper.responding -or $second.disconnect.state -cne 'disconnected') { throw 'What it reads is not what there is.' }
    Assert-NoTunnel 'after the end'
    Stop-AppOf $seat
    $clock = [Diagnostics.Stopwatch]::StartNew()
    # As if Setup was at work: its note, and a program with the name and in the place of the installer.
    $key = 'HKLM:\SOFTWARE\PassTunnel'
    $before = (Get-ItemProperty $key).LastUpdate
    $folder = "$(Split-Path (Split-Path $command)).update"
    if (Test-Path -LiteralPath $folder) { throw "$folder is there already." }
    New-Item -ItemType Directory $folder | Out-Null
    Copy-Item "$env:SystemRoot\System32\cmd.exe" "$folder\installer.exe"
    try {
        $last = Invoke-Mcp @(, @('get_status', @{})) {
            for ($i = 0; $i -lt 100 -and !@(Get-Process -Name passtunnel -ErrorAction SilentlyContinue | Where-Object Path -eq $command).Count; $i++) { Start-Sleep -Milliseconds 100 }
            Start-Sleep 8
            if (!@(Get-Process -Name passtunnel -ErrorAction SilentlyContinue | Where-Object Path -eq $command).Count) { throw 'It does not wait for more.' }
            # One that was left by a Setup that is gone means nothing.
            Set-ItemProperty $key WaitsForApp 1 -Type DWord
            Start-Sleep 8
            if (!@(Get-Process -Name passtunnel -ErrorAction SilentlyContinue | Where-Object Path -eq $command).Count) { throw 'It ends for a note that is old.' }
            $script:setup = Start-Process "$folder\installer.exe" '/c ping -n 120 127.0.0.1' -WindowStyle Hidden -PassThru
            Set-ItemProperty $key LastUpdate "9.9.9 - $([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'))"
        }
        # A client that starts it again at once.
        Remove-ItemProperty $key WaitsForApp
        $again = Invoke-Seat $seat 'run' $command @('mcp')
        if ($again.code -ne 0 -or $again.said -cnotlike '*being updated*') { throw "It starts while the files are exchanged: $($again.said)" }
    }
    finally {
        Remove-ItemProperty $key WaitsForApp -ErrorAction SilentlyContinue
        if ($null -ne $before) { Set-ItemProperty $key LastUpdate $before } else { Remove-ItemProperty $key LastUpdate -ErrorAction SilentlyContinue }
        if ($script:setup) { taskkill /t /f /pid $script:setup.Id | Out-Null; $script:setup.WaitForExit(10000) | Out-Null }
        Remove-Item -LiteralPath $folder -Recurse -Force
    }
    if ($last.errors -cnotlike '*being updated*') { throw "It ended without a reason: $($last.errors)" }
    "one sign-in, and it made way for an update $($clock.Elapsed.TotalSeconds.ToString('0')) s after its start"
}
Step 'over SSH the service refuses, and the command says why' {
    # She may use the service now. It is only the way she comes.
    $members = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-580').Translate([Security.Principal.NTAccount]).Value.Split('\')[-1]
    Add-LocalGroupMember -Name $members -Member $alice.Name
    if (!(Get-Service -Name sshd -ErrorAction SilentlyContinue)) { $null = Add-WindowsCapability -Online -Name 'OpenSSH.Server~~~~0.0.1.0' }
    # Where this group is, the server lets nobody else in.
    if (Get-LocalGroup -Name 'OpenSSH Users' -ErrorAction SilentlyContinue) { Add-LocalGroupMember -Name 'OpenSSH Users' -Member $alice.Name }
    $sid = (Get-LocalUser -Name $alice.Name).SID.Value
    $keys = Join-Path (Get-CimInstance Win32_UserProfile -Filter "SID='$sid'").LocalPath '.ssh'
    # In a folder of this user alone, or the client does not take it.
    $key = Join-Path ([IO.Path]::GetTempPath()) "passtunnel-proof-$([guid]::NewGuid().ToString('N'))"
    try {
        & "$system32\OpenSSH\ssh-keygen.exe" -q -t ed25519 -N '' -C proof -f $key
        if ($LASTEXITCODE -ne 0) { throw "ssh-keygen ended with $LASTEXITCODE." }
        $null = New-Item -ItemType Directory -Force -Path $keys
        Copy-Item -LiteralPath "$key.pub" -Destination (Join-Path $keys 'authorized_keys')
        Start-Service -Name sshd
        $said = @(& "$system32\OpenSSH\ssh.exe" -i $key -l $alice.Name -o BatchMode=yes -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o ConnectTimeout=20 127.0.0.1 `
                'passtunnel connect second --no-app --json' 2> "$key.err")
        $exit = $LASTEXITCODE
        if ($exit -ne 5 -or !$said) {
            Get-WinEvent -LogName OpenSSH/Operational -MaxEvents 10 -ErrorAction SilentlyContinue | ForEach-Object { Write-Evidence "  $($_.Message)" }
            throw "It ended with ${exit}: $said $(Get-Content -LiteralPath "$key.err" -Raw)"
        }
    }
    finally {
        Stop-Service -Name sshd -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $key, "$key.pub", "$key.err", $keys -Recurse -Force -ErrorAction SilentlyContinue
    }
    $problem = (ConvertFrom-Json $said[0]).error
    if ($problem.code -cne 'helper_unavailable' -or $problem.message -cnotlike '*over SSH*') { throw "It says $problem" }
    Assert-NoTunnel 'over SSH'
    $problem.message
}
