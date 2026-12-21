[CmdletBinding()]
param()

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

function Write-Evidence([string]$Text) {
    $Text | Tee-Object -FilePath $evidence -Append | Out-Host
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
        "suffix $($_.InterfaceIndex) $($_.ConnectionSpecificSuffix)"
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

function Test-Probe([string]$Phase, [bool]$Connected, [int]$ExpectedRequests) {
    if ($serverProcess.HasExited) { throw "WSL server exited before $Phase." }
    $body = Join-Path $proofRoot 'response.txt'
    # A timeout after TCP connected is not a negative control.
    $connections = & curl.exe -q --noproxy '*' --max-time 5 --silent --output $body --write-out '%{num_connects}' http://10.77.0.1:18080/
    $code = $LASTEXITCODE
    if ($serverProcess.HasExited) { throw "WSL server exited during $Phase." }
    $requests = @(Invoke-Linux cat "$linuxRoot/requests")
    Write-Evidence "$Phase curl exit $code, TCP connections $connections, server tun0 peers [$($requests -join ', ')]"
    if ($requests.Count -ne $ExpectedRequests -or @($requests | Where-Object { $_ -ne '10.77.0.2' }).Count) {
        throw "Unexpected server request history during $Phase."
    }
    if ($Connected) {
        if ($code -ne 0 -or (Get-Content -Raw $body).Trim() -cne "token=$token;source=10.77.0.2") {
            throw "Tunnel response failed during $Phase."
        }
    } elseif ($code -notin 7,28 -or $connections -ne '0') {
        throw "Expected a failed TCP connection during $Phase."
    }
}

function Invoke-Trial([string]$Mode, [int]$PriorRequests) {
    $baseline = @(Get-NetworkSnapshot)
    Test-Probe "Before $Mode trial" $false $PriorRequests
    $clientLog = Join-Path $proofRoot "client-$Mode.log"
    $eventName = "Global\TunnelProof-$([guid]::NewGuid())"
    $signal = [Threading.EventWaitHandle]::new($false, 'ManualReset', $eventName)
    $client = $null
    try {
        $arguments = '--config "{0}" --log "{1}" --service {2} 0' -f $clientProfile, $clientLog, $eventName
        $client = Start-Process $openvpn -ArgumentList $arguments -PassThru
        Write-Evidence "Started $Mode trial with client PID $($client.Id)"
        $ready = $false
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep 1
            if ($client.HasExited -or $serverProcess.HasExited) { break }
            if ((Test-Path $clientLog) -and (Select-String -Path $clientLog -SimpleMatch 'Initialization Sequence Completed' -Quiet)) {
                $ready = $true
                break
            }
        }
        if (!$ready) { throw "Connection failed. See client-$Mode.log and server.log." }
        Show-TunnelDriver
        Test-Probe "Connected ($Mode)" $true ($PriorRequests + 1)
        if ($client.HasExited) { throw 'Client exited before disconnect.' }
        if ($Mode -eq 'graceful') {
            $null = $signal.Set()
        } else {
            $client.Kill()
        }
        if (!$client.WaitForExit(15000)) { throw "Client survived $Mode stop." }
        Write-Evidence "$Mode stop exited with code $($client.ExitCode)"
        $deadline = [datetime]::UtcNow.AddSeconds(15)
        do {
            Start-Sleep 1
            $changes = @(Compare-Object $baseline @(Get-NetworkSnapshot))
        } while ($changes.Count -and [datetime]::UtcNow -lt $deadline)
        Write-Evidence "$Mode network differences: $($changes.Count) (=> added, <= removed)"
        foreach ($change in $changes) {
            Write-Evidence "$Mode finding $($change.SideIndicator) $($change.InputObject)"
        }
        Test-Probe "After $Mode stop" $false ($PriorRequests + 1)
        if ($Mode -eq 'graceful' -and ($changes.Count -or $client.ExitCode -ne 0)) {
            throw 'Graceful disconnect failed to exit cleanly or restore the network baseline.'
        }
    } finally {
        $signal.Dispose()
        if ($client -and !$client.HasExited) {
            $client.Kill()
            if (!$client.WaitForExit(10000)) { throw 'Emergency client cleanup failed.' }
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
    Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends openvpn openssl python3 iproute2'
    Invoke-Linux dpkg-query -W openvpn openssl python3 | ForEach-Object { Write-Evidence $_ }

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

    Invoke-Trial graceful 0
    Invoke-Trial kill 1
} finally {
    if (Test-Path $clientProfile) { Remove-Item -LiteralPath $clientProfile -ErrorAction Continue }
    if ($imported) {
        try {
            if ($serverProcess) {
                & wsl.exe -d $distro -u root --exec cat "$linuxRoot/openvpn.log" |
                    Set-Content -Encoding utf8 (Join-Path $proofRoot 'server.log')
                if ($LASTEXITCODE -ne 0) { throw 'Could not collect the Linux server log.' }
            }
        } finally {
            & wsl.exe --terminate $distro
            & wsl.exe --unregister $distro
            if ($LASTEXITCODE -ne 0) { throw 'Failed to remove the disposable WSL server.' }
            if ($serverProcess -and !$serverProcess.WaitForExit(10000)) { throw 'WSL session remained after cleanup.' }
            Write-Evidence 'Removed the disposable WSL server and its keys.'
        }
    }
}
