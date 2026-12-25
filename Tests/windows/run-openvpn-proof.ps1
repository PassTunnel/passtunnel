[CmdletBinding()]
param(
    # PassTunnelServiceCore.dll for the privileged service.
    [Parameter(Mandatory)] [string]$Core,
    # PassTunnelAppCore.dll for the app. Without it, "anyconnect" leaves the app out.
    [string]$AppCore,
    # "anyconnect" is privileged-service-anyconnect.ps1 instead of all else, on a runner of its own.
    [ValidateSet('all', 'anyconnect')] [string]$Part = 'all',
    # The folder with passtunnel-connect.exe, for "anyconnect". Without it, only what a stand-in can show.
    [string]$Program
)

$ErrorActionPreference = 'Stop'
$proofRoot = Join-Path $env:RUNNER_TEMP 'passtunnel-openvpn-proof'
$evidence = Join-Path $proofRoot 'evidence.log'
$clientProfile = Join-Path $proofRoot 'client.ovpn'
$openvpn = Join-Path $env:ProgramFiles 'OpenVPN\bin\openvpn.exe'
$distro = "TunnelProof-$([guid]::NewGuid())"
$linuxRoot = '/tmp/passtunnel-openvpn-proof'
$sessionLog = Join-Path $proofRoot 'session.log'
$serverProcess = $null
$imported = $false
$failures = [System.Collections.Generic.List[string]]::new()
$initializationCompletedAt = $null

function Write-Evidence([string]$Text) {
    try {
        $relative = if ($null -eq $initializationCompletedAt) { 'pre-init' } else {
            (([datetime]::UtcNow - $initializationCompletedAt).TotalSeconds).ToString('0.000') + 's'
        }
        "[$relative] $Text" | Tee-Object -FilePath $evidence -Append | Out-Host
    } catch { }
}

function Invoke-Linux {
    $output = & wsl.exe -d $distro -u root --exec @args
    if ($LASTEXITCODE -ne 0) { throw "WSL failed ($LASTEXITCODE) running $args" }
    $output
}

# Only compare stable properties. Lifetimes and counters change during the test.
function Get-NetworkSnapshot {
    Get-NetAdapter -IncludeHidden | ForEach-Object {
        "adapter $($_.ifIndex) $($_.InterfaceGuid) $($_.Name) $($_.Status)"
    }
    Get-NetIPAddress | ForEach-Object {
        "address $($_.InterfaceIndex) $($_.IPAddress)/$($_.PrefixLength)"
    }
    Get-NetRoute | ForEach-Object {
        "route $($_.InterfaceIndex) $($_.DestinationPrefix) via $($_.NextHop) metric $($_.RouteMetric)"
    }
    Get-DnsClientServerAddress | ForEach-Object {
        "dns $($_.InterfaceIndex) $($_.AddressFamily) $($_.ServerAddresses -join ',')"
    }
    Get-DnsClient | ForEach-Object {
        "suffix $($_.InterfaceIndex) $($_.ConnectionSpecificSuffix) search $($_.ConnectionSpecificSuffixSearchList -join ',')"
    }
    # The rules for names (NRPT), in both places Windows keeps them.
    foreach ($place in 'SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig', 'SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig') {
        Get-ChildItem -LiteralPath "HKLM:\$place" -ErrorAction SilentlyContinue | ForEach-Object {
            "name rule $($_.Name) $($_.GetValue('Name') -join ' ') at $($_.GetValue('GenericDNSServers'))"
        }
    }
}

function Write-TrafficEvidence([string]$Phase) {
    try {
        Write-Evidence "$Phase route to 10.77.0.1"
        $addresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
            Where-Object IPAddress -eq '10.77.0.2')
        foreach ($address in $addresses) {
            Write-Evidence "$Phase address interface $($address.InterfaceIndex) $($address.IPAddress)/$($address.PrefixLength) state $($address.AddressState) skipAsSource $($address.SkipAsSource)"
            Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue |
                Where-Object InterfaceIndex -eq $address.InterfaceIndex |
                ForEach-Object { Write-Evidence "$Phase interface $($_.InterfaceIndex) $($_.Name) status $($_.Status)" }
            Get-NetAdapterStatistics -IncludeHidden -ErrorAction SilentlyContinue |
                Where-Object InterfaceIndex -eq $address.InterfaceIndex |
                ForEach-Object { Write-Evidence "$Phase counters $($_.Name) rx $($_.ReceivedBytes) tx $($_.SentBytes)" }
        }
        Get-NetNeighbor -IPAddress 10.77.0.1 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Evidence "$Phase neighbor interface $($_.InterfaceIndex) $($_.IPAddress) link $($_.LinkLayerAddress) state $($_.State)" }
        Get-NetRoute -DestinationPrefix '10.77.0.0/24' -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Evidence "$Phase route $($_.InterfaceIndex) $($_.DestinationPrefix) via $($_.NextHop) metric $($_.RouteMetric)" }
        Find-NetRoute -RemoteIPAddress 10.77.0.1 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Evidence "$Phase chosen route interface $($_.InterfaceIndex), source $($_.IPAddress), next-hop $($_.NextHop)" }
    } catch {
        Write-Evidence "$Phase Windows evidence unavailable: $($_.Exception.Message)"
    }
}

function Show-TunnelDriver {
    $addresses = @(Get-NetIPAddress -AddressFamily IPv4 | Where-Object IPAddress -eq '10.77.0.2')
    if ($addresses.Count -ne 1) { throw "Expected one 10.77.0.2 address, found $($addresses.Count)." }
    $index = $addresses[0].InterfaceIndex
    $adapter = @(Get-CimInstance Win32_NetworkAdapter -Filter "InterfaceIndex = $index")
    if ($adapter.Count -ne 1 -or !$adapter[0].PNPDeviceID) { throw "Cannot identify adapter $index." }
    $service = $adapter[0].ServiceName
    $deviceId = $adapter[0].PNPDeviceID
    $driver = @(Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass = 'NET'" |
        Where-Object DeviceID -eq $deviceId)
    if ($driver.Count -ne 1) { throw "Cannot identify driver for $service on adapter $index." }
    $driver = $driver[0]
    Write-Evidence "10.77.0.2 interface $index, $($driver.DeviceName), service $service, version $($driver.DriverVersion), signed $($driver.IsSigned), signer $($driver.Signer)"
    if (!$driver.IsSigned -or !$driver.Signer) { throw "No signed driver evidence for $service." }
    switch ($service) {
        'ovpn-dco' { Write-Evidence 'Active driver: DCO' }
        'tap0901'  { Write-Evidence 'Active driver: TAP (DCO was not exercised)' }
        default    { throw "Unrecognized active tunnel driver $service." }
    }
}

function Test-Probe([string]$Phase, [bool]$Connected) {
    if ($serverProcess.HasExited) { throw "WSL server exited before $Phase." }
    $body = Join-Path $proofRoot 'response.txt'
    $requestsBefore = @(Invoke-Linux cat "$linuxRoot/requests")
    # A timeout after TCP connected is not a negative control.
    $started = [datetime]::UtcNow
    $code = 28
    $connections = '0'
    for ($attempt = 1; $attempt -le 10; $attempt++) {
        Write-TrafficEvidence "$Phase attempt $attempt before"
        $connections = & curl.exe -q --noproxy '*' --connect-timeout 1 --max-time 1 --silent --output $body --write-out '%{num_connects}' http://10.77.0.1:18080/
        $code = $LASTEXITCODE
        Write-TrafficEvidence "$Phase attempt $attempt after"
        $attemptRequests = @(Invoke-Linux cat "$linuxRoot/requests")
        if ($code -eq 0 -or !$Connected -or $attemptRequests.Count -gt $requestsBefore.Count) { break }
        Start-Sleep -Milliseconds 500
    }
    $elapsed = (([datetime]::UtcNow - $started).TotalSeconds).ToString('0.0')
    if ($serverProcess.HasExited) { throw "WSL server exited during $Phase." }
    $requests = @(Invoke-Linux cat "$linuxRoot/requests")
    Write-Evidence "$Phase curl exit $code, TCP connections $connections, elapsed ${elapsed}s, server tun0 peers [$($requests -join ', ')]"
    $requestDelta = $requests.Count - $requestsBefore.Count
    $expectedDelta = if ($Connected) { 1 } else { 0 }
    $newRequests = if ($requestDelta -gt 0) { @($requests | Select-Object -Skip $requestsBefore.Count) } else { @() }
    if ($requestDelta -ne $expectedDelta -or @($newRequests | Where-Object { $_ -ne '10.77.0.2' }).Count) {
        throw "Unexpected server request history during $Phase (delta $requestDelta, expected $expectedDelta)."
    }
    if ($Connected) {
        if ($code -ne 0 -or (Get-Content -Raw $body).Trim() -cne "token=$token;source=10.77.0.2") {
            throw "Tunnel response failed during $Phase."
        }
    } elseif ($code -notin 7,28 -or $connections -ne '0') {
        throw "Expected a failed TCP connection during $Phase."
    }
}

function Invoke-Trial([string]$Mode, [bool]$ExplicitExitNotify = $false) {
    $baseline = @(Get-NetworkSnapshot)
    $clientLog = Join-Path $proofRoot "client-$Mode.log"
    $eventName = "Global\TunnelProof-$([guid]::NewGuid())"
    $signal = [Threading.EventWaitHandle]::new($false, 'ManualReset', $eventName)
    $client = $null
    $ready = $false
    $phaseFailed = $false
    try {
        try { Test-Probe "Before $Mode trial" $false } catch { $phaseFailed = $true; Write-Evidence "Before $Mode probe failed: $($_.Exception.Message)" }
        $notify = if ($ExplicitExitNotify) { ' --explicit-exit-notify 1' } else { '' }
        $arguments = '--config "{0}" --log "{1}"{3} --service {2} 0' -f $clientProfile, $clientLog, $eventName, $notify
        $client = Start-Process $openvpn -ArgumentList $arguments -PassThru
        Write-Evidence "Started $Mode trial with client PID $($client.Id), explicit-exit-notify=$ExplicitExitNotify"
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep 1
            if ($client.HasExited -or $serverProcess.HasExited) { break }
            if ((Test-Path $clientLog) -and (Select-String -Path $clientLog -SimpleMatch 'Initialization Sequence Completed' -Quiet)) {
                $initializationCompletedAt = [datetime]::UtcNow
                Write-Evidence "$Mode Initialization Sequence Completed"
                $ready = $true
                break
            }
        }
        if (!$ready) { throw "Connection failed. See client-$Mode.log and server.log." }
        Show-TunnelDriver
        try { Test-Probe "Connected ($Mode)" $true } catch { $phaseFailed = $true; Write-Evidence "Connected $Mode probe failed: $($_.Exception.Message)" }
        if ($Mode -like 'kill*') { $client.Kill() } else { $null = $signal.Set() }
        if (!$client.WaitForExit(15000)) { throw "Client survived $Mode stop." }
        Write-Evidence "$Mode stop exited with code $($client.ExitCode)"
        $deadline = [datetime]::UtcNow.AddSeconds(15)
        do {
            Start-Sleep 1
            $changes = @(Compare-Object $baseline @(Get-NetworkSnapshot))
        } while ($changes.Count -and [datetime]::UtcNow -lt $deadline)
        Write-Evidence "$Mode network differences: $($changes.Count) (=> added, <= removed)"
        foreach ($change in $changes) { Write-Evidence "$Mode finding $($change.SideIndicator) $($change.InputObject)" }
        try { Test-Probe "After $Mode stop" $false } catch { $phaseFailed = $true; Write-Evidence "After $Mode probe failed: $($_.Exception.Message)" }
        if ($Mode -notlike 'kill*' -and ($changes.Count -or $client.ExitCode -ne 0)) { throw "$Mode disconnect did not exit cleanly or restore the network baseline." }
        if ($phaseFailed) { throw "$Mode probe assertions failed." }
    } finally {
        $signal.Dispose()
        if ($client -and !$client.HasExited) {
            $client.Kill()
            if (!$client.WaitForExit(10000)) { Write-Evidence "Emergency cleanup failed for $Mode" }
        }
    }
}

try {
    $image = 'ubuntu-base-24.04.5-base-amd64.tar.gz'
    $archive = Join-Path $proofRoot $image
    # Published in SHA256SUMS alongside the release.
    $digest = 'e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86'
    Write-Evidence "Importing $image into WSL2"
    Invoke-WebRequest "https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/$image" -OutFile $archive -TimeoutSec 180
    if ((Get-FileHash $archive -Algorithm SHA256).Hash -ne $digest) { throw 'Ubuntu Base checksum mismatch.' }
    & wsl.exe --import $distro (Join-Path $proofRoot 'linux') $archive --version 2
    if ($LASTEXITCODE -ne 0) { throw "WSL2 import failed ($LASTEXITCODE)." }
    $imported = $true
    $kernel = Invoke-Linux uname -r
    Write-Evidence "WSL kernel $kernel"
    if ($kernel -notmatch 'microsoft-standard') { throw 'Expected a WSL2 kernel.' }
    Write-Evidence 'Installing Linux server prerequisites'
    Invoke-Linux apt-get -o Acquire::Retries=3 -o APT::Update::Error-Mode=any update -qq
    Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends openvpn ocserv openssl python3 iproute2 tcpdump'
    # For the last step of the service's proof, which does without it if need be. Now, because later the runner's DNS server is a decoy, and
    # apt-get then went on asking for 46 minutes.
    if ($Part -eq 'all') {
        Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive timeout -k 10 240 apt-get install -y -qq --no-install-recommends freerdp3-x11 xvfb xauth >/dev/null 2>&1 && echo Remote Desktop client installed || echo No Remote Desktop client' |
            ForEach-Object { Write-Evidence $_ }
    }
    Invoke-Linux dpkg-query -W openvpn ocserv openssl python3 iproute2 tcpdump | ForEach-Object { Write-Evidence $_ }

    $shell = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'wsl-server.sh'))
    [IO.File]::WriteAllText((Join-Path $proofRoot 'wsl-server.sh'), $shell.Replace("`r`n", "`n"))
    $serverProcess = Start-Process wsl.exe -WorkingDirectory $proofRoot -ArgumentList "-d $distro -u root --exec /bin/bash ./wsl-server.sh" -PassThru -RedirectStandardOutput $sessionLog -RedirectStandardError (Join-Path $proofRoot 'server.log.err')
    $ready = $false
    for ($i = 0; $i -lt 45; $i++) {
        Start-Sleep 1
        if ($serverProcess.HasExited) { break }
        & wsl.exe -d $distro -u root --exec test -f "$linuxRoot/ready"
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
    }
    if (!$ready) { throw 'WSL server or tunnel listener failed to start. See server.log and server.log.err.' }
    $route = Invoke-Linux ip -4 route get 1.1.1.1
    if (($route -join ' ') -notmatch '\bsrc ([0-9.]+)') { throw 'Cannot determine WSL IPv4 address.' }
    $wslAddress = $Matches[1]
    Write-Evidence "WSL server ready on $wslAddress"
    $token = Invoke-Linux cat "$linuxRoot/token"
    $ca = (Invoke-Linux cat "$linuxRoot/ca.crt") -join "`n"
    $cert = (Invoke-Linux cat "$linuxRoot/client.crt") -join "`n"
    $key = (Invoke-Linux cat "$linuxRoot/client.key") -join "`n"
    @"
client
dev tun
proto udp4
remote $wslAddress 11940
nobind
persist-key
persist-tun
remote-cert-tls server
data-ciphers AES-256-GCM:AES-128-GCM
verb 4
<ca>
$ca
</ca>
<cert>
$cert
</cert>
<key>
$key
</key>
"@ | Set-Content -Encoding ascii $clientProfile

    # The privileged service, against the same server. It must leave the network as it was.
    try {
        & (Join-Path $PSScriptRoot 'run-privileged-service-proof.ps1') -ProfilePath $clientProfile -Token $token -Core $Core -AppCore $AppCore -Part $Part -Program $Program
    } catch {
        $failures.Add("privileged service phase failed: $($_.Exception.Message)")
        Write-Evidence "privileged service phase failed: $($_.Exception.Message)"
    }

    foreach ($trial in @(
        @{ Name = 'graceful'; Notify = $false },
        @{ Name = 'graceful-notify'; Notify = $true },
        @{ Name = 'reconnect-1'; Notify = $false },
        @{ Name = 'reconnect-2'; Notify = $false },
        @{ Name = 'kill'; Notify = $false }
    )) {
        if ($Part -ne 'all') { break }
        try { Invoke-Trial $trial.Name $trial.Notify }
        catch {
            $message = "$($trial.Name) phase failed: $($_.Exception.Message)"
            $failures.Add($message)
            Write-Evidence $message
        }
    }
} finally {
    if (Test-Path $clientProfile) { Remove-Item -LiteralPath $clientProfile -ErrorAction Continue }
    if ($imported) {
        try {
            if ($serverProcess) {
                try {
                    & wsl.exe -d $distro -u root --exec cat "$linuxRoot/openvpn.log" |
                        Set-Content -Encoding utf8 (Join-Path $proofRoot 'server.log')
                    if ($LASTEXITCODE -ne 0) { Write-Evidence 'Could not collect the Linux server log.' }
                } catch { Write-Evidence "Linux server log unavailable: $($_.Exception.Message)" }
                foreach ($name in 'sign-in-server.log', 'token-server.log', 'split-server.log', 'full-server.log', 'hostile-server.log',
                    'loopback-dns-server.log', 'narrow-server.log', 'app-server.log', 'tcp-server.log', 'overlap-server.log', 'second-full-server.log', 'greedy-server.log', 'much-server.log', 'leans-server.log', 'ac-split-server.log', 'ac-full-server.log', 'ac-names-server.log', 'ac-bad-server.log', 'ac-loop-server.log', 'sign-ins', 'dns-queries', 'first-packets', 'links') {
                    & wsl.exe -d $distro -u root --exec cat "$linuxRoot/$name" |
                        Set-Content -Encoding utf8 (Join-Path $proofRoot "$($name -replace '\.log$', '').log")
                }
                try {
                    & wsl.exe -d $distro -u root --exec cat "$linuxRoot/status.log" |
                        Set-Content -Encoding utf8 (Join-Path $proofRoot 'status.log')
                } catch { Write-Evidence "Linux status log unavailable: $($_.Exception.Message)" }
                try {
                    & wsl.exe -d $distro -u root --exec cat "$linuxRoot/packets.log" |
                        Set-Content -Encoding utf8 (Join-Path $proofRoot 'packets.log')
                } catch { Write-Evidence "Linux packet capture unavailable: $($_.Exception.Message)" }
            }
        } finally {
            & wsl.exe --terminate $distro
            & wsl.exe --unregister $distro
            if ($LASTEXITCODE -ne 0) { throw 'Failed to remove the disposable WSL server.' }
            if ($serverProcess -and !$serverProcess.WaitForExit(10000)) { throw 'WSL session remained after cleanup.' }
            Write-Evidence 'Removed the disposable WSL server and its keys.'
        }
    }
    if ($failures.Count) { throw ("Tunnel proof failures:`n" + ($failures -join "`n")) }
}
