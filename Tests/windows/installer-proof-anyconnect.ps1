# The part of run-installer-proof.ps1 for Cisco AnyConnect (issue #458): what the installer has put there, with nothing else on the computer, against ocserv
# (wsl-server.sh). The service on its own is in privileged-service-anyconnect.ps1. It runs inside that script and uses its functions.

$connectExe = Join-Path $installDir 'connect\passtunnel-connect.exe'
$pin = Invoke-Linux cat "$linuxRoot/pin"
$password = Invoke-Linux cat "$linuxRoot/password"
$cookies = [System.Collections.Generic.List[string]]::new()

# As the app does it: alice's own program signs in, and the service gets the cookie. The server's own link comes and goes, so there are several tries.
function Connect-AnyConnect([string]$Id, [int]$Port) {
    for ($i = 1; ; $i++) {
        $process = Start-As $alice $connectExe @('signin') -KeepsInput
        $process.StandardInput.NewLine = "`n"
        foreach ($line in 'protocol=anyconnect', "host=$serverAddress", "port=$Port", 'username=alice', "password=$password", "pin=$pin", '') { $process.StandardInput.WriteLine($line) }
        $process.StandardInput.Flush()
        $events = (Wait-Output $process) -split '\r?\n' | Where-Object { $_.StartsWith('{"event"') } | ForEach-Object { ConvertFrom-Json $_ }
        $cookie = ($events | Where-Object event -eq 'signed_in').cookie
        if ($cookie) { break }
        $end = $events | Where-Object event -eq 'ended'
        if ($i -ge 5 -or $end.why -cne 'no_connection') { throw "No sign-in: $($end.why) $($end.detail)." }
        Start-Sleep 2
    }
    $cookies.Add($cookie)
    $process = Start-As $alice $client @('connect-anyconnect', $Id, "$Port", $serverAddress, $pin) $cookie
    $line = (Wait-Output $process) -split '\r?\n' | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
    if (!$line) { throw 'The client printed nothing.' }
    $reply = ConvertFrom-Json $line
    "connect ${Id}: $($reply.code) $($reply.reason)" | Add-Content -LiteralPath (Join-Path $results 'client.log')
    $null = Assert-Reply $reply 'connected'
    if (@(Get-Process -Name passtunnel-connect).Path -cne $connectExe) { throw 'Another program carries the tunnel.' }
    $reply
}

function Assert-Page([string]$Address, [string]$Source) {
    for ($i = 1; $i -le 10; $i++) {
        $body = Wait-Output (Start-As $alice "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', "http://${Address}:18080/"))
        if ($body -ceq "token=$token;source=$Source") { return "token from $Address at $Source" }
        Start-Sleep 1
    }
    throw "No token from $Address."
}

function Connect-Split {
    $reply = Connect-AnyConnect 'anyconnect' 4431
    $script:address = $reply.tunnel.address
    Assert-Page '10.73.0.80' $address
}
function Disconnect-All {
    $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    if (Get-Process -Name passtunnel-connect, openvpn -ErrorAction SilentlyContinue) { throw 'A program is left.' }
}

# What Windows itself does to an idle adapter: its own address, and the route for broadcasts, which one with tap-windows6 loses with its first full tunnel.
$ofWindows = ' 169\.254\.| 255\.255\.255\.255/32 '

Step 'the installer brings the program and its adapter' {
    Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
    Assert-Installed $OldVersion
    Register-Adapter
    $names = @(Get-ChildItem -LiteralPath (Split-Path $connectExe) -Force).Name -join ', '
    if ($names -cnotmatch 'passtunnel-connect\.exe') { throw "The folder has $names." }
    $listed = @(Get-Content -LiteralPath (Join-Path $installDir 'FILES.sha256') | Where-Object { $_ -like '*  connect/*' })
    if ($listed.Count -ne ($names -split ', ').Count) { throw 'The list of files has others.' }
    foreach ($folder in "$installDir\connect", "$installDir\driver\tap") { $null = Assert-Reply (Invoke-Client $alice @('hostile', 'mkdir', "$folder\hers")) 'win32' '5' }
    $names
}
Start-Sleep 5
$network = @(Get-NetworkState | Where-Object { $_ -notmatch $ofWindows })
Step 'a split tunnel' {
    Connect-Split
    Disconnect-All
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
}
Step 'beside OpenVPN, in both orders' {
    Connect-Split
    Connect-User $alice 'openvpn'
    Assert-Page '10.73.0.80' $address
    Disconnect-All
    Connect-User $alice 'openvpn'
    Connect-Split
    Disconnect-All
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
}
Step 'all traffic' {
    # The runner does not reach GitHub then, so something else ends it, whatever this script does.
    $watchdog = Start-Process (Get-Process -Id $PID).Path -ArgumentList '-NoProfile -NonInteractive -Command "Start-Sleep 60; Stop-Process -Name PassTunnel.Service -Force"' -PassThru -WindowStyle Hidden
    try {
        $reply = Connect-AnyConnect 'anyconnect' 4432
        if ("$($reply.tunnel.routes)" -cne '0.0.0.0/0') { throw "The routes are $($reply.tunnel.routes)." }
        Assert-Page '198.51.100.8' $reply.tunnel.address
    } finally {
        $null = Invoke-Client $alice @('disconnect')
        if (!$watchdog.HasExited) { $watchdog.Kill(); $null = $watchdog.WaitForExit(5000) } else { throw 'It took too long.' }
    }
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
}
Step 'the program is killed, and then the service, which Windows starts again' {
    Connect-Split
    Stop-Process -Name passtunnel-connect -Force
    for ($i = 0; $i -lt 50 -and (Invoke-Client $alice @('status')).code -eq 'connected'; $i++) { Start-Sleep -Milliseconds 200 }
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
    Connect-Split
    $before = (Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId
    Stop-Process -Id $before -Force
    for ($i = 0; $i -lt 60; $i++) {
        $service = Get-CimInstance Win32_Service -Filter "Name='PassTunnel'"
        if ($service.State -eq 'Running' -and $service.ProcessId -ne $before) { break }
        Start-Sleep 1
    }
    if (Get-Process -Name passtunnel-connect -ErrorAction SilentlyContinue) { throw 'The program has outlived the service.' }
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
    Connect-Split
    Disconnect-All
}
# By this the setup sees a connection, from before its program runs until the last of it is undone (KeepFromConnecting in windows/PassTunnel.Setup).
function Test-Sign {
    try { [IO.File]::Open((Join-Path $installDir 'state\openvpn.log'), 'Open', 'Read', 'Read').Dispose() }
    catch [Management.Automation.MethodInvocationException] {
        if ($_.Exception.InnerException.HResult -ne 0x80070020) { throw }
        return $true
    }
    $false
}
function Assert-NotUpdated([string]$Why, [switch]$HasTunnel) {
    $code = Invoke-Program (Get-Installer $NewVersion) @('/S', '/UPDATE')
    if ($code -ne 27) { throw "A silent update, $Why, ended with $code. $(Get-SetupLogEnd)" }
    Assert-Installed $OldVersion -HasTunnel:$HasTunnel
}
Step 'a silent update leaves a connection alone, and what the setup sees it by is there' {
    if (Test-Sign) { throw 'The sign is there without a connection.' }
    Connect-Split
    $before = (Get-Process -Name passtunnel-connect).Id
    if (!(Test-Sign)) { throw 'The setup does not see the connection.' }
    Assert-NotUpdated 'while AnyConnect is connected' -HasTunnel
    if ((Get-Process -Name passtunnel-connect).Id -ne $before) { throw 'It is another connection than before.' }
    Assert-Page '10.73.0.80' $address
    Disconnect-All
    if (Test-Sign) { throw 'The sign is still there.' }
}
# The service was killed a moment ago, for example. The program gets an address where nobody answers, so it is there for a minute.
Step 'the program of a connection alone keeps a silent update away' {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $folder = (New-Item -ItemType Directory -Path (Join-Path $toolDir 'alone')).FullName
    $task = 'PassTunnelProofAlone'
    try {
        $lines = 'protocol=anyconnect', 'host=vpn.example.com', "port=$($listener.LocalEndpoint.Port)", 'address=127.0.0.1', "pin=$pin", 'adapter=PassTunnel TAP', 'cookie=webvpn=nobodys', '', ''
        [IO.File]::WriteAllText("$folder\input", $lines -join "`n")
        [IO.File]::WriteAllText("$folder\run.cmd", "@(type `"$folder\input`" & ping -n 90 127.0.0.1 >nul) | `"$connectExe`" tunnel > `"$folder\output`"`r`n")
        $action = New-ScheduledTaskAction -Execute "$system32\cmd.exe" -Argument "/d /c `"$folder\run.cmd`""
        $null = Register-ScheduledTask -Force -TaskName $task -Action $action -Principal (New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount)
        Start-ScheduledTask -TaskName $task
        for ($i = 0; $i -lt 100 -and !($process = Get-Process -Name passtunnel-connect -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
        if (!$process -or $process.SessionId -ne 0 -or (Test-Sign)) { throw "This shows nothing: session $($process.SessionId), $(Get-Content -LiteralPath "$folder\output")" }
        Assert-NotUpdated 'while only the program is there'
        if ($process.HasExited) { throw "The program ended before the setup did, so this shows nothing: $(Get-Content -LiteralPath "$folder\output")" }
    } finally {
        Stop-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue
        Get-Process -Name passtunnel-connect -ErrorAction SilentlyContinue | Stop-Process -Force
        Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
        $listener.Stop()
    }
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
}
Step 'an update ends the connections, and AnyConnect goes on with the same adapter' {
    $adapter = (Get-NetAdapter -Name 'PassTunnel TAP').InterfaceGuid
    Connect-Split
    Connect-User $alice 'openvpn'
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    if (Get-Process -Name passtunnel-connect, openvpn -ErrorAction SilentlyContinue) { throw 'A program is left.' }
    if ((Get-NetAdapter -Name 'PassTunnel TAP').InterfaceGuid -ne $adapter) { throw 'It is another adapter.' }
    Assert-Same $network { Get-NetworkState } 60 $ofWindows
    Connect-Split
    Disconnect-All
}
Step 'an update that fails while connected leaves the old version working' {
    Connect-Split
    Invoke-Installer $BrokenVersion 30
    Assert-Installed $NewVersion
    Connect-Split
    Disconnect-All
}
Step 'no cookie is in a log' {
    $texts = Get-ChildItem -LiteralPath (Join-Path $installDir 'state'), (Split-Path $setupLog) -File | ForEach-Object {
        $stream = [IO.File]::Open($_.FullName, 'Open', 'Read', 'ReadWrite, Delete')
        try { [IO.StreamReader]::new($stream).ReadToEnd() } finally { $stream.Dispose() }
    }
    foreach ($cookie in $cookies) { foreach ($part in $cookie, ($cookie -split '=', 2)[-1]) { if ($part.Length -ge 8 -and "$texts".Contains($part)) { throw 'A cookie is in a log.' } } }
    "$($cookies.Count) cookies, $(@($texts).Count) files"
}
Step 'the uninstaller, while it is connected' {
    Connect-Split
    Invoke-Uninstaller
    Assert-NoTraceOfUs
    Assert-Same $clean { Get-MachineState }
}
Remove-Rest
