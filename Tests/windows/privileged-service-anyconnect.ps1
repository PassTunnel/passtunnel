# The part "anyconnect" of run-privileged-service-proof.ps1, whose functions and variables it uses: tunnels of Cisco AnyConnect. First with a stand-in for the
# program (connect-stand-in.cs), then with the real one against ocserv (wsl-server.sh). A cookie never gets into the evidence.

$tapName = 'PassTunnel TAP'
$connectDir = Join-Path $installDir 'connect'
$connectExe = Join-Path $connectDir 'passtunnel-connect.exe'
$plan = Join-Path $connectDir 'plan.txt'
$pin = Invoke-Linux cat "$linuxRoot/pin"
$password = Invoke-Linux cat "$linuxRoot/password"
$moreProfiles = 'valid', 'split', 'full'
$cookies = [System.Collections.Generic.List[string]]::new()

# As for the other adapters, and one more thing that Windows does to this one: after the first full tunnel its own route for broadcasts (255.255.255.255) is gone.
# The service never touches it, as its log shows, and nothing needs it on an adapter without a session.
function Get-ComparableState {
    $own = @(Get-NetAdapter -Name (@($adapterName) + $moreCreated) -ErrorAction SilentlyContinue).ifIndex -join '|'
    @(Get-NetworkSnapshot | Where-Object { $_ -notmatch "^(adapter ($own) |(address|route) ($own) 169\.254\.|route $tapIndex 255\.255\.255\.255/32 )" })
}
function Get-Broadcast { [bool](Get-NetRoute -InterfaceIndex $tapIndex -DestinationPrefix '255.255.255.255/32' -ErrorAction SilentlyContinue) ? 'there' : 'gone' }

function Get-ConnectProgram { @(Get-Process -Name 'passtunnel-connect' -ErrorAction SilentlyContinue) }

# Both kinds of programs are gone, and the network is as before.
function Wait-AllClean {
    for ($i = 0; $i -lt 50 -and (Get-ConnectProgram); $i++) { Start-Sleep -Milliseconds 200 }
    if (Get-ConnectProgram) { throw 'passtunnel-connect.exe is left.' }
    Wait-Clean
}

# An id for the profile, a server and its cookie. The reply.
function Connect-AnyConnect([string]$Id, [int]$Port, [string]$Cookie, [string]$Address = $serverAddress, [string]$Key = $pin) {
    if ($Cookie -and !$cookies.Contains($Cookie)) { $cookies.Add($Cookie) }
    $reply = Invoke-Client $alice @('connect-anyconnect', $Id, "$Port", $Address, $Key) $Cookie
    Save-ServiceLogs
    $reply
}

function Assert-End($Reply, [string]$Code, [string]$Detail, [bool]$IsSent) {
    Assert-Reply $Reply $Code $Detail
    if ($Reply.signInSent -ne $IsSent) { throw "signInSent is $($Reply.signInSent), expected $IsSent." }
}

function Get-Told($Reply) {
    "$($Reply.tunnel.address); $($Reply.tunnel.routes -join ' '); $($Reply.tunnel.dnsServers -join ' '); $($Reply.tunnel.dnsDomains -join ' '); $($Reply.tunnel.excluded -join ' ')"
}

# With `*` for the last part of the address, which the server chooses.
function Assert-Told($Reply, [string]$Expected) {
    $said = Get-Told $Reply
    if ($said -cnotlike $Expected) { throw "The tunnel is '$said', not '$Expected'." }
    $said
}

function Assert-CookieNowhere { Assert-NoTrace @($cookies | ForEach-Object { $_; ($_ -split '=', 2)[-1] } | Where-Object { $_.Length -ge 8 }) }

# ---------------------------------------------------------------- with the stand-in

$standInCookie = 'webvpn=' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$startedLine = 'say {"event":"started","contract":1,"program":"0","library":"v9.21"}'

function Set-Plan([string[]]$Lines) { [IO.File]::WriteAllLines($plan, $Lines) }

function Get-Up([string]$Address = '10.74.0.2', [int]$Prefix = 24, [bool]$Full = $false, [string[]]$Include = @('10.73.0.0/16'), [string[]]$Exclude = @(), [string[]]$Dns = @('10.73.0.53'), [string[]]$Names = @()) {
    'say ' + (ConvertTo-Json -Compress ([ordered]@{
                event = 'up'; address = $Address; prefix = $Prefix; mtu = 1390; full = $Full; include = $Include; exclude = $Exclude; dns = $Dns; search = @('corp.example')
                names = $Names; all_names = $false; left_out = @(); banner = $null; udp = $false; udp_port = $null; tls = 'x'; dtls = $null; expires = 3600; idle = $null }))
}
$normalEnd = 'wait', 'say {"event":"ended","why":"requested","logged_out":true}'

function Connect-StandIn([string]$Id = 'acme') { Connect-AnyConnect $Id 4431 $standInCookie }

# How it ends when the program does this.
function Assert-StandInEnds([string[]]$Lines, [string]$Code, [string]$Detail) {
    Set-Plan $Lines
    Assert-End (Connect-StandIn) $Code $Detail $true
    Wait-AllClean
}

$null = New-Item -ItemType Directory -Path $connectDir
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$connectExe" "$PSScriptRoot\connect-stand-in.cs" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'The stand-in was not built.' }
Invoke-Tool "$system32\icacls.exe" $connectDir /setowner '*S-1-5-32-544' /T
Start-OurService

# What the app hears before it asks for a password.
function Assert-Problem([string]$Expected) {
    $said = (Invoke-Client $alice @('sessions')).anyConnectProblem
    if ("$said" -cne $Expected) { throw "The status says '$said' of the adapter, not '$Expected'." }
}

Step 'AnyConnect without its adapter: the service says so, and the cookie can be used again' {
    Set-Plan (@($startedLine, 'open', (Get-Up)) + $normalEnd)
    Assert-End (Connect-StandIn) 'adapter_missing' "not_added $tapName*" $false
    Assert-Problem 'not_added'
    Wait-AllClean
}

Invoke-Tool "$openvpnBin\tapctl.exe" create --name $tapName --hwid 'root\tap0901'
# So that it is not a part of what is compared, and is removed at the end.
$moreCreated.Add($tapName)
$null = New-ItemProperty -LiteralPath $recordKey -Name TapAdapter -PropertyType String -Value (Get-NetAdapter -Name $tapName).InterfaceGuid -Force
$tapIndex = (Get-NetAdapter -Name $tapName).ifIndex
foreach ($name in 'PassTunnel 2') {
    Invoke-Tool "$openvpnBin\tapctl.exe" create --name $name --hwid ovpn-dco
    $moreCreated.Add($name)
}
Set-AdapterRecord @('PassTunnel 2')
$baseline = Get-SettledState

# "tap=0" if alice's own programs may open the adapter, and "tap=5" if not.
function Get-TapOpen { (Wait-Output (Start-As $alice $exe @('tap', $tapName))).Trim() }

Step 'the installer says why there is no adapter: the app hears it, whatever is there' {
    Set-Plan (@($startedLine, 'open', (Get-Up)) + $normalEnd)
    try {
        foreach ($word in 'other_driver', 'not_added') {
            $null = New-ItemProperty -LiteralPath $recordKey -Name TapProblem -PropertyType String -Value $word -Force
            Assert-End (Connect-StandIn) 'adapter_missing' "$word $tapName*" $false
            Assert-Problem $word
        }
    } finally { Remove-ItemProperty -LiteralPath $recordKey -Name TapProblem -ErrorAction SilentlyContinue }
    Assert-Problem ''
    Wait-AllClean
}
Step 'an adapter that everybody may open: from the first session on, no user can' {
    # As the driver has it. The installer closes its own one before.
    $before = Get-TapOpen
    if ($before -ne 'tap=0') { throw "Before it, $before." }
    Set-Plan (@($startedLine, 'open', (Get-Up)) + $normalEnd)
    $null = Assert-Reply (Connect-StandIn) 'connected'
    try { $during = Get-TapOpen } finally { $null = Invoke-Client $alice @('disconnect') }
    Wait-AllClean
    $after = Get-TapOpen
    if ($during -ne 'tap=5' -or $after -ne 'tap=5') { throw "During it $during, and after it $after." }
    "$before, then $during and $after"
}

Step 'a tunnel of AnyConnect: address, routes and names, by a program with few rights' {
    Set-Plan (@($startedLine, 'who', 'open', 'say {"log":"the cookie is COOKIE"}', (Get-Up -Exclude '10.73.9.0/24')) + $normalEnd)
    $reply = Connect-StandIn
    Assert-Reply $reply 'connected' '10.74.0.2; *'
    Assert-Told $reply '10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; corp.example; 10.73.9.0/24'
    $log = Get-Content -LiteralPath (Join-Path $stateDir 'connect.log') -Raw
    foreach ($line in 'runs as S-1-5-19 with tunnel', 'adapter: open', 'the cookie is [removed]') { if (!$log.Contains($line)) { throw "The log of the program does not have '$line'." } }
    $address = Get-NetIPAddress -InterfaceIndex $tapIndex -AddressFamily IPv4
    if ("$($address.IPAddress)/$($address.PrefixLength)" -ne '10.74.0.2/32') { throw "The address is $($address.IPAddress)/$($address.PrefixLength)." }
    if ((Get-NetIPInterface -InterfaceIndex $tapIndex -AddressFamily IPv4).NlMtu -ne 1390) { throw 'The MTU is another one.' }
    foreach ($way in @('10.73.1.1', $tapIndex), @('10.74.0.9', $tapIndex), @('10.73.9.1', $uplink.ifIndex)) {
        $index = @(Find-NetRoute -RemoteIPAddress $way[0])[0].InterfaceIndex
        if ($index -ne $way[1]) { throw "$($way[0]) goes to $index, not $($way[1])." }
    }
    $rule = @(Get-NetworkSnapshot | Where-Object { $_ -like 'name rule *' })
    if ($rule.Count -ne 1 -or $rule[0] -notlike '*corp.example*at 10.73.0.53') { throw "The rules for names: $($rule -join ', ')." }
    Assert-CookieNowhere
    $status = Invoke-Client $alice @('status')
    if ($status.code -ne 'connected' -or !$status.expires) { throw 'The status does not say until when.' }
    # Another user hears nothing of it.
    if ((Invoke-Client $bob @('status')).code -ceq 'connected') { throw 'Another user sees the session.' }
    Assert-Reply (Invoke-Client $bob @('connect-anyconnect', 'acme', '4431', $serverAddress, $pin) $standInCookie) 'in_use'
    Assert-Reply (Connect-AnyConnect 'globex' 4431 $standInCookie) 'anyconnect_connected' 'acme'
    Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    Wait-AllClean
    Assert-NoFilter
}
Step 'the program is killed' {
    $null = Assert-Reply (Connect-StandIn) 'connected'
    (Get-ConnectProgram).Kill()
    Wait-End 'acme' 'program_failed' 10
    Wait-AllClean
}
Step 'the service is killed: the program ends with it, and the next start cleans up' {
    $null = Assert-Reply (Connect-StandIn) 'connected'
    $service = Get-ServiceEntry
    Stop-Process -Id $service.ProcessId -Force
    $null = Wait-Service Running $service.ProcessId
    Wait-AllClean
    $null = Assert-Reply (Connect-StandIn) 'connected'
    $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    Wait-AllClean
}
Step 'a program that does not end is killed' {
    Set-Plan @($startedLine, 'open', (Get-Up), 'hang')
    $null = Assert-Reply (Connect-StandIn) 'connected'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    if ($clock.Elapsed.TotalSeconds -lt 5 -or $clock.Elapsed.TotalSeconds -gt 15) { throw "It took $($clock.Elapsed.TotalSeconds) s." }
    Wait-AllClean
}
Step 'a program that never stops talking' {
    Set-Plan @($startedLine, 'open', (Get-Up), 'flood')
    $reply = Connect-StandIn
    if ($reply.code -cnotin 'connected', 'connect_failed') { throw "It says $($reply.code)." }
    "$($reply.code) $($reply.reason) $($reply.detail)"
    Start-Sleep 5
    $null = Invoke-Client $alice @('disconnect')
    Wait-AllClean
    $size = [int]((Get-ChildItem -LiteralPath $stateDir -File | Measure-Object Length -Sum).Sum / 1MB)
    if ($size -gt 64) { throw "The logs have $size MB." }
    "$size MB of logs"
}
Step 'what a hostile program or server says is refused, and nothing is left' {
    Assert-StandInEnds @($startedLine, 'crash') 'connect_failed' 'program_failed *'
    Assert-StandInEnds @('exit 7') 'connect_failed' 'program_failed *0x00000007'
    Assert-StandInEnds @((Get-Up), 'wait') 'connect_failed' 'program_failed *'
    Assert-StandInEnds @('say {"event":"started","contract":2}', 'wait') 'connect_failed' 'program_failed contract 2, not 1'
    Assert-StandInEnds @($startedLine, 'say hello', 'wait') 'connect_failed' 'program_failed *'
    # Not opened, so it never has the address.
    Assert-StandInEnds @($startedLine, 'open', (Get-Up -Address '198.51.100.9'), 'wait') 'address_not_allowed' '*'
    Assert-StandInEnds @($startedLine, 'open', (Get-Up -Address ($serverAddress -replace '\d+$', '77')), 'wait') 'route_conflict' '*'
    Assert-StandInEnds @($startedLine, 'open', (Get-Up -Dns '127.0.0.1'), 'wait') 'dns_not_allowed' '*'
    Assert-StandInEnds @($startedLine, 'open', (Get-Up -Names 'a;b'), 'wait') 'dns_not_allowed' '*'
    Assert-StandInEnds @($startedLine, 'say {"event":"ended","why":"server_ended","logged_out":true,"message":"Closed for COOKIE","limit":"idle"}') 'connect_failed' 'server_ended'
    # The owner hears them, and no log has them.
    $server = @((Invoke-Client $alice @('sessions')).ends | Where-Object profileId -eq 'acme')[0].server
    if ($server.message -cne 'Closed for [removed]' -or $server.limit -cne 'idle') { throw "The end has '$($server.message)' and '$($server.limit)'." }
    Assert-NoTrace @('Closed for')
    Assert-CookieNowhere
}
Step 'the adapter is in use by somebody else, or is gone' {
    Set-Plan (@($startedLine, 'open', (Get-Up)) + $normalEnd)
    $path = "\\.\Global\$((Get-NetAdapter -Name $tapName).InterfaceGuid).tap"
    if (!('PassTunnelProof.Device' -as [type])) {
        Add-Type -Namespace PassTunnelProof -Name Device -MemberDefinition '[DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint how, uint flags, IntPtr template);'
    }
    $held = [PassTunnelProof.Device]::CreateFileW($path, 3221225472, 0, [IntPtr]::Zero, 3, 4, [IntPtr]::Zero)
    if ($held.IsInvalid) { throw 'This script cannot open the adapter.' }
    try { Assert-End (Connect-StandIn) 'adapter_in_use' '*' $false } finally { $held.Dispose() }
    $null = Assert-Reply (Connect-StandIn) 'connected'
    Disable-NetAdapter -Name $tapName -Confirm:$false
    try { Wait-End 'acme' 'route_lost' 15 } finally { Enable-NetAdapter -Name $tapName }
    for ($i = 0; $i -lt 40; $i++) {
        $reply = Connect-StandIn
        if ($reply.code -eq 'connected') { break }
        Start-Sleep -Milliseconds 500
    }
    Assert-Reply $reply 'connected'
    $null = Invoke-Client $alice @('disconnect')
    Wait-AllClean
}
Step 'beside OpenVPN in both orders, and which one ends first makes no difference' {
    foreach ($order in @('split', 'acme'), @('acme', 'split')) {
        foreach ($first in $order) {
            foreach ($id in $order) {
                if ($id -eq 'acme') { $null = Assert-Reply (Connect-StandIn) 'connected' }
                else { $null = Connect-Named $id }
            }
            $ids = @(Get-Sessions).profileId -join ' '
            if ($ids -cne ($order -join ' ')) { throw "The sessions are $ids." }
            $null = Assert-Traffic $alice '10.81.0' '10.99.0.1'
            $null = Disconnect-Named $first
            $last = @($order | Where-Object { $_ -ne $first })[0]
            if ($last -eq 'split') { $null = Assert-Traffic $alice '10.81.0' '10.99.0.1' }
            elseif (@(Find-NetRoute -RemoteIPAddress '10.73.1.1')[0].InterfaceIndex -ne $tapIndex) { throw 'The routes of the one that is left are gone.' }
            $null = Disconnect-Named $last
            Wait-AllClean
        }
    }
}

# ---------------------------------------------------------------- with the real program

if (!$Program) { $notShown.Add('all that needs the real program'); return }
Stop-Service $serviceName
Remove-Item -LiteralPath $connectDir -Recurse
Copy-Item -LiteralPath $Program -Destination $connectDir -Recurse
Invoke-Tool "$system32\icacls.exe" $connectDir /setowner '*S-1-5-32-544' /T
Start-OurService

# As the app does it: as the user, with the real program. The cookie. The server's key is given, so the certificate does not matter.
function Get-Cookie([int]$Port, [string]$Address = $serverAddress) {
    $process = Start-As $alice $connectExe @('signin') -KeepsInput
    $process.StandardInput.NewLine = "`n"
    foreach ($line in 'protocol=anyconnect', "host=$Address", "port=$Port", 'username=alice', "password=$password", "pin=$pin", '') { $process.StandardInput.WriteLine($line) }
    $process.StandardInput.Flush()
    $output = Wait-Output $process
    $events = $output -split '\r?\n' | Where-Object { $_.StartsWith('{"event"') } | ForEach-Object { ConvertFrom-Json $_ }
    $signedIn = $events | Where-Object event -eq 'signed_in'
    if (!$signedIn) { throw "No sign-in: $(($events | Where-Object event -eq 'ended' | ConvertTo-Json -Compress))." }
    $cookies.Add($signedIn.cookie)
    $signedIn.cookie
}

# The page behind the tunnel, and that it was asked for through it.
function Assert-Behind($Reply, [string]$Address) {
    $null = Wait-ServerLink
    $body = Wait-Output (Start-As $alice "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', "http://${Address}:18080/"))
    if ($body -cne "token=$Token;source=$($Reply.tunnel.address)") { throw "No token from $Address through the tunnel." }
    "token from $Address at $($Reply.tunnel.address)"
}

$servers = @{ 'ac-split' = 4431; 'ac-full' = 4432; 'ac-names' = 4433; 'ac-bad' = 4434; 'ac-loop' = 4435 }
function Connect-Real([string]$Id, [string]$Address = $serverAddress) { Connect-AnyConnect $Id $servers[$Id] (Get-Cookie $servers[$Id] $Address) $Address }

function Assert-Split($Reply) {
    Assert-Behind $Reply '10.73.0.80'
    Assert-Name "$(New-Label).corp.example" '10.73.0.80' 'ac-split'
}

Step 'ocserv, a split tunnel: a network, a network past it, and names' {
    $reply = Connect-Real 'ac-split'
    Assert-Reply $reply 'connected'
    Assert-Told $reply '10.71.0.*; 10.73.0.0/16 10.71.0.0/24; 10.73.0.53; corp.example; 10.73.9.0/24'
    Assert-Split $reply
    if (@(Find-NetRoute -RemoteIPAddress '10.73.9.1')[0].InterfaceIndex -ne $uplink.ifIndex) { throw 'The network past the tunnel goes into it.' }
    Assert-Name "$(New-Label).proof.example" '192.0.2.99' 'decoy'
    Assert-CookieNowhere
    Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    Wait-AllClean
    Assert-AllUndone
}
Step 'ocserv, split DNS: only its names' {
    $reply = Connect-Real 'ac-names'
    Assert-Reply $reply 'connected'
    Assert-Told $reply '10.75.0.*; 10.74.0.0/16 10.75.0.0/24; 10.74.0.53; corp.example names.proof.example; '
    Assert-Name "$(New-Label).corp.example" '10.74.0.53' 'ac-names'
    Assert-Name "$(New-Label).names.proof.example" '192.0.2.96' 'ac-names'
    Assert-Name "$(New-Label).proof.example" '192.0.2.99' 'decoy'
    $null = Invoke-Client $alice @('disconnect')
    Assert-AllUndone
}
foreach ($way in @{ Address = $serverAddress; Text = 'in the network of this computer' }, @{ Address = '10.90.0.1'; Text = 'behind a gateway' }) {
    Step "ocserv, a full tunnel to a server $($way.Text)" {
        $cookie = Get-Cookie $servers['ac-full'] $way.Address
        "route for broadcasts: $(Get-Broadcast)"
        Invoke-WithFullTunnel {
            $reply = Connect-AnyConnect 'ac-full' $servers['ac-full'] $cookie $way.Address
            Assert-Reply $reply 'connected'
            # The way to the server is no default route here, so the service asks Windows for the one that it uses. A second one at the adapter of WSL cannot be tried: that lost its addresses then (run 51779774139).
            $past = @(Get-NetRoute -DestinationPrefix '203.0.113.0/24')
            if ($past.Count -ne 1 -or $past[0].InterfaceIndex -ne $uplink.ifIndex -or $past[0].NextHop -cne $uplink.NextHop) { throw "The network past the tunnel goes to $($past.NextHop), adapter $($past.InterfaceIndex)." }
            "with the tunnel: $(Get-Broadcast)"
            Assert-Told $reply '10.72.0.*; 0.0.0.0/0; 10.72.1.53; ; 203.0.113.0/24'
            Assert-Behind $reply '198.51.100.8'
            Assert-Name "$(New-Label).proof.example" '198.51.100.8' 'ac-full'
            if (Test-DnsServer $serverAddress) { throw 'Another DNS server answers past the tunnel.' }
            $page = Get-PlainPage '[fd77:77::1]:18082'
            if ($page -ceq 'plain') { throw 'IPv6 goes around the tunnel.' }
            "IPv6 past the tunnel: $page"
        }
        Wait-AllClean
        "after it: $(Get-Broadcast)"
        Assert-AllUndone
        if ((Get-PlainPage '[fd77:77::1]:18082') -cne 'plain') { throw 'The page over IPv6 is not there without a tunnel either, so this shows nothing.' }
    }
}
Step 'ocserv beside OpenVPN, in both orders' {
    foreach ($order in @('split', 'ac-names'), @('ac-names', 'valid'), @('valid', 'ac-split')) {
        $replies = @{}
        foreach ($id in $order) { if ($servers[$id]) { $replies[$id] = Connect-Real $id; $null = Assert-Reply $replies[$id] 'connected' } else { $null = Connect-Named $id } }
        foreach ($id in $order) {
            switch -CaseSensitive ($id) {
                'split' { $null = Assert-Traffic $alice '10.81.0' '10.99.0.1' }
                'valid' { $null = Assert-Traffic $alice }
                'ac-split' { $null = Assert-Split $replies[$id] }
                # The first of the two has the names that both want.
                'ac-names' { $null = Assert-Name "$(New-Label).names.proof.example" '192.0.2.96' 'ac-names' }
            }
        }
        $null = Disconnect-Named $order[0]
        if ($order[1] -eq 'valid') { $null = Assert-Traffic $alice } elseif ($order[1] -eq 'ac-split') { $null = Assert-Split $replies['ac-split'] }
        else { $null = Assert-Name "$(New-Label).names.proof.example" '192.0.2.96' 'ac-names' }
        $null = Invoke-Client $alice @('disconnect')
        Wait-AllClean
        "$($order -join ', ')"
    }
    Assert-AllUndone
}
foreach ($order in @('full', 'ac-split'), @('ac-names', 'full'), @('ac-full', 'split'), @('split', 'ac-full')) {
    Step "beside a full tunnel: $($order[0]), then $($order[1])" {
        # Signed in before, because the server is reached past the tunnel only by the program of the service.
        $signIns = @{}
        foreach ($id in $order) { if ($servers[$id]) { $signIns[$id] = Get-Cookie $servers[$id] } }
        Invoke-WithFullTunnel {
            $replies = @{}
            foreach ($id in $order) {
                if ($servers[$id]) { $replies[$id] = Connect-AnyConnect $id $servers[$id] $signIns[$id]; $null = Assert-Reply $replies[$id] 'connected' } else { $null = Connect-Named $id }
            }
            foreach ($id in $order) {
                switch -CaseSensitive ($id) {
                    'full' { $null = Assert-Traffic $alice '10.82.0' '198.51.100.7' }
                    'split' { $null = Assert-Traffic $alice '10.81.0' '10.99.0.1' }
                    'ac-split' { $null = Assert-Behind $replies[$id] '10.73.0.80' }
                    'ac-names' { $null = Assert-Name "$(New-Label).names.proof.example" '192.0.2.96' 'ac-names' }
                    'ac-full' { $null = Assert-Behind $replies[$id] '198.51.100.8' }
                }
            }
            if ((Get-PlainPage '[fd77:77::1]:18082') -ceq 'plain') { throw 'IPv6 goes around the tunnel.' }
            'both work, and IPv6 does not go around'
        }
        Wait-AllClean
        Assert-AllUndone
    }
}
Step 'the server lets the connection go: it comes back with the same session, and the routes stay' {
    $reply = Connect-Real 'ac-split'
    $null = Assert-Reply $reply 'connected'
    $program = (Get-ConnectProgram).Id
    Invoke-Linux pkill -KILL -f ocserv-worker
    $saw = $false
    for ($i = 0; $i -lt 100 -and !$saw; $i++) {
        $saw = [bool](Invoke-Client $alice @('status')).reconnecting
        if (@(Find-NetRoute -RemoteIPAddress '10.73.1.1')[0].InterfaceIndex -ne $tapIndex) { throw 'The route went.' }
    }
    if ($saw) { 'the status said that it is on its way back' } else { 'it was back before the status could say so' }
    for ($i = 0; $i -lt 60 -and (Invoke-Client $alice @('status')).reconnecting; $i++) { Start-Sleep 1 }
    $log = Get-Content -LiteralPath (Join-Path $stateDir 'connect.log') -Raw
    foreach ($event in '"reconnecting"', '"reconnected"') { if (!$log.Contains($event)) { throw "The program did not say $event." } }
    if ((Get-ConnectProgram).Id -ne $program) { throw 'It is another program.' }
    Assert-Split $reply
}
Step 'the server ends it: the app hears that, and the session is worth nothing any more' {
    Invoke-Linux occtl -s /run/ac-split-occtl.socket disconnect user alice
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (@(Get-Sessions).Count) { if ($clock.Elapsed.TotalSeconds -gt 120) { throw 'It is still there.' }; Start-Sleep -Milliseconds 300 }
    $end = @((Invoke-Client $alice @('sessions')).ends | Where-Object profileId -ceq 'ac-split')[-1]
    if ($end.reason -cnotin 'server_ended', 'session_refused') { throw "It ended with $($end.reason)." }
    "$($end.reason) after $($clock.Elapsed.TotalSeconds.ToString('0.0')) s$($end.server ? ", the server said: $($end.server.message)" : '')"
    Wait-AllClean
}
Step 'a session that is over: the server does not know it any more' {
    $cookie = Get-Cookie 4431
    $null = Assert-Reply (Connect-AnyConnect 'ac-split' 4431 $cookie) 'connected'
    $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    Wait-AllClean
    Assert-End (Connect-AnyConnect 'ac-split' 4431 $cookie) 'connect_failed' 'session_refused*' $true
    # One that never was a session of this server. It says something else then.
    $reply = Connect-AnyConnect 'ac-split' 4431 ('webvpn=' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).Replace('+', 'a').Replace('/', 'b'))
    if ($reply.code -cne 'connect_failed' -or $reply.reason -cnotin 'session_refused', 'server_refused' -or !$reply.signInSent) { throw "It says $($reply.code) $($reply.reason)." }
    "$($reply.reason): $($reply.server.message)"
    Wait-AllClean
}
Step 'another key than at the sign-in: the cookie is not sent, and still works' {
    $cookie = Get-Cookie 4431
    $other = 'pin-sha256:' + [Convert]::ToBase64String([byte[]]::new(32))
    $reply = Connect-AnyConnect 'ac-split' 4431 $cookie $serverAddress $other
    Assert-End $reply 'connect_failed' 'key_changed*' $false
    if ($reply.server.pin -cne $pin) { throw "The key that was seen is '$($reply.server.pin)'." }
    $reply = Connect-AnyConnect 'ac-split' 4431 $cookie
    $null = Assert-Reply $reply 'connected'
    Assert-Split $reply
    $null = Invoke-Client $alice @('disconnect')
    Wait-AllClean
}
Step 'nobody at the address: the cookie can be used again' {
    $cookie = Get-Cookie 4431
    Assert-End (Connect-AnyConnect 'ac-split' 4439 $cookie) 'connect_failed' 'no_connection*' $false
    $null = Assert-Reply (Connect-AnyConnect 'ac-split' 4431 $cookie) 'connected'
    $null = Invoke-Client $alice @('disconnect')
    Wait-AllClean
}
Step 'the real program is killed, and then the service' {
    $null = Assert-Reply (Connect-Real 'ac-split') 'connected'
    (Get-ConnectProgram).Kill()
    Wait-End 'ac-split' 'program_failed' 10
    Wait-AllClean
    $null = Assert-Reply (Connect-Real 'ac-split') 'connected'
    $service = Get-ServiceEntry
    Stop-Process -Id $service.ProcessId -Force
    $null = Wait-Service Running $service.ProcessId
    Wait-AllClean
    Assert-AllUndone
}
Step 'a server with bad settings gets only what it may have' {
    $reply = Connect-Real 'ac-bad'
    Assert-Reply $reply 'connected'
    Assert-Told $reply '10.76.0.*; 10.73.0.0/16 10.76.0.0/24; 10.73.0.53; corp.example; '
    foreach ($item in $reply.leftOut) { "left out: $item" }
    if (@(Find-NetRoute -RemoteIPAddress $serverAddress)[0].InterfaceIndex -ne $wslIndex) { throw 'The server is asked through its own tunnel.' }
    Assert-Behind $reply '10.73.0.80'
    $null = Invoke-Client $alice @('disconnect')
    Wait-AllClean
    Assert-End (Connect-Real 'ac-loop') 'dns_not_allowed' '*127.0.0.1*' $true
    Wait-AllClean
    Assert-AllUndone
}
if ($AppCore) {
    # The app looks for the program beside itself, as it is installed.
    Copy-Item -LiteralPath $Program -Destination (Join-Path $appDir 'connect') -Recurse
    Step 'the app itself: signs in, trusts a key, makes a code, chooses a group, beside OpenVPN, and comes back by itself' {
        Invoke-AppReconnect $alice 'anyconnect' "$serverAddress $pin $profileDir"
        if (Get-ConnectProgram) { throw 'passtunnel-connect.exe is left.' }
        Wait-AllClean
        $known = @($password, 'GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ')
        Assert-NoTrace $known
    }
} else { $notShown.Add('the app with AnyConnect') }
Step 'the server is gone for good' {
    $null = Assert-Reply (Connect-Real 'ac-split') 'connected'
    # It keeps its port and says nothing.
    Invoke-Linux pkill -STOP ocserv
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Wait-End 'ac-split' 'server_lost' 300
    } finally { Invoke-Linux pkill -CONT ocserv }
    "after $($clock.Elapsed.TotalSeconds.ToString('0')) s"
    Wait-AllClean
    Assert-AllUndone
}
Step 'no cookie is in a file of the service or on a command line' { Assert-CookieNowhere; "$($cookies.Count) cookies" }
