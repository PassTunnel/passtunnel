# Proves the privileged service in windows/PassTunnel.Service (docs/WINDOWS_PRIVILEGED_SERVICE.md) on a disposable Windows
# runner, with the clients in privileged-service/. Called by run-openvpn-proof.ps1, whose Write-Evidence, Get-NetworkSnapshot,
# Invoke-Linux, $distro, $linuxRoot and $proofRoot it uses. No password or code is ever written to the evidence.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$ProfilePath,
    [Parameter(Mandatory)] [string]$Token,
    # PassTunnelServiceCore.dll with the Swift runtime linked in.
    [Parameter(Mandatory)] [string]$Core,
    # PassTunnelAppCore.dll, the same way. Without it, "anyconnect" leaves the app out.
    [string]$AppCore,
    # See run-openvpn-proof.ps1.
    [ValidateSet('all', 'anyconnect')] [string]$Part = 'all',
    [string]$Program
)
$ErrorActionPreference = 'Stop'

$serviceName = 'PassTunnel'
$groupName = 'PassTunnel Users'
$adapterName = 'PassTunnel'
$pipeName = 'ProtectedPrefix\Administrators\PassTunnel'
# For who was added to the group since the last sign-in.
$newMembersPipe = 'ProtectedPrefix\Administrators\PassTunnelNewMembers'
$controlPipe = 'ProtectedPrefix\Administrators\PassTunnelControl'
$installDir = Join-Path $env:ProgramFiles 'PassTunnel'
$toolDir = Join-Path $env:ProgramFiles 'PassTunnelProofTools'
$stateDir = Join-Path $installDir 'state'
$serviceExe = Join-Path $installDir 'PassTunnel.Service.exe'
$installedCore = Join-Path $installDir 'PassTunnelServiceCore.dll'
$exe = Join-Path $toolDir 'PassTunnel.Service.Tests.exe'
$appDir = Join-Path $toolDir 'app'
$appChecks = Join-Path $appDir 'PassTunnel.App.Checks.exe'
$openvpnBin = Join-Path $env:ProgramFiles 'OpenVPN\bin'
$system32 = [Environment]::SystemDirectory
$profileDir = Join-Path $proofRoot 'service-profiles'
$junctionTarget = Join-Path $proofRoot 'service-junction-target'
$otherProfile = Join-Path $proofRoot 'service-other.ovpn'
$otherLog = Join-Path $proofRoot 'service-other-current.log'
$plantedElsewhere = Join-Path $env:ProgramData 'PassTunnel'
$computer = [ADSI]"WinNT://$env:COMPUTERNAME,computer"
$users = [System.Collections.Generic.List[object]]::new()
$problems = [System.Collections.Generic.List[string]]::new()
$unrelated = $null
$adapterCreated = $false
# With one adapter there is one connection. The others are there only for the steps with several.
$moreAdapters = 'PassTunnel 2', 'PassTunnel 3', 'PassTunnel 4'
$moreCreated = [System.Collections.Generic.List[string]]::new()
$recordKey = 'HKLM:\SOFTWARE\PassTunnel'
$recordMade = $false
$oldDnsServers = [ordered]@{}
$testRoute = $null
$testAddress = $null
$nameRules = 'HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig'
$policyRules = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig'
$policyCreated = $null
$remoteDesktop = $null
# When the step that is running has to be over. $null: every program has a limit of its own only.
$stepEnds = $null
$notShown = [System.Collections.Generic.List[string]]::new()
$ruleCreated = $null
# If the service fails to, so that Windows does not go on asking a server that is gone. It should never find anything.
$removeNameRules = "Get-ChildItem -LiteralPath '$nameRules', '$policyRules' -ErrorAction SilentlyContinue | Where-Object PSChildName -like 'PassTunnel-*' | " +
    "Remove-Item -Recurse -Force; & '$system32\sc.exe' control Dnscache paramchange | Out-Null; Clear-DnsClientCache"

# What the service and OpenVPN said last, so that the evidence alone explains a failure.
function Write-LogTail {
    foreach ($name in 'service.log', 'openvpn.log', 'openvpn-2.log', 'openvpn-3.log', 'openvpn-4.log', 'connect.log') {
        $path = Join-Path $stateDir $name
        if (!(Test-Path -LiteralPath $path)) { if ($name -notlike 'openvpn-*' -and $name -ne 'connect.log') { Write-Evidence "  no $name" }; continue }
        try { Get-Content -LiteralPath $path -Tail 15 | ForEach-Object { Write-Evidence "  ${name}: $_" } }
        catch { Write-Evidence "  ${name}: $($_.Exception.Message)" }
    }
}

function Step([string]$Title, [scriptblock]$Body) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        $detail = (& $Body) -join '; '
        $result = $detail.StartsWith('NOT SHOWN') ? 'service' : 'service PASS'
        Write-Evidence "$result ${Title}: $detail ($($clock.Elapsed.TotalSeconds.ToString('0.0'))s)"
    } catch {
        $problems.Add("${Title}: $($_.Exception.Message)")
        Write-Evidence "service FAIL ${Title}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
        Write-LogTail
        # So that the next step does not fail for this one's session.
        if ($Part -eq 'anyconnect') { try { $null = Invoke-Client $alice @('disconnect') } catch { Write-Evidence "  and it could not be disconnected: $($_.Exception.Message)" } }
    }
}

function Invoke-Tool([string]$File) {
    $output = & $File @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$File $args failed with ${LASTEXITCODE}: $output" }
}

# Processes of the test users. Passwords stay in memory.

function New-ProofUser([string]$Prefix) {
    $name = "$Prefix$([Random]::Shared.Next(100000, 999999))"
    $plain = 'Aa1!' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    $account = $computer.Create('User', $name)
    $account.SetPassword($plain)
    $account.SetInfo()
    $user = [pscustomobject]@{ Name = $name; Password = (ConvertTo-SecureString $plain -AsPlainText -Force) }
    $users.Add($user)
    $builtin = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545').Translate([Security.Principal.NTAccount]).Value.Split('\')[-1]
    ([ADSI]"WinNT://$env:COMPUTERNAME/$builtin,group").Add("WinNT://$env:COMPUTERNAME/$name,user")
    $user
}

# Without a user, the process runs as the administrator this script runs as.
function Start-As($User, [string]$File, [string[]]$Arguments, [string]$InputLine, [switch]$WithProfile, [switch]$KeepsInput) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardInput = $KeepsInput -or [bool]$InputLine
    $info.WorkingDirectory = $toolDir
    if ($User) {
        $info.UserName = $User.Name
        $info.Domain = $env:COMPUTERNAME
        $info.Password = $User.Password
        # With the user's folders, and the keys DPAPI needs.
        $info.LoadUserProfile = [bool]$WithProfile
    }
    $process = [Diagnostics.Process]::Start($info)
    if ($InputLine) { $process.StandardInput.WriteLine($InputLine); $process.StandardInput.Close() }
    $process
}

function Wait-Output($Process) {
    $output = $Process.StandardOutput.ReadToEndAsync()
    $limit = 120000
    if ($stepEnds) { $limit = [int][Math]::Max(1000, [Math]::Min($limit, ($stepEnds - [DateTime]::UtcNow).TotalMilliseconds)) }
    if (!$Process.WaitForExit($limit)) { $Process.Kill($true); throw "$([IO.Path]::GetFileName($Process.StartInfo.FileName)) did not end in time." }
    $output.Result.Trim()
}

# A tool of Windows that could wait for ever.
function Invoke-Limited([string]$File, [string[]]$Arguments) {
    $process = Start-As $null $File $Arguments
    $output = Wait-Output $process
    if ($process.ExitCode -ne 0) { throw "$File $Arguments failed with $($process.ExitCode): $output" }
    $output
}

# The reply to one request.
function Invoke-Client($User, [string[]]$Arguments, [string]$InputLine) {
    $text = Wait-Output (Start-As $User $exe $Arguments $InputLine)
    if (!$text) { throw "The client printed nothing for '$Arguments'." }
    $text -split '\r?\n' | Where-Object { $_.StartsWith('{') } | ForEach-Object { ConvertFrom-Json $_ }
}

# One process for many requests, so with the groups its user had when it was started: a token does not change after that.
$followers = [System.Collections.Generic.List[object]]::new()
function Start-Follower($User) {
    $process = Start-As $User $exe @('follow') -KeepsInput
    $followers.Add($process)
    $process
}

function Invoke-Follower($Process, [string[]]$Arguments) {
    $Process.StandardInput.WriteLine($Arguments -join "`t")
    $Process.StandardInput.Flush()
    $line = $Process.StandardOutput.ReadLineAsync()
    if (!$line.Wait(90000) -or !$line.Result) { throw "The client that stays did not answer '$Arguments'." }
    ConvertFrom-Json $line.Result
}

# What the token of that process says, and that Windows itself goes by it.
function Assert-Token($Process, [bool]$HasGroup) {
    $token = Assert-Reply (Invoke-Follower $Process @('hostile', 'has-group', $groupSid)) ($HasGroup ? 'in_token' : 'not_in_token')
    $code, $detail = $HasGroup ? @('opened', '*') : @('win32', '5')
    "$token, the members' pipe: $(Assert-Reply (Invoke-Follower $Process @('hostile', 'open', '.', $pipeName)) $code $detail)"
}

function Add-Member($User) { Add-LocalGroupMember -Name $groupName -Member $User.Name }
function Remove-Member($User) { Remove-LocalGroupMember -Name $groupName -Member $User.Name }

function Assert-Reply($Reply, [string]$Code, [string]$Detail = '*') {
    # Why it ended is a word of its own in the reply.
    $said = "$($Reply.reason) $($Reply.detail)".Trim()
    if ($Reply.code -cne $Code -or $said -cnotlike $Detail) { throw "Expected $Code ($Detail), got $($Reply.code) ($said)." }
    "$($Reply.code) $said".Trim()
}

# What the app shows of a connection. It does not take the text of the reply apart.
function Assert-Tunnel($Reply, [string]$Expected) {
    $said = "$($Reply.tunnel.address); $($Reply.tunnel.routes -join ' '); $($Reply.tunnel.dnsServers -join ' '); $($Reply.tunnel.dnsDomains -join ' ')"
    if ($said -cne $Expected) { throw "The tunnel is '$said', not '$Expected'." }
}

# The app without its window, as this user: with its files, DPAPI, the service, and codes it makes itself (Tests/windows/app/WholeWay.cs).
function Invoke-App($User, [string]$Expected, [string]$From = $appProfile) {
    $process = Start-As $User $appChecks @('whole', (Join-Path $appDir 'PassTunnelAppCore.dll'), $From, $Expected) $password -WithProfile
    $output = $process.StandardOutput.ReadToEndAsync()
    if (!$process.WaitForExit(420000)) { $process.Kill(); throw 'The app did not end.' }
    Save-ServiceLogs
    $line = $output.Result -split '\r?\n' | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
    if (!$line) { throw "The app ended with $($process.ExitCode) and said nothing." }
    Assert-Reply (ConvertFrom-Json $line) $Expected
}

# The same, while this script takes the connection away in the ways that the app asks for (`Reconnects` in WholeWay.cs).
function Invoke-AppReconnect($User, [string]$Expected, [string]$From = $appProfile) {
    if (!('PassTunnelProof.Hold' -as [type])) {
        Add-Type -Namespace PassTunnelProof -Name Hold -MemberDefinition @'
[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr process);
[DllImport("ntdll.dll")] public static extern int NtResumeProcess(IntPtr process);
'@
    }
    $kill = { Invoke-Tool "$system32\taskkill.exe" /F /PID @(Get-ServiceOpenVpn)[0].ProcessId }
    $isStopped = $false
    $gateway = $null
    $process = Start-As $User $appChecks @('whole', (Join-Path $appDir 'PassTunnelAppCore.dll'), $From, $Expected) $password -WithProfile
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            $line = $process.StandardOutput.ReadLineAsync()
            if (!$line.Wait([int][Math]::Max(1000, 900000 - $clock.ElapsedMilliseconds))) { throw 'The app did not end.' }
            if ($null -eq $line.Result) { throw 'The app ended and said nothing.' }
            if ($line.Result.StartsWith('{')) { return Assert-Reply (ConvertFrom-Json $line.Result) $Expected }
            Write-Evidence "  $([int]$clock.Elapsed.TotalSeconds) s: $($line.Result)"
            switch -CaseSensitive ($line.Result) {
                'please kill openvpn' { & $kill }
                'please kill passtunnel-connect' { (Get-ConnectProgram).Kill() }
                'please take the route' { Remove-NetRoute -DestinationPrefix '10.99.0.0/24' -InterfaceIndex $adapterIndex -Confirm:$false }
                # It keeps its port and says nothing, as a server behind a network that is gone.
                'please stop the server' { $isStopped = $true; Invoke-Linux pkill -STOP -f 'openvpn --config app-server.conf' }
                'please continue the server' { Invoke-Linux pkill -CONT -f 'openvpn --config app-server.conf'; $isStopped = $false }
                # A second gateway at the runner's own adapter, so far down that nothing uses it. Only at the end of the proof: in run 51228747549 Windows
                # no longer asked the usual servers for names afterwards. Another address there instead probably cut the runner off (51235226165, 51243902359).
                'please change the network' {
                    $gateway = @{ DestinationPrefix = '0.0.0.0/0'; InterfaceIndex = $uplink.ifIndex; NextHop = $uplink.NextHop -replace '\d+$', '2'; PolicyStore = 'ActiveStore' }
                    $null = New-NetRoute @gateway -RouteMetric 9000
                }
                'please kill openvpn and hold this process' {
                    & $kill
                    # The app has seen it by then, and waits for its first try.
                    Start-Sleep -Milliseconds 3500
                    if ([PassTunnelProof.Hold]::NtSuspendProcess($process.Handle)) { throw 'The app cannot be held.' }
                    try { Start-Sleep -Seconds 40 } finally { $null = [PassTunnelProof.Hold]::NtResumeProcess($process.Handle) }
                }
                default { throw "The app says '$($line.Result)'." }
            }
        }
    } finally {
        if (!$process.WaitForExit(5000)) { $process.Kill() }
        if ($isStopped) { Invoke-Linux pkill -CONT -f 'openvpn --config app-server.conf' }
        if ($gateway) { Remove-NetRoute @gateway -Confirm:$false }
        Save-ServiceLogs
    }
}

# The sessions of Windows in which a user is signed in.
function Get-WindowsSession($User) {
    # It ends with 1 when it finds nobody, and sometimes when it does.
    $lines = (Wait-Output (Start-As $null "$system32\query.exe" @('user', $User.Name))) -split '\r?\n'
    @($lines | ForEach-Object { if ($_ -match '^[ >]?\S+\s+(?:\S+\s+)?(\d+)\s+(?:Active|Disc)') { [int]$Matches[1] } })
}

# As the runner was. Each on its own, so that one failure does not keep the rest from being undone; it is thrown at the end.
function Undo-RemoteDesktop {
    if (!$remoteDesktop) { return }
    $stepEnds = [DateTime]::UtcNow.AddSeconds(30)
    $errors = @(foreach ($action in @(
                { Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' fDenyTSConnections $remoteDesktop.Denied }
                { Get-NetFirewallRule -Name $remoteDesktop.Rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule }
                { Get-ScheduledTask -TaskName $remoteDesktop.Task -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false }
                { if ($remoteDesktop.Viewer -and !$remoteDesktop.Viewer.HasExited) { $remoteDesktop.Viewer.Kill($true) } }
                { foreach ($place in Get-WindowsSession $alice) { $null = Invoke-Limited "$system32\logoff.exe" $place } })) {
            try { $null = & $action } catch { $_.Exception.Message }
        })
    $script:remoteDesktop = $null
    if ($errors) { throw "Remote Desktop was not undone: $($errors -join '; ')" }
}

# The server's machine cannot answer for a moment whenever Windows' network has changed, and that is not the tunnel's doing (wsl-server.sh).
function Wait-ServerLink {
    $waited = [double](Invoke-Linux python3 "$linuxRoot/steady_link.py")
    if ($waited -gt 0.1) { "server's link steady after $waited s" }
}

# "connected" has to mean that the tunnel carries traffic: the very first packet, sent at once and only once, arrives at the server. That
# needs no answer, so the state of the server's own link does not matter.
function Assert-FirstPacket([string]$Network, [string]$Address) {
    $label = New-Label
    $data = [Text.Encoding]::ASCII.GetBytes($label)
    $socket = [Net.Sockets.UdpClient]::new([Net.Sockets.AddressFamily]::InterNetwork)
    try { $null = $socket.Send($data, $data.Length, $Address, 18080) } finally { $socket.Dispose() }
    for ($i = 0; $i -lt 4; $i++) {
        if (@(Invoke-Linux cat "$linuxRoot/first-packets") -ccontains "$Network.2 $label") { return 'the first packet arrived' }
        Start-Sleep -Milliseconds 250
    }
    throw 'The first packet did not arrive at the server.'
}

# One try and no retry. 10.79.0 and 10.80.0 are the servers that want a sign-in. The others push routes, and have their page at another
# address. A name as the address is asked for by curl itself.
function Assert-Traffic($User, [string]$Network = '10.77.0', [string]$Address = "$Network.1") {
    if ($Address -match '^[0-9.]+$') { Assert-FirstPacket $Network $Address }
    Wait-ServerLink
    $curl = Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', "http://${Address}:18080/")
    $body = Wait-Output $curl
    if ($curl.ExitCode -ne 0 -or $body -cne "token=$Token;source=$Network.2") {
        throw "No token through the tunnel at the first try (curl exit $($curl.ExitCode))."
    }
    "token received at $Network.2 from $Address at the first try"
}

function Assert-NoTraffic($User) {
    $curl = Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '2', '--max-time', '3', '--silent', 'http://10.77.0.1:18080/')
    $null = Wait-Output $curl
    if ($curl.ExitCode -notin 7, 28) { throw "Expected no connection without a tunnel (curl exit $($curl.ExitCode))." }
}

# The service and what it leaves

function Get-ServiceEntry { Get-CimInstance Win32_Service -Filter "Name='$serviceName'" }

function Wait-Service([string]$State, [int]$NotProcess = 0) {
    for ($i = 0; $i -lt 150; $i++) {
        $service = Get-ServiceEntry
        if ($service.State -eq $State -and ($State -ne 'Running' -or $service.ProcessId -ne $NotProcess)) { return $service }
        Start-Sleep -Milliseconds 200
    }
    throw "The service is $($service.State) with exit code $($service.ExitCode)/$($service.ServiceSpecificExitCode), not $State."
}

function Start-OurService {
    Invoke-Tool "$system32\sc.exe" start $serviceName
    $null = Wait-Service Running
}

function Assert-StartRefused([int]$SpecificCode) {
    Invoke-Tool "$system32\sc.exe" start $serviceName
    $service = Wait-Service Stopped
    if ($service.ExitCode -ne 1066 -or $service.ServiceSpecificExitCode -ne $SpecificCode) {
        throw "Expected exit code 1066/$SpecificCode, got $($service.ExitCode)/$($service.ServiceSpecificExitCode)."
    }
    "service exit code $SpecificCode"
}

# Found by an option no other OpenVPN here has.
function Get-ServiceOpenVpn {
    @(Get-CimInstance Win32_Process -Filter "Name='openvpn.exe'" |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains('--management-client') })
}

# Everything but what Windows itself does to the unused tunnel adapter: its status and 169.254 address.
function Get-ComparableState {
    $own = @(Get-NetAdapter -Name (@($adapterName) + $moreCreated) -ErrorAction SilentlyContinue).ifIndex -join '|'
    if (!$own) { $own = $adapterIndex }
    @(Get-NetworkSnapshot | Where-Object { $_ -notmatch "^(adapter ($own) |(address|route) ($own) 169\.254\.)" })
}

# A new adapter needs a moment until Windows has given it its addresses.
function Get-SettledState {
    for ($i = 0; $i -lt 10; $i++) {
        $before = Get-ComparableState
        Start-Sleep 3
        $state = Get-ComparableState
        if (!@(Compare-Object $before $state).Count) { break }
    }
    $state
}

function Wait-Clean {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $processes = @(Get-ServiceOpenVpn)
        $changes = @(Compare-Object $baseline (Get-ComparableState))
        if (!$processes.Count -and !$changes.Count) { return "clean after $($clock.Elapsed.TotalSeconds.ToString('0.0')) s" }
        Start-Sleep -Milliseconds 300
    } while ($clock.Elapsed.TotalSeconds -lt 30)
    throw "Left behind: $($processes.Count) openvpn.exe; $(($changes | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join ', ')"
}

function Save-ServiceLogs {
    foreach ($name in 'openvpn.log', 'openvpn-2.log', 'openvpn-3.log', 'openvpn-4.log', 'connect.log') {
        $source = Join-Path $stateDir $name
        if (Test-Path -LiteralPath $source) {
            Add-Content -LiteralPath (Join-Path $proofRoot 'service-openvpn.log') -Value (@("== $name") + @(Get-Content -LiteralPath $source))
        }
    }
    $source = Join-Path $stateDir 'service.log'
    if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $proofRoot 'service.log') -Force }
}

function Connect-Alice([string]$Path = $validProfile, [string]$Detail = '10.77.0.2/24, *; 0 routes; DNS as before') {
    $null = Invoke-Client $alice @('disconnect')
    $null = Wait-Clean
    $reply = Invoke-Client $alice @('connect', $Path)
    Save-ServiceLogs
    $text = Assert-Reply $reply 'connected' $Detail
    if (@(Get-ServiceOpenVpn).Count -ne 1) { throw 'Expected one openvpn.exe of the service.' }
    # Shows that Wait-Clean would notice what is there now.
    if (!@(Compare-Object $baseline (Get-ComparableState)).Count) { throw 'The snapshot does not show the tunnel.' }
    $text
    foreach ($item in $reply.leftOut) { "left out: $item" }
}

# As the installer writes it. The service takes no other adapter, whatever its name.
function Set-AdapterRecord([string[]]$More = @()) {
    if (!$recordMade -and (Test-Path -LiteralPath $recordKey)) { throw "$recordKey is there already." }
    # As the installer does, only the values change: with -Force, New-Item would delete the key that the service reads. The adapters are not listed for their
    # own GUIDs again, because Windows cannot always do that for a while after some were deleted (runs 51675064820 and 51724436773).
    if (!$recordMade) { $null = New-Item -Path $recordKey }
    $script:recordMade = $true
    $null = New-ItemProperty -LiteralPath $recordKey -Name Adapter -PropertyType String -Value $adapterGuid -Force
    if ($More) { $null = New-ItemProperty -LiteralPath $recordKey -Name MoreAdapters -PropertyType MultiString -Value @($More | ForEach-Object { (Get-NetAdapter -Name $_).InterfaceGuid }) -Force }
    elseif ($null -ne (Get-Item -LiteralPath $recordKey).GetValue('MoreAdapters')) { Remove-ItemProperty -LiteralPath $recordKey -Name MoreAdapters }
}

# Routes, DNS and the filter. Every name is used once, so that no answer comes from a cache.

function New-Label { "n$([Random]::Shared.Next(1000000, 10000000))" }

# One question for an address, straight to a server, without Windows' DNS client. With `$From`, by the adapter that has this address.
function Test-DnsServer([string]$Server, [string]$From = '0.0.0.0', [string]$Label = (New-Label)) {
    $query = [Collections.Generic.List[byte]]::new([byte[]](0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0))
    foreach ($label in "$Label.proof.example".Split('.')) {
        $query.Add([byte]$label.Length)
        $query.AddRange([Text.Encoding]::ASCII.GetBytes($label))
    }
    $query.AddRange([byte[]](0, 0, 1, 0, 1))
    $socket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork, [Net.Sockets.SocketType]::Dgram, [Net.Sockets.ProtocolType]::Udp)
    try {
        $socket.ReceiveTimeout = 2000
        $socket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Parse($From), 0))
        $socket.Connect([Net.IPAddress]::Parse($Server), 53)
        $null = $socket.Send($query.ToArray())
        return $socket.Receive([byte[]]::new(4096)) -gt 12
    } catch [Net.Sockets.SocketException] { return $false } finally { $socket.Dispose() }
}

# Whether a question to port 53 of an address in WSL gets there, answered or not.
function Test-Arrival([string]$Server) {
    $label = New-Label
    $null = Test-DnsServer $Server -Label $label
    for ($i = 0; $i -lt 4; $i++) {
        if ((Invoke-Linux /bin/bash -c "grep -c $label $linuxRoot/packets.log || true") -ne '0') { return $true }
        Start-Sleep -Milliseconds 500
    }
    $false
}

# Which programs Windows has kept from a port 53, as its filters know them.
function Get-Blocked {
    $file = Join-Path $proofRoot 'service-events.xml'
    try {
        Invoke-Tool "$system32\netsh.exe" wfp show netevents "file=$file" remoteport=53
        $programs = ([xml](Get-Content -LiteralPath $file -Raw)).SelectNodes('//item[contains(type, "DROP")]/header/appId/asString').InnerText | ForEach-Object { $_.Replace('.', '') }
        @($programs | Group-Object | ForEach-Object { "$($_.Count) times $($_.Name)" }) -join ', '
    } catch { "not known: $($_.Exception.Message)" } finally { Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue }
}

function Test-DnsServerByTcp([string]$Server, [string]$From) {
    $socket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork, [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
    try {
        $socket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Parse($From), 0))
        return $socket.ConnectAsync([Net.IPAddress]::Parse($Server), 53).Wait(2000)
    } catch { return $false } finally { $socket.Dispose() }
}

# As many programs do it: one socket for IPv4 and IPv6, which has an IPv4 address as ::ffff:a.b.c.d. `$Request` is sent if there is one.
function Test-DualSocket([string]$Server, [int]$Port, [string]$From, [string]$Request) {
    $socket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetworkV6, [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
    try {
        $socket.DualMode = $true
        if ($From) { $socket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Parse($From).MapToIPv6(), 0)) }
        if (!$socket.ConnectAsync([Net.IPAddress]::Parse($Server).MapToIPv6(), $Port).Wait(3000)) { return $false }
        if (!$Request) { return $true }
        $socket.ReceiveTimeout = 3000
        $null = $socket.Send([Text.Encoding]::ASCII.GetBytes("GET / HTTP/1.1`r`nHost: $Server`r`n`r`n"))
        $answer = [byte[]]::new(4096)
        return [Text.Encoding]::ASCII.GetString($answer, 0, $socket.Receive($answer)).Contains($Request)
    } catch { return $false } finally { $socket.Dispose() }
}

# The servers in WSL write down every question. The decoy has the place of the DNS servers Windows had before, so what does not go
# through the tunnel is seen there.
function Get-DnsQueries { @(Invoke-Linux cat "$linuxRoot/dns-queries") }

# The answer at the first try, and who was asked. "connected" has to mean that names resolve.
function Assert-Name([string]$Name, [string]$Address, [string]$Place) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $tries = 0
    do {
        if ($tries) { Start-Sleep -Milliseconds 250 }
        $tries++
        $answer = @(Resolve-DnsName -Name $Name -Type A -DnsOnly -ErrorAction SilentlyContinue | Where-Object Type -eq 'A').IPAddress -join ','
    } while ($answer -ne $Address -and $clock.Elapsed.TotalSeconds -lt 8)
    $asked = @(Get-DnsQueries | Where-Object { $_ -like "* $Name *" } | ForEach-Object { $_.Split(' ')[0] } | Sort-Object -Unique) -join ', '
    if ($answer -ne $Address) { throw "$Name is '$answer', expected $Address (asked: $asked)." }
    if ($tries -gt 1) { throw "$Name was right only at try $tries, after $($clock.Elapsed.TotalSeconds.ToString('0.0')) s (asked: $asked)." }
    if ($asked -cne $Place) { throw "$Name was asked for at '$asked', expected $Place." }
    "$Name is $answer by $asked"
}

# A name without a dot, looked up as programs do it. How long that takes and who is asked is written down, not judged.
function Find-ShortName([string]$Name) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try { $answer = [Net.Dns]::GetHostAddresses($Name) -join ', ' } catch { $answer = 'not found' }
    $took = $clock.Elapsed.TotalSeconds.ToString('0.0')
    $asked = @(Get-DnsQueries | Where-Object { $_ -like "* $Name.*" -or $_ -like "* $Name *" } | Sort-Object -Unique) -join ', '
    "short name ${Name}: $answer after $took s (asked: $asked)"
}

# A rule for names of somebody else. Its place is returned.
function Add-NameRule([string]$Place, [string]$Name) {
    $path = "$Place\{0d0f2c5e-6f0b-4b4e-8a38-4d1f3f6b7a11}"
    $null = New-Item -Path $path -Force
    $null = New-ItemProperty -LiteralPath $path -Name Version -PropertyType DWord -Value 2
    $null = New-ItemProperty -LiteralPath $path -Name ConfigOptions -PropertyType DWord -Value 8
    $null = New-ItemProperty -LiteralPath $path -Name GenericDNSServers -PropertyType String -Value $serverAddress
    $null = New-ItemProperty -LiteralPath $path -Name Name -PropertyType MultiString -Value @($Name)
    $path
}

# The page of the server in WSL that is reached without a tunnel.
function Get-PlainPage([string]$Address) {
    $null = Wait-ServerLink
    $curl = Start-As $alice "$system32\curl.exe" @('-q', '-g', '--noproxy', '*', '--connect-timeout', '2', '--max-time', '4', '--silent', "http://$Address/")
    $body = Wait-Output $curl
    if ($curl.ExitCode -eq 0) { $body } else { "curl exit $($curl.ExitCode)" }
}

# The filters of the service in the Windows Filtering Platform, by their name.
function Get-FilterCount {
    $file = Join-Path $proofRoot 'service-filters.xml'
    Invoke-Tool "$system32\netsh.exe" wfp show filters "file=$file"
    try { @(Select-String -LiteralPath $file -SimpleMatch '<name>PassTunnel</name>').Count } finally { Remove-Item -LiteralPath $file }
}

function Assert-NoFilter {
    # A process that was killed can take a moment to be gone.
    for ($i = 0; ($count = Get-FilterCount) -and $i -lt 5; $i++) { Start-Sleep -Milliseconds 500 }
    if ($count) { throw "$count filters are left." }
    'no filter'
}

# As it was before: the network, the filters, and who is asked for names.
function Assert-AllUndone {
    Wait-Clean
    Assert-NoFilter
    Assert-Name "$(New-Label).corp.example" '192.0.2.99' 'decoy'
}

# While all traffic goes through the tunnel, the runner cannot reach GitHub. It gives a job up only after minutes, but nothing may keep
# it cut off for that long, not even a mistake in this script. So another process ends the tunnel after a minute, whatever happens here:
# first with the service, whose next start cleans up, then by removing the adapter with all its routes.
$fullTunnelSeconds = 60
function Invoke-WithFullTunnel([scriptblock]$Body) {
    $command = "Start-Sleep $fullTunnelSeconds; Stop-Process -Name PassTunnel.Service -Force; Start-Sleep 15; " +
        "foreach (`$name in '$((@($adapterName) + $moreCreated) -join "', '")') { & '$openvpnBin\tapctl.exe' delete `$name }; $removeNameRules"
    $watchdog = Start-Process (Get-Process -Id $PID).Path -ArgumentList "-NoProfile -NonInteractive -Command `"$command`"" -PassThru -WindowStyle Hidden
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try { & $Body } finally {
        try { $null = Invoke-Client $alice @('disconnect') } catch { Write-Evidence "service: no disconnect: $($_.Exception.Message)" }
        if (!$watchdog.HasExited) { $watchdog.Kill(); $null = $watchdog.WaitForExit(5000) }
    }
    if ($clock.Elapsed.TotalSeconds -ge $fullTunnelSeconds) { throw 'It took so long that the watchdog ended the tunnel.' }
    $online = [Net.Sockets.TcpClient]::new()
    try { if (!$online.ConnectAsync('github.com', 443).Wait(15000)) { throw 'The runner does not reach GitHub any more.' } } finally { $online.Dispose() }
    "cut off for at most $($clock.Elapsed.TotalSeconds.ToString('0')) s, then online again"
}

# Everything a full tunnel promises, at the first try.
function Assert-FullTunnel {
    Connect-Alice $fullProfile '10.82.0.2/24, *; all IPv4 traffic; DNS 10.82.0.1 for every name'
    Assert-Tunnel (Invoke-Client $alice @('status')) '10.82.0.2; 0.0.0.0/0; 10.82.0.1; '
    Assert-Traffic $alice '10.82.0' '198.51.100.7'
    $default = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' | ForEach-Object { "$($_.InterfaceIndex) $($_.NextHop) $($_.RouteMetric)" }) -join ', '
    if ($default -cne $defaultRoutes) { throw "The default routes were $defaultRoutes and are $default." }
    Assert-Name "$(New-Label).proof.example" '198.51.100.7' 'full'
    Assert-Name "$(New-Label).corp.example" '198.51.100.7' 'full'
}

# Several connections of alice, each with a name for its profile, as the app does it.

$started = @{}
function Connect-Named([string]$Id, [string]$Detail = '*') {
    $before = @(Get-ServiceOpenVpn).ProcessId
    $reply = Invoke-Client $alice @('connect-as', $Id, (Join-Path $profileDir "$Id.ovpn"))
    Save-ServiceLogs
    "${Id}: $(Assert-Reply $reply 'connected' $Detail)"
    if ($reply.profileId -cne $Id) { throw "The reply is about '$($reply.profileId)', not '$Id'." }
    $new = @(@(Get-ServiceOpenVpn).ProcessId | Where-Object { $_ -notin $before })
    if ($new.Count -ne 1) { throw "$Id has $($new.Count) new openvpn.exe." }
    $started[$Id] = $new[0]
    foreach ($item in $reply.leftOut) { "left out: $item" }
}

function Get-Sessions { @((Invoke-Client $alice @('sessions')).sessions) }

# Exactly these, the oldest first, and each still with the process it began with.
function Assert-Sessions([string[]]$Expected) {
    $there = Get-Sessions
    $said = @($there | ForEach-Object { "$($_.profileId) $($_.code)" }) -join ', '
    if ($said -cne (@($Expected | ForEach-Object { "$_ connected" }) -join ', ')) { throw "The sessions are '$said', expected '$($Expected -join ', ')'." }
    $running = @(Get-ServiceOpenVpn).ProcessId
    if ($running.Count -ne $Expected.Count) { throw "There are $($running.Count) openvpn.exe for $($Expected.Count) sessions." }
    foreach ($id in $Expected) { if ($started[$id] -notin $running) { throw "$id has another openvpn.exe than before." } }
    "there: $($Expected -join ', ')"
}

function Disconnect-Named([string]$Id) {
    $session = Get-Sessions | Where-Object profileId -ceq $Id
    if (!$session) { throw "$Id is not connected." }
    "${Id}: $(Assert-Reply (Invoke-Client $alice @('end', $session.sessionId)) 'disconnected' 'requested')"
}

function Wait-End([string]$Id, [string]$Reason, [int]$Seconds) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (@(Get-Sessions | Where-Object profileId -ceq $Id).Count) {
        if ($clock.Elapsed.TotalSeconds -gt $Seconds) { throw "$Id is still there after $Seconds s." }
        Start-Sleep -Milliseconds 300
    }
    $end = @((Invoke-Client $alice @('sessions')).ends | Where-Object profileId -ceq $Id)
    if ($end.Count -ne 1 -or $end[0].reason -cne $Reason) { throw "The end of $Id is '$($end.reason)', not '$Reason'." }
    "$Id ended after $($clock.Elapsed.TotalSeconds.ToString('0.0')) s: $Reason"
}

# Each of them carries traffic, at the first try.
function Assert-Several([string[]]$Ids) {
    Assert-Sessions $Ids
    foreach ($id in $Ids) {
        switch -CaseSensitive ($id) {
            'valid' { $null = Assert-Traffic $alice }
            'narrow' { $null = Assert-Traffic $alice '10.85.0' }
            'split' { $null = Assert-Traffic $alice '10.81.0' '10.99.0.1'; Assert-Name "$(New-Label).corp.example" '10.99.0.1' 'split' }
            'hostile' { Assert-Name "$(New-Label).proof.example" '192.0.2.98' 'hostile' }
            'greedy' { Assert-Name "$(New-Label).greedy.proof.example" '192.0.2.98' 'greedy' }
            'much' { }
            'leans' { $null = Assert-Traffic $alice '10.93.0' }
            'full' { $null = Assert-Traffic $alice '10.82.0' '198.51.100.7'; Assert-Name "$(New-Label).proof.example" '198.51.100.7' 'full' }
        }
    }
    "each works: $($Ids -join ', ')"
}

function Disconnect-All {
    $null = Invoke-Client $alice @('disconnect')
    Assert-AllUndone
}

# The sign-in server (wsl-server.sh) writes down every sign-in it gets, without the secret.
function Get-SignIns { @(Invoke-Linux cat "$linuxRoot/sign-ins") }

function New-Code { [Random]::Shared.Next(100000, 1000000).ToString() }

function Connect-WithSignIn([string]$Secret, [string]$Kind = 'one-time', [string]$Path = $signInProfile) {
    $null = Invoke-Client $alice @('disconnect')
    $null = Wait-Clean
    $reply = Invoke-Client $alice @('connect', $Path, 'alice', $Kind) $Secret
    Save-ServiceLogs
    $reply
}

function Assert-SignInSent($Reply, [bool]$Expected) {
    if ($Reply.signInSent -ne $Expected) { throw "signInSent is $($Reply.signInSent), expected $Expected." }
    "signInSent $Expected"
}

# Exactly the expected lines since $Before.
function Assert-SignIns([string[]]$Before, [string[]]$Expected) {
    $new = @(Get-SignIns | Select-Object -Skip $Before.Count)
    if (($new -join ', ') -cne ($Expected -join ', ')) { throw "The server got [$($new -join ', ')], expected [$($Expected -join ', ')]." }
    "server got: $($new -join ', ')"
}

function Get-Base64([string]$Text) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Text)) }

# Looks for secrets on every command line and in everything the service wrote.
function Assert-NoTrace([string[]]$Secrets) {
    $texts = @(Get-CimInstance Win32_Process | Where-Object CommandLine | ForEach-Object { @{ Name = "command line of $($_.Name)"; Text = $_.CommandLine } })
    $files = @(Get-ChildItem -LiteralPath $stateDir -File -Force)
    foreach ($file in $files) {
        $stream = [IO.File]::Open($file.FullName, 'Open', 'Read', 'ReadWrite, Delete')
        try { $texts += @{ Name = $file.Name; Text = [IO.StreamReader]::new($stream).ReadToEnd() } } finally { $stream.Dispose() }
    }
    # Session tokens and challenges, but not where only their names are.
    $tokens = '(?:SESS_ID_|auth-token(?:-user)? |CRV1:)[^\s"''\[,]'
    $wanted = @($Secrets) + @($Secrets | ForEach-Object { Get-Base64 $_ }) + 'PRIVATE KEY'
    foreach ($text in $texts) {
        if ($text.Text -cmatch $tokens) { throw "A session token or challenge is in: $($text.Name)." }
        foreach ($value in $wanted) { if ($text.Text.Contains($value)) { throw "A secret is in: $($text.Name)." } }
    }
    $names = @($files.Name | Sort-Object)
    $unexpected = @($names | Where-Object { $_ -notmatch '^(journal(-[2-4]|-tap)?\.json|openvpn(-[2-4])?\.log|connect\.log|service\.log)$' })
    if ($unexpected.Count) { throw "Unexpected files: $($unexpected -join ', ')." }
    "no secret on $($texts.Count - $files.Count) command lines and in $($names -join ', ')"
}

# The server asks again after about 20 seconds. Each time, OpenVPN logs the new connection's encryption.
function Wait-NewSignIn {
    for ($i = 0; $i -lt 45; $i++) {
        if (@(Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch 'Control Channel: TLS').Count -gt 1) { return }
        Start-Sleep 1
    }
    throw 'The server did not ask again.'
}

function Start-OtherOpenVpn {
    if (Test-Path -LiteralPath $otherLog) { Remove-Item -LiteralPath $otherLog }
    Start-Process "$openvpnBin\openvpn.exe" -ArgumentList "--config `"$otherProfile`" --log `"$otherLog`"" -PassThru
}

function Wait-OtherLog($Process, [string]$Text) {
    for ($i = 0; $i -lt 50; $i++) {
        if ((Test-Path -LiteralPath $otherLog) -and (Select-String -LiteralPath $otherLog -SimpleMatch $Text -Quiet)) { return }
        if ($Process.HasExited -and $i -gt 5) { break }
        Start-Sleep -Milliseconds 200
    }
    throw "The other OpenVPN did not log '$Text'."
}

function Stop-OtherOpenVpn($Process) {
    if (!$Process.HasExited) { $Process.Kill(); $null = $Process.WaitForExit(10000) }
    if (Test-Path -LiteralPath $otherLog) {
        Add-Content -LiteralPath (Join-Path $proofRoot 'service-other.log') -Value (Get-Content -LiteralPath $otherLog)
    }
}

try {
    # Install, as an installer would
    Invoke-Tool "$system32\icacls.exe" $ProfilePath /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F'
    $null = New-Item -ItemType Directory -Force -Path $installDir
    Invoke-Tool "$system32\icacls.exe" $installDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'
    Invoke-Tool "$system32\icacls.exe" $installDir /setowner '*S-1-5-32-544'
    foreach ($target in @{ Project = "$PSScriptRoot/../../windows/PassTunnel.Service"; Folder = $installDir },
                        @{ Project = "$PSScriptRoot/privileged-service"; Folder = $toolDir }, @{ Project = "$PSScriptRoot/app"; Folder = $appDir }) {
        if (!$AppCore -and $target.Folder -eq $appDir) { continue }
        & dotnet publish $target.Project -c Release --artifacts-path (Join-Path $proofRoot 'service-build') -o $target.Folder --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish of $($target.Project) failed with $LASTEXITCODE." }
    }
    Copy-Item -LiteralPath $Core -Destination $installedCore
    # The service only starts the OpenVPN in its own folder.
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $installDir 'openvpn')
    Copy-Item -Path "$openvpnBin\*" -Destination (Join-Path $installDir 'openvpn') -Recurse
    if ($AppCore) { Copy-Item -LiteralPath $AppCore -Destination (Join-Path $appDir 'PassTunnelAppCore.dll') }
    Invoke-Tool "$system32\icacls.exe" $installDir /setowner '*S-1-5-32-544' /T
    Step 'hostile inputs, without the service' {
        $output = & $exe policy-checks $installedCore
        if ($LASTEXITCODE -ne 0) { throw ($output -join '; ') }
        $output
    }

    Invoke-Tool "$openvpnBin\tapctl.exe" create --name $adapterName --hwid ovpn-dco
    $adapterCreated = $true
    $adapterGuid = (Get-NetAdapter -Name $adapterName).InterfaceGuid
    Set-AdapterRecord
    $adapterIndex = (Get-NetAdapter -Name $adapterName).ifIndex
    $group = $computer.Create('Group', $groupName)
    $group.SetInfo()
    $alice = New-ProofUser 'ptalice'
    $bob = New-ProofUser 'ptbob'
    $mallory = New-ProofUser 'ptmallory'
    # Not in the group before the service runs, and signed in before that.
    $carol = New-ProofUser 'ptcarol'
    $groupSid = (Get-LocalGroup -Name $groupName).SID.Value
    foreach ($member in $alice, $bob) { $group.Add("WinNT://$env:COMPUTERNAME/$($member.Name),user") }
    $null = New-Service -Name $serviceName -BinaryPathName "`"$serviceExe`"" -StartupType Manual
    Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= restart/1000

    $null = New-Item -ItemType Directory -Force -Path $profileDir
    Invoke-Tool "$system32\icacls.exe" $profileDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "$($alice.Name):(OI)(CI)R" "$($bob.Name):(OI)(CI)R" "$($carol.Name):(OI)(CI)R"
    $validText = [IO.File]::ReadAllText($ProfilePath).Replace("`r`n", "`n")
    $validProfile = Join-Path $profileDir 'valid.ovpn'
    [IO.File]::WriteAllText($validProfile, $validText)

    $signInProfile = Join-Path $profileDir 'sign-in.ovpn'
    $tokenProfile = Join-Path $profileDir 'token.ovpn'
    $deadProfile = Join-Path $profileDir 'dead.ovpn'
    $secondProfile = Join-Path $profileDir 'second.ovpn'
    # OpenVPN 2.7.10 does not let a server ask again in the first `hand-window` seconds of a connection, 60 by default.
    $signInText = ($validText -replace '(?m)^(remote \S+) 11940$', '$1 11941') + "auth-user-pass`nhand-window 10`nsetenv opt block-outside-dns`n"
    if (!$signInText.Contains(' 11941')) { throw 'The sign-in profile has the wrong port.' }
    [IO.File]::WriteAllText($signInProfile, $signInText)
    [IO.File]::WriteAllText($tokenProfile, $signInText.Replace(' 11941', ' 11942'))
    # 192.0.2.1 is a documentation address: nobody answers.
    [IO.File]::WriteAllText($deadProfile, ($signInText -replace '(?m)^remote .*$', 'remote 192.0.2.1 1194'))
    [IO.File]::WriteAllText($secondProfile, ($signInText -replace '(?m)^(remote .*)$', "remote 192.0.2.1 1194`n`$1"))
    # For the app, also for the user who is not in the group: it is the service that has to refuse that one.
    $appProfile = Join-Path $profileDir 'app.ovpn'
    [IO.File]::WriteAllText($appProfile, $signInText.Replace(' 11941', ' 11948'))
    Invoke-Tool "$system32\icacls.exe" $appProfile /grant "$($mallory.Name):R"
    $password = Invoke-Linux cat "$linuxRoot/password"
    $tcpProfile = Join-Path $profileDir 'tcp.ovpn'
    $tcpText = $signInText.Replace(' 11941', ' 11949') -replace '(?m)^proto udp4$', 'proto tcp'
    if (!$tcpText.Contains('proto tcp')) { throw 'The TCP profile is not one.' }
    [IO.File]::WriteAllText($tcpProfile, $tcpText)
    # As some profiles for Windows have it. OpenVPN would wait for an address that the service does not know yet.
    $delayProfile = Join-Path $profileDir 'delay.ovpn'
    $tcpDelayProfile = Join-Path $profileDir 'tcp-delay.ovpn'
    [IO.File]::WriteAllText($delayProfile, $signInText + "route-delay 0`n")
    [IO.File]::WriteAllText($tcpDelayProfile, $tcpText + "route-delay 0`n")

    # Somebody else's OpenVPN: it never gets an answer and keeps trying.
    $unrelatedProfile = Join-Path $proofRoot 'service-unrelated.ovpn'
    [IO.File]::WriteAllText($unrelatedProfile, "disable-dco`n" + ($validText -replace '(?m)^dev tun$', 'dev null' -replace '(?m)^remote .*$', 'remote 127.0.0.1 9'))
    Invoke-Tool "$system32\icacls.exe" $unrelatedProfile /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F'
    $unrelated = Start-Process "$openvpnBin\openvpn.exe" -ArgumentList "--config `"$unrelatedProfile`" --log `"$proofRoot\service-unrelated.log`"" -PassThru

    # One for the service's own adapter, used later. 192.0.2.1 is a documentation address.
    [IO.File]::WriteAllText($otherProfile, "dev-node `"$adapterName`"`n" + ($validText -replace '(?m)^remote .*$', 'remote 192.0.2.1 1194'))
    Invoke-Tool "$system32\icacls.exe" $otherProfile /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F'

    # The servers that push routes and DNS. 10.90.0.1 is reached through a gateway, as a VPN server on the internet is.
    $serverAddress = [regex]::Match($validText, '(?m)^remote (\S+) 11940$').Groups[1].Value
    foreach ($server in @{ Name = 'split'; Port = 11943 }, @{ Name = 'full'; Port = 11944 }, @{ Name = 'hostile'; Port = 11945 },
                        @{ Name = 'loopback-dns'; Port = 11946 }, @{ Name = 'narrow'; Port = 11947; Address = '10.90.0.1' },
                        @{ Name = 'overlap'; Port = 11950 }, @{ Name = 'second-full'; Port = 11951 },
                        @{ Name = 'greedy'; Port = 53; Address = '10.90.0.1' }, @{ Name = 'much'; Port = 11952 }, @{ Name = 'trap'; Port = 53 },
                        @{ Name = 'leans'; Port = 11953 }, @{ Name = 'inside'; Port = 11944; Address = '10.81.0.1' }) {
        $address = $server.Address ?? $serverAddress
        [IO.File]::WriteAllText((Join-Path $profileDir "$($server.Name).ovpn"), ($validText -replace '(?m)^remote .*$', "remote $address $($server.Port)"))
    }
    $splitProfile = Join-Path $profileDir 'split.ovpn'
    $fullProfile = Join-Path $profileDir 'full.ovpn'
    $splitDetail = '10.81.0.2/24, *; 1 routes; DNS 10.81.0.1 for corp.example'

    $uplink = Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Sort-Object { $_.RouteMetric + $_.InterfaceMetric } | Select-Object -First 1
    $uplinkAddress = @(Get-NetIPAddress -InterfaceIndex $uplink.ifIndex -AddressFamily IPv4)[0].IPAddress
    $defaultRoutes = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' | ForEach-Object { "$($_.InterfaceIndex) $($_.NextHop) $($_.RouteMetric)" }) -join ', '
    $wslIndex = @(Find-NetRoute -RemoteIPAddress $serverAddress)[0].InterfaceIndex
    $testRoute = '10.90.0.0/25'
    $null = New-NetRoute -DestinationPrefix $testRoute -InterfaceIndex $wslIndex -NextHop $serverAddress -PolicyStore ActiveStore
    $null = New-NetIPAddress -InterfaceIndex $wslIndex -IPAddress 'fd77:77::2' -PrefixLength 64 -PolicyStore ActiveStore
    $testAddress = 'fd77:77::2'
    # The decoy becomes the DNS server of every adapter that has one. It passes the runner's own questions on to the old one.
    $oldServer = @((Get-DnsClientServerAddress -InterfaceIndex $uplink.ifIndex -AddressFamily IPv4).ServerAddresses)[0]
    if (!$oldServer) { throw 'The runner has no DNS server.' }
    $null = Invoke-Linux /bin/bash -c "echo $oldServer > $linuxRoot/upstream"
    foreach ($old in Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object { $_.ServerAddresses.Count -or $_.InterfaceIndex -eq $wslIndex }) {
        $guid = (Get-NetAdapter -IncludeHidden -InterfaceIndex $old.InterfaceIndex -ErrorAction SilentlyContinue).InterfaceGuid
        if (!$guid) { continue }
        # Empty when the servers came from the network.
        $oldDnsServers["$($old.InterfaceIndex)"] = "$((Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\$guid" -ErrorAction SilentlyContinue).NameServer)"
        Set-DnsClientServerAddress -InterfaceIndex $old.InterfaceIndex -ServerAddresses $serverAddress
    }
    Write-Evidence "service: uplink $($uplink.ifIndex) $uplinkAddress, WSL $wslIndex, DNS server $oldServer replaced on $($oldDnsServers.Count) adapters"

    $baseline = Get-SettledState

    if ($Part -eq 'anyconnect') {
        . "$PSScriptRoot/privileged-service-anyconnect.ps1"
        return
    }

    # Names and folders somebody else has taken
    # The folder first: the service creates it at its first start that gets that far.
    Step 'a standard user cannot prepare the state folder' {
        Assert-Reply (Invoke-Client $alice @('hostile', 'mkdir', $stateDir)) 'win32' '5'
        Assert-Reply (Invoke-Client $alice @('hostile', 'mkdir', $plantedElsewhere)) 'created'
    }
    Step 'a folder with other permissions is refused' {
        $null = New-Item -ItemType Directory -Path $stateDir
        try { Assert-StartRefused 2 } finally { [IO.Directory]::Delete($stateDir) }
    }
    Step 'a junction is refused and not followed' {
        $null = New-Item -ItemType Directory -Path $junctionTarget
        $null = New-Item -ItemType Junction -Path $stateDir -Target $junctionTarget
        try {
            Assert-StartRefused 2
            if (@(Get-ChildItem -Force $junctionTarget).Count) { throw 'Something was written through the junction.' }
        } finally { [IO.Directory]::Delete($stateDir) }
    }
    Step 'a standard user cannot take the pipe name' {
        foreach ($name in $pipeName, $newMembersPipe) { Assert-Reply (Invoke-Client $alice @('hostile', 'listen', $name, '0')) 'win32' '5' }
        Assert-Reply (Invoke-Client $alice @('hostile', 'listen', 'PassTunnelOrdinaryName', '0')) 'listened'
    }
    Step 'a taken pipe name is noticed by the client and by the service' {
        $squatter = Start-As $null $exe @('hostile', 'listen', $pipeName, '60')
        try {
            if ($squatter.StandardOutput.ReadLine() -ne 'listening') { throw 'The squatter did not start.' }
            Assert-Reply (Invoke-Client $alice @('status')) 'server_not_trusted'
            Assert-Reply (Invoke-Client $alice @('connect', $validProfile)) 'server_not_trusted'
            Assert-StartRefused 4
        } finally { $squatter.Kill(); $null = $squatter.WaitForExit(5000) }
        # The other name alone.
        $squatter = Start-As $null $exe @('hostile', 'listen', $newMembersPipe, '60')
        try {
            if ($squatter.StandardOutput.ReadLine() -ne 'listening') { throw 'The second squatter did not start.' }
            # The members do without it.
            Start-OurService
            Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
            Assert-Reply (Invoke-Client $mallory @('status')) 'server_not_trusted'
        } finally { $squatter.Kill(); $null = $squatter.WaitForExit(5000) }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do { Start-Sleep -Milliseconds 500; $reply = Invoke-Client $mallory @('status') } while ($reply.code -cne 'not_a_member' -and $clock.Elapsed.TotalSeconds -lt 20)
        "the service has the second name $($clock.Elapsed.TotalSeconds.ToString('0.0')) s after it was free: $(Assert-Reply $reply 'not_a_member')"
        Invoke-Tool "$system32\sc.exe" stop $serviceName
        $null = Wait-Service Stopped
    }
    Step 'without its library the service does not start' {
        Rename-Item -LiteralPath $installedCore 'elsewhere.dll'
        try { Assert-StartRefused 6 } finally { Rename-Item -LiteralPath (Join-Path $installDir 'elsewhere.dll') (Split-Path $installedCore -Leaf) }
    }
    Step 'the service starts once the names are free' { Start-OurService }

    # Who may talk to the service
    Step 'a member of the group is accepted' {
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
        Assert-Reply (Invoke-Client $alice @('hostile', 'open', '.', $pipeName)) 'opened'
    }
    Step 'a user outside the group is refused' {
        foreach ($arguments in @('status'), @('disconnect'), @('connect', $appProfile)) { Assert-Reply (Invoke-Client $mallory $arguments) 'not_a_member' }
        "the members' pipe: $(Assert-Reply (Invoke-Client $mallory @('hostile', 'open', '.', $pipeName)) 'win32' '5')"
    }
    Step 'an administrator outside the group is refused' {
        $reply = Invoke-Client $null @('status')
        # Whether Windows lets the runner's own account open the second pipe depends on how that was signed in.
        if ($reply.code -cne 'not_a_member') { Assert-Reply $reply 'win32' '5' } else { $reply.code }
    }
    Step 'a user cannot become a member by oneself' {
        $add = Start-As $mallory "$system32\net.exe" @('localgroup', $groupName, $mallory.Name, '/add')
        $null = Wait-Output $add
        if ($add.ExitCode -eq 0 -or (Get-LocalGroupMember -Name $groupName).Name -contains "$env:COMPUTERNAME\$($mallory.Name)") { throw 'It worked.' }
        "net.exe ended with $($add.ExitCode)"
    }
    $control = Start-As $null $exe @('hostile', 'listen', $controlPipe, '120')
    try {
        if ($control.StandardOutput.ReadLine() -ne 'listening') { throw 'The control pipe did not start.' }
        Step 'an anonymous client is refused' {
            foreach ($name in $pipeName, $newMembersPipe) { Assert-Reply (Invoke-Client $alice @('hostile', 'open-anonymous', $name)) 'win32' '5' }
            $open = Invoke-Client $alice @('hostile', 'open-anonymous', $controlPipe)
            "for comparison, a pipe open to anonymous: $($open.code) $($open.detail)"
        }
        Step 'a remote client is refused' {
            $null = Assert-Reply (Invoke-Client $alice @('hostile', 'open', 'localhost', $controlPipe)) 'opened'
            foreach ($name in $pipeName, $newMembersPipe) {
                $reply = Invoke-Client $alice @('hostile', 'open', 'localhost', $name)
                $null = Assert-Reply $reply 'win32'
                # Not found, no network path, no share, and failed sign-ins would be other reasons.
                if ($reply.detail -in '2', '53', '67', '1326', '1385') { throw "Refused for another reason ($($reply.detail))." }
                "error $($reply.detail) over the network, where an open pipe accepts the same user"
            }
        }
        # LOCAL SERVICE, the account openvpn.exe has too.
        Step 'another service is refused' {
            $task = 'PassTunnelProofOtherService'
            $folder = Join-Path $proofRoot 'service-other-account'
            $null = New-Item -ItemType Directory -Force -Path $folder
            Invoke-Tool "$system32\icacls.exe" $folder /grant '*S-1-5-19:(OI)(CI)M'
            try {
                foreach ($case in @{ Name = $controlPipe; Code = 'opened'; Detail = '*' }, @{ Name = $pipeName; Code = 'win32'; Detail = '5' }, @{ Name = $newMembersPipe; Code = 'win32'; Detail = '5' }) {
                    $file = Join-Path $folder "$([Guid]::NewGuid().ToString('N')).txt"
                    $action = New-ScheduledTaskAction -Execute "$system32\cmd.exe" -Argument "/d /c `"`"$exe`" hostile open . $($case.Name) > `"$file`" 2>&1`""
                    $null = Register-ScheduledTask -Force -TaskName $task -Action $action -Principal (New-ScheduledTaskPrincipal -UserId 'LOCALSERVICE' -LogonType ServiceAccount)
                    Start-ScheduledTask -TaskName $task
                    $said = ''
                    for ($i = 0; $i -lt 60 -and $said -notlike '*}*'; $i++) {
                        Start-Sleep -Milliseconds 500
                        if (Test-Path -LiteralPath $file) { $said = try { "$(Get-Content -LiteralPath $file -Raw)" } catch { '' } }
                    }
                    if ($said -notlike '{*}*') { throw "It said '$said'." }
                    "$($case.Name.Split('\')[-1]): $(Assert-Reply (ConvertFrom-Json $said) $case.Code $case.Detail)"
                }
            } finally {
                Unregister-ScheduledTask -TaskName $task -Confirm:$false -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    } finally { $control.Kill() }
    Step 'a client that hides who it is gets a refusal' {
        Assert-Reply (Invoke-Client $alice @('hostile', 'unidentified')) 'unidentified_client'
    }
    Step 'an oversized message is refused by its header' {
        Assert-Reply (Invoke-Client $alice @('hostile', 'oversize')) 'message_too_large'
    }
    Step 'silent clients block nobody' {
        $silent = Start-As $alice $exe @('hostile', 'silent', '40')
        if ($silent.StandardOutput.ReadLine() -ne 'holding') { throw 'The silent client did not start.' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $null = Assert-Reply (Invoke-Client $bob @('status')) 'disconnected'
        if ($silent.HasExited) { throw 'The silent connections were already gone.' }
        "another user was answered in $($clock.Elapsed.TotalSeconds.ToString('0.0')) s"
        Assert-Reply (Wait-Output $silent | ConvertFrom-Json) 'hung_up' '32 at once, 8 after *'
    }

    Step 'a program with fewer rights than its user is refused' {
        foreach ($name in $pipeName, $newMembersPipe) { "low integrity: $(Assert-Reply (Invoke-Client $alice @('hostile', 'weak', 'low', $name)) 'win32' '5')" }
        # Windows lets this one open the second pipe, so here it is the service that refuses.
        "restricted token: $(Assert-Reply (Invoke-Client $alice @('hostile', 'weak', 'restricted', $pipeName)) 'win32' '5')"
        Assert-Reply (Invoke-Client $alice @('hostile', 'weak', 'restricted', $newMembersPipe)) 'restricted_client'
    }

    # Membership counts at the moment of the request, not at the sign-in
    Step 'a user who is added connects at once, with the token from before' {
        $script:carolBefore = Start-Follower $carol
        Assert-Reply (Invoke-Follower $carolBefore @('status')) 'not_a_member'
        Add-Member $carol
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $null = Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected'
        "answered $($clock.ElapsedMilliseconds) ms after that"
        Assert-Token $carolBefore $false
        $null = Wait-Clean
        Assert-Reply (Invoke-Follower $carolBefore @('connect', $validProfile)) 'connected' '10.77.0.2/24, *'
        Assert-Traffic $carol
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
    }
    Step 'a user who is removed while connected loses the connection, and is refused at the next request' {
        $null = Assert-Reply (Invoke-Follower $carolBefore @('status')) 'connected'
        Remove-Member $carol
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Assert-Reply (Invoke-Follower $carolBefore @('disconnect')) 'not_a_member'
        "$(Wait-Clean), $($clock.Elapsed.TotalSeconds.ToString('0.0')) s after the removal"
        if ($clock.Elapsed.TotalSeconds -gt 20) { throw 'That took too long.' }
        Assert-NoTraffic $carol
        # Only the owner is told why, and for that has to be a member again.
        Add-Member $carol
        try { Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected' 'not_a_member*' } finally { Remove-Member $carol }
        Assert-Reply (Invoke-Follower $carolBefore @('connect', $validProfile)) 'not_a_member'
        if (@(Get-ServiceOpenVpn).Count) { throw 'OpenVPN was started.' }
        Save-ServiceLogs
    }
    Step 'a user who was removed is refused although the token still has the group' {
        $before = Start-Follower $bob
        $null = Assert-Reply (Invoke-Follower $before @('status')) 'disconnected'
        Remove-Member $bob
        try {
            Assert-Reply (Invoke-Follower $before @('status')) 'not_a_member'
            Assert-Token $before $true
            Assert-Reply (Invoke-Follower $before @('connect', $validProfile)) 'not_a_member'
        } finally { Add-Member $bob }
        Assert-Reply (Invoke-Follower $before @('status')) 'disconnected'
    }
    Step 'when the group is not there under its name, nobody is admitted' {
        Rename-LocalGroup -Name $groupName -NewName 'PassTunnel Proof'
        try { Assert-Reply (Invoke-Client $alice @('status')) 'not_a_member' } finally { Rename-LocalGroup -Name 'PassTunnel Proof' -NewName $groupName }
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
    }
    # Everybody who is signed in can open the second pipe, so this is what a user outside the group can do with it.
    Step 'a user outside the group keeps no member away' {
        Add-Member $carol
        $crowd = $flood = $null
        try {
            $crowd = Start-As $mallory $exe @('hostile', 'silent', '20', $newMembersPipe)
            if ($crowd.StandardOutput.ReadLine() -ne 'holding') { throw 'The silent client did not start.' }
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $null = Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected'
            if ($crowd.HasExited) { throw 'The silent connections were already gone.' }
            "with silent connections, a new member was answered after $($clock.ElapsedMilliseconds) ms"
            Assert-Reply (Wait-Output $crowd | ConvertFrom-Json) 'hung_up' '16 at once, 4 after *'

            $flood = Start-As $mallory $exe @('hostile', 'flood', $newMembersPipe, '15')
            if ($flood.StandardOutput.ReadLine() -ne 'flooding') { throw 'The flood did not start.' }
            Start-Sleep 1
            $times = foreach ($i in 1..5) {
                $clock = [Diagnostics.Stopwatch]::StartNew()
                $null = Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
                $clock.Elapsed.TotalSeconds
            }
            $slowest = ($times | Measure-Object -Maximum).Maximum
            # Told, not judged: until the next sign-in, a new member has no pipe that is kept from others.
            $reply = Invoke-Follower $carolBefore @('status')
            if ($flood.HasExited) { throw 'The flood was already over.' }
            "during a flood, alice was answered 5 times, within $($slowest.ToString('0.0')) s; a new member got: $($reply.code) $($reply.detail)"
            if ($slowest -gt 10) { throw 'That took too long.' }
            Assert-Reply (Wait-Output $flood | ConvertFrom-Json) 'flooded'
            Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected'
            if ((Get-ServiceEntry).State -ne 'Running') { throw 'The service has ended.' }
        } finally {
            foreach ($process in $crowd, $flood) { if ($process -and !$process.HasExited) { $process.Kill() } }
            Remove-Member $carol
        }
    }

    $serviceLog = Join-Path $stateDir 'service.log'
    function Get-LogCount([string]$End) { @(Get-Content -LiteralPath $serviceLog | Where-Object { $_.EndsWith($End) }).Count }
    $holders = [Collections.Generic.List[object]]::new()
    function Read-Line($Process, [string]$Like) {
        $line = $Process.StandardOutput.ReadLineAsync()
        if (!$line.Wait(60000) -or $line.Result -notlike $Like) { throw "Expected '$Like' from process $($Process.Id), got '$(if ($line.IsCompleted) { $line.Result })'." }
        $line.Result
    }
    function Start-Holder($User, [int]$Count, [string]$Name) {
        $process = Start-As $User $exe @('hostile', 'keep', "$Count", $Name, '600')
        $holders.Add($process)
        $null = Read-Line $process 'opened'
        $process
    }
    # A service that is killed cannot disconnect its clients. The next one needs both names, so a client must not be able to keep them.
    Step 'a client that keeps its end does not keep the name of a pipe whose server is gone' {
        foreach ($end in 'close', 'kill') {
            $name = "PassTunnelProofKept-$end"
            $server = Start-As $null $exe @('hostile', 'serve', $name, $end)
            try {
                $null = Read-Line $server 'waiting'
                $keeper = Start-Holder $null 1 $name
                if ($end -eq 'kill') {
                    $null = Read-Line $server 'connected'
                    # Shows that a name that is there is noticed.
                    $null = Assert-Reply (Invoke-Client $null @('hostile', 'claim', $name)) 'taken'
                    $server.Kill()
                    if (!$server.WaitForExit(5000)) { throw 'The server did not end.' }
                } else { $null = Read-Line $server 'closed' }
                "${end}: $(Assert-Reply (Invoke-Client $null @('hostile', 'claim', $name)) 'free')"
                $null = Read-Line $keeper 'holding 1, *'
                if ($keeper.HasExited) { throw 'The client is gone, so this shows nothing.' }
            } finally { foreach ($process in @($server) + $holders) { if (!$process.HasExited) { $process.Kill() } } }
        }
    }
    # These never close theirs.
    Step 'clients that never close their end stop neither the service nor its next start' {
        $holders.Clear()
        Add-Member $carol
        try {
            $null = Connect-Alice
            $id = (Get-ServiceEntry).ProcessId
            $crowd = Start-Holder $mallory 320 $newMembersPipe
            $null = Read-Line $crowd 'holding 320, *'
            Assert-Reply (Invoke-Client $alice @('status')) 'connected'
            Assert-Traffic $alice
            Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected'
            if ((Get-ServiceEntry).ProcessId -ne $id) { throw 'The service has started again.' }

            # A stop, with some that are not hung up yet.
            $null = Start-Holder $mallory 4 $newMembersPipe
            $null = Start-Holder $bob 4 $pipeName
            $clock = [Diagnostics.Stopwatch]::StartNew()
            Invoke-Tool "$system32\sc.exe" stop $serviceName
            $service = Wait-Service Stopped
            if ($service.ExitCode -ne 0) { throw "The service ended with $($service.ExitCode)." }
            "stopped in $($clock.Elapsed.TotalSeconds.ToString('0.0')) s"
            Start-OurService
            Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
            Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected'

            # A service that is killed cannot hang up. The next one still has to get both names at its first try: if it is refused the first, it ends and is not started
            # again, and without the second it serves no new member.
            $old = (Get-ServiceEntry).ProcessId
            $starts, $refused = (Get-LogCount 'service starts'), (Get-LogCount 'tried again until it works')
            $last = (Start-Holder $mallory 4 $newMembersPipe), (Start-Holder $bob 4 $pipeName)
            $killed = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fff')
            Invoke-Tool "$system32\taskkill.exe" /F /PID $old
            $null = Wait-Service Running $old
            foreach ($holder in $last) {
                $line = Read-Line $holder 'holding 4, *'
                # Otherwise they were hung up by the service that was still there.
                if ([string]::CompareOrdinal(($line -split ' ')[4], $killed) -lt 0) { throw "The clients were not connected any more when the service was killed at ${killed}, so this shows nothing: $line" }
                "killed at ${killed}: $line"
            }
            Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
            Assert-Reply (Invoke-Follower $carolBefore @('status')) 'disconnected'
            Assert-Reply (Invoke-Client $mallory @('status')) 'not_a_member'
            foreach ($holder in $holders) { if ($holder.HasExited) { throw 'A client that keeps its end is gone, so this shows nothing.' } }
            if ((Get-LogCount 'service starts') -ne $starts + 1) { throw 'It took more than one start.' }
            if ((Get-LogCount 'tried again until it works') -ne $refused) { throw 'The second name was not free.' }
            $null = Connect-Alice
            Assert-Traffic $alice
            Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
            Wait-Clean
        } finally {
            foreach ($holder in $holders) { if (!$holder.HasExited) { $holder.Kill() } }
            Remove-Member $carol
        }
    }

    # Dangerous profiles: each is the valid profile with one change
    Step 'dangerous profiles are refused' {
        # Other sessions were there before. Of each, service.log has two lines, and it writes openvpn.log anew.
        $null = Invoke-Client $alice @('disconnect')
        $null = Wait-Clean
        function Get-Traces {
            $log = Get-Item -LiteralPath (Join-Path $stateDir 'openvpn.log') -ErrorAction SilentlyContinue
            "sessions and starts: $(@(Get-Content -LiteralPath (Join-Path $stateDir 'service.log') | Where-Object { $_ -match ' (session started for |openvpn\.exe \d+ started)' }).Count), " +
                "openvpn.log: $(if ($log) { "$($log.LastWriteTimeUtc.Ticks) $((Get-FileHash -LiteralPath $log.FullName).Hash)" } else { 'none' })"
        }
        $before = Get-Traces
        $cases = [ordered]@{}
        foreach ($name in 'up', 'route-up', 'tls-verify', 'auth-user-pass-verify', 'dns-updown', 'script-security', 'plugin',
            'providers', 'pkcs11-providers', 'engine', 'management', 'log', 'log-append', 'status', 'writepid',
            'replay-persist', 'tls-export-cert', 'config', 'cd', 'dev-node', 'service', 'cryptoapicert') {
            $cases[$name] = @(($validText + "$name x`n"), 'config_not_allowed', "*${name}: *")
        }
        $cases['double quotes'] = @(($validText + "`"plugin`" x`n"), 'config_not_allowed', '*plugin*')
        $cases['single quotes'] = @(($validText + "'plugin' x`n"), 'config_not_allowed', '*plugin*')
        $cases['escaped'] = @(($validText + "\plugin x`n"), 'config_not_allowed', '*')
        $cases['dashes'] = @(($validText + "--plugin x`n"), 'config_not_allowed', '*plugin*')
        $cases['setenv opt'] = @(($validText + "setenv opt plugin x`n"), 'config_not_allowed', '*plugin*')
        $cases['connection block'] = @(($validText + "<connection>`nplugin x`n</connection>`n"), 'config_not_allowed', '*plugin*')
        $cases['plugin block'] = @(($validText + "<plugin>`nx`n</plugin>`n"), 'config_not_allowed', '*plugin*')
        $cases['after an end tag'] = @($validText.Replace("</ca>`n", "</ca>`nplugin x`n"), 'config_not_allowed', '*plugin*')
        $cases['file argument'] = @(($validText + "ca C:/x`n"), 'config_not_allowed', '*ca*')
        $cases['block-local'] = @(($validText + "redirect-gateway block-local`n"), 'config_not_allowed', '*block-local*')
        # OpenVPN splits a line at these too, and skips a byte order mark.
        $cases['vertical tab'] = @(($validText + "`vcryptoapicert x`n"), 'config_not_allowed', '*cryptoapicert: *')
        $cases['form feed'] = @(($validText + "redirect-gateway def1`fblock-local`n"), 'config_not_allowed', '*block-local*')
        $cases['byte order mark'] = @(("`u{FEFF}cryptoapicert x`n" + $validText), 'config_not_allowed', 'line 1: cryptoapicert: *')
        $cases['too large'] = @(($validText + ("# filler`n" * 15000)), 'config_too_large', '*')

        # One client per profile: Windows allows 1024 characters to start a program as another user.
        $file = Join-Path $profileDir 'refused.ovpn'
        $wrong = @(); $checked = 0
        foreach ($name in $cases.Keys) {
            $text, $code, $detail = $cases[$name]
            if ($text -ceq $validText) { throw "${name}: the profile was not changed." }
            [IO.File]::WriteAllText($file, $text)
            $replies = @(Invoke-Client $alice @('connect', $file))
            try {
                if ($replies.Count -ne 1) { throw "$($replies.Count) replies." }
                $null = Assert-Reply $replies[0] $code $detail
                # The app shows the line and the option by themselves.
                $line = $replies[0].line
                if ($code -ceq 'config_not_allowed' -and !($line.directive -and "$($replies[0].detail)".StartsWith("line $($line.number): $($line.directive): "))) {
                    throw "the line is '$($line.number) $($line.directive)', the detail $($replies[0].detail)"
                }
                $checked++
            } catch { $wrong += "${name}: $($_.Exception.Message)" }
        }
        if ($wrong.Count) { throw ($wrong -join '; ') }
        # Written out, so that a case lost on the way here is noticed.
        if ($checked -ne 36) { throw "Checked $checked profiles instead of 36." }
        $after = Get-Traces
        if ($after -cne $before) { throw "OpenVPN was started for a refused profile: $before; then $after" }
        "$checked profiles, each with the expected code"
    }

    # The tunnel
    Step 'a standard user connects, gets the token and disconnects' {
        Assert-NoTraffic $alice
        Connect-Alice
        Assert-Traffic $alice
        $reply = Invoke-Client $alice @('status')
        Assert-Reply $reply 'connected'
        Assert-Tunnel $reply '10.77.0.2; 10.77.0.0/24; ; '
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
        Wait-Clean
        Assert-NoTraffic $alice
    }
    Step 'openvpn.exe has few rights and is alone' {
        $null = Connect-Alice
        $process = @(Get-ServiceOpenVpn)[0]
        # LOCAL SERVICE, the integrity level of a user's program, and SeChangeNotifyPrivilege, which everybody has.
        Assert-Reply (Invoke-Client $null @('hostile', 'rights', "$($process.ProcessId)")) 'rights' 'S-1-5-19, integrity 0x2000, 1 privileges'
        # An older process can have had a parent with the same id.
        $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.ProcessId)" | Where-Object CreationDate -ge $process.CreationDate)
        if ($children.Count) { throw "It has started $($children.Name -join ', ')." }
        $servicePid = (Get-ServiceEntry).ProcessId
        if (@(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object OwningProcess -in $servicePid, $process.ProcessId).Count) {
            throw 'A port is still open.'
        }
        "driver open and traffic as that account"
        Assert-Traffic $alice
    }
    Step 'openvpn.exe takes no OpenSSL configuration from another OpenVPN' {
        $planted = Join-Path (Split-Path $openvpnBin) 'ssl\openssl.cnf'
        if (Test-Path -LiteralPath $planted) { throw "$planted is there already." }
        try {
            $null = New-Item -ItemType Directory -Force -Path (Split-Path $planted)
            Set-Content -LiteralPath $planted -Encoding ascii -Value 'openssl_conf = a', '[a]', 'ssl_conf = b', '[b]', 'system_default = c', '[c]', 'Ciphersuites = TLS_CHACHA20_POLY1305_SHA256'
            # First that the file has an effect where it is read.
            $theirs = Invoke-Limited "$openvpnBin\openvpn.exe" @('--show-tls')
            if ($theirs -notmatch 'TLS_CHACHA20_POLY1305_SHA256' -or $theirs -match 'TLS_AES_256_GCM_SHA384') { throw 'The other OpenVPN does not read the file, so this shows nothing.' }
            $null = Connect-Alice
            $line = (Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch 'Control Channel: TLS' | Select-Object -Last 1).Line
            if ($line -notmatch 'TLS_AES_256_GCM_SHA384') { throw "It uses the other one's configuration: $line" }
            'theirs has only the cipher of the planted file, ours its usual one'
        } finally { Remove-Item -LiteralPath $planted -Force -ErrorAction Ignore }
    }

    # Signing in. The server takes each code once.
    Step 'password and code, in each of the three ways' {
        $before = @(Get-SignIns)
        $expected = @()
        foreach ($way in 'appended', 'prepended', 'challenge') {
            $code = New-Code
            $secret = switch ($way) {
                'appended' { "$password$code" }
                'prepended' { "$code$password" }
                'challenge' { "SCRV1:$(Get-Base64 $password):$(Get-Base64 $code)" }
            }
            $reply = Connect-WithSignIn $secret
            $null = Assert-Reply $reply 'connected' '10.79.0.2/24, *'
            $null = Assert-SignInSent $reply $true
            $null = Assert-Traffic $alice '10.79.0'
            Assert-NoTrace @($secret, $password)
            $expected += "alice $way accepted"
        }
        $mtu = (Get-NetIPInterface -InterfaceIndex $adapterIndex -AddressFamily IPv4).NlMtu
        if ($mtu -ne 1400) { throw "The server's MTU of 1400 was not set, it is $mtu." }
        "MTU $mtu"
        Assert-SignIns $before $expected
    }
    Step 'a refused sign-in is told apart and not repeated' {
        $before = @(Get-SignIns)
        $reply = Connect-WithSignIn "wrong$(New-Code)"
        Assert-Reply $reply 'sign_in_refused'
        $null = Assert-SignInSent $reply $true
        # The code of an earlier connection, too.
        $code = New-Code
        $null = Assert-Reply (Connect-WithSignIn "$password$code") 'connected'
        $null = Assert-Reply (Connect-WithSignIn "$password$code") 'sign_in_refused'
        Assert-SignIns $before @('alice unknown refused', 'alice appended accepted', 'alice appended refused')
        Wait-Clean
        Assert-NoTrace @($password)
    }
    Step 'a code that was not sent is not lost' {
        $before = @(Get-SignIns)
        $reply = Connect-WithSignIn "$password$(New-Code)" 'one-time' $deadProfile
        Assert-Reply $reply 'connect_failed' 'openvpn_exited*'
        Assert-SignInSent $reply $false
        Assert-SignIns $before @()
        Wait-Clean
    }
    Step 'the next server gets the code when the first is not there' {
        $before = @(Get-SignIns)
        $reply = Connect-WithSignIn "$password$(New-Code)" 'one-time' $secondProfile
        Assert-Reply $reply 'connected' '10.79.0.2/24, *'
        $null = Assert-SignInSent $reply $true
        Assert-Traffic $alice '10.79.0'
        Assert-SignIns $before @('alice appended accepted')
    }
    Step 'a profile that wants a sign-in, without one' {
        $null = Invoke-Client $alice @('disconnect')
        $null = Wait-Clean
        Assert-Reply (Invoke-Client $alice @('connect', $signInProfile)) 'credentials_missing'
        Wait-Clean
    }
    # The server asks again after about 20 seconds.
    Step 'a code is not sent again when the server asks again' {
        $before = @(Get-SignIns)
        $null = Assert-Reply (Connect-WithSignIn "$password$(New-Code)") 'connected'
        for ($i = 0; $i -lt 45 -and @(Get-ServiceOpenVpn).Count; $i++) { Start-Sleep 1 }
        Wait-Clean
        Assert-Reply (Invoke-Client $alice @('status')) 'sign_in_expired'
        Assert-SignIns $before @('alice appended accepted')
    }
    Step 'a password without a code is' {
        $before = @(Get-SignIns)
        $null = Assert-Reply (Connect-WithSignIn $password 'password') 'connected'
        Wait-NewSignIn
        Assert-Reply (Invoke-Client $alice @('status')) 'connected'
        Assert-Traffic $alice '10.79.0'
        Assert-SignIns $before @('alice password accepted', 'alice password accepted')
        Assert-NoTrace @($password)
    }
    Step 'with a session token from the server, the connection goes on' {
        $before = @(Get-SignIns)
        $null = Assert-Reply (Connect-WithSignIn "$password$(New-Code)" 'one-time' $tokenProfile) 'connected'
        # OpenVPN leaves the token itself out.
        if (!(Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch 'auth-tokenSESS_ID' -Quiet)) { throw 'There was no token.' }
        Wait-NewSignIn
        Assert-Reply (Invoke-Client $alice @('status')) 'connected'
        Assert-Traffic $alice '10.80.0'
        Assert-SignIns $before @('alice appended accepted')
        Assert-NoTrace @($password)
    }
    Step 'over TCP: sign-in, route, DNS and a clean end' {
        $before = @(Get-SignIns)
        $reply = Connect-WithSignIn "$password$(New-Code)" 'one-time' $tcpProfile
        Assert-Reply $reply 'connected' '10.87.0.2/24, *; 1 routes; DNS 10.87.0.1 for corp.example'
        if (!(Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch 'TCP_CLIENT link remote' -Quiet)) { throw 'It was not over TCP.' }
        # This server pushes it (issue #437).
        if (!(Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch "Pushed option removed by filter: 'route-delay 0'" -Quiet)) { throw 'The pushed route-delay was not dropped.' }
        if (Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch 'TEST ROUTES' -Quiet) { throw 'OpenVPN looks for its routes.' }
        Assert-Traffic $alice '10.87.0' '10.99.0.1'
        Assert-Name "$(New-Label).corp.example" '10.99.0.1' 'tcp'
        Assert-SignIns $before @('alice appended accepted')
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
        Assert-AllUndone
    }
    Step 'over TCP, a server that goes away ends the session' {
        $null = Assert-Reply (Connect-WithSignIn "$password$(New-Code)" 'one-time' $tcpProfile) 'connected'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        # It closes every connection and begins anew.
        Invoke-Linux pkill -USR1 -f 'openvpn --config tcp-server.conf'
        for ($i = 0; $i -lt 90 -and (Invoke-Client $alice @('status')).code -ceq 'connected'; $i++) { Start-Sleep -Milliseconds 500 }
        "$($clock.Elapsed.TotalSeconds.ToString('0.0')) s later: $(Assert-Reply (Invoke-Client $alice @('status')) 'disconnected' 'server_lost*')"
        Assert-AllUndone
    }
    # The service leaves the line out (issue #437).
    Step 'a profile with route-delay connects at once' {
        foreach ($case in @{ Path = $delayProfile; Network = '10.79.0'; Address = '10.79.0.1' }, @{ Path = $tcpDelayProfile; Network = '10.87.0'; Address = '10.99.0.1' }) {
            $code = New-Code
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $reply = Connect-WithSignIn "$password$code" 'one-time' $case.Path
            $clock.Stop()
            $null = Assert-Reply $reply 'connected' "$($case.Network).2/24, *"
            if (Select-String -LiteralPath (Join-Path $stateDir 'openvpn.log') -SimpleMatch 'TEST ROUTES' -Quiet) { throw 'OpenVPN still looks for its routes.' }
            if ($clock.Elapsed.TotalSeconds -gt 15) { throw "It took $($clock.Elapsed.TotalSeconds) s." }
            "connected after $($clock.Elapsed.TotalSeconds.ToString('0.0')) s"
            $null = Assert-Traffic $alice $case.Network $case.Address
        }
        $null = Invoke-Client $alice @('disconnect')
        Wait-Clean
    }

    Step 'while connected, nobody else gets in the way' {
        $null = Connect-Alice
        Assert-Reply (Invoke-Client $alice @('connect', $validProfile)) 'already_connected'
        Assert-Reply (Invoke-Client $bob @('connect', $validProfile)) 'in_use'
        Assert-Reply (Invoke-Client $bob @('status')) 'disconnected'
        Assert-Reply (Invoke-Client $bob @('disconnect')) 'not_owner'
        Assert-Reply (Invoke-Client $mallory @('disconnect')) 'not_a_member'
        Assert-Reply (Invoke-Client $alice @('hostile', 'read', $validProfile)) 'read'
        Assert-Reply (Invoke-Client $alice @('hostile', 'read', (Join-Path $stateDir 'openvpn.log'))) 'win32' '5'
        Assert-Traffic $alice
    }

    # The app and the service as one
    Step 'the app: a file becomes a profile, connects with a one-time code, is found again and disconnects' {
        $null = Invoke-Client $alice @('disconnect')
        $null = Wait-Clean
        $before = @(Get-SignIns)
        Invoke-App $alice 'connected'
        # The server takes each code once, so a code sent twice would be refused here.
        Assert-SignIns $before @('alice appended accepted', 'alice appended accepted')
        Assert-AllUndone
        Assert-NoTrace @($password)
    }
    Step 'the app connects again after a drop, a silent server and a pause, and not after a cancel' {
        $before = @(Get-SignIns)
        "sleep on this machine: $((& "$system32\powercfg.exe" /a | Where-Object { $_.Trim() }) -join ' ' -replace '\s+', ' ')"
        Invoke-AppReconnect $alice 'reconnected'
        # Six connects, each with a code of its own: the server refuses one that comes twice.
        Assert-SignIns $before @(@('alice appended accepted') * 6)
        Assert-AllUndone
        Assert-NoTrace @($password)
    }
    Step 'the app of a user outside the group says so' {
        $before = @(Get-SignIns)
        Invoke-App $mallory 'NoAccess'
        Assert-SignIns $before @()
    }
    Step 'the app says that the service does not run' {
        Invoke-Tool "$system32\sc.exe" stop $serviceName
        $null = Wait-Service Stopped
        try { Invoke-App $bob 'NotRunning' } finally { Start-OurService }
    }

    # Another OpenVPN on the service's adapter. Its server never answers, so it only holds the adapter.
    Step 'an adapter another OpenVPN has opened is left to it' {
        $null = Invoke-Client $alice @('disconnect')
        $null = Wait-Clean
        $other = Start-OtherOpenVpn
        try {
            Wait-OtherLog $other 'link remote:'
            $reply = Invoke-Client $alice @('connect', $validProfile)
            Save-ServiceLogs
            # Which one depends on whether Windows already shows the adapter as in use.
            if ($reply.code -ceq 'connect_failed') { Assert-Reply $reply 'connect_failed' 'openvpn_exited*' }
            else { Assert-Reply $reply 'adapter_in_use' }
            if ($other.HasExited) { throw 'The other OpenVPN ended.' }
            if (@(Get-NetIPAddress -InterfaceIndex $adapterIndex | Where-Object IPAddress -like '10.77.*').Count) {
                throw 'The service left an address on the adapter.'
            }
        } finally { Stop-OtherOpenVpn $other }
        Wait-Clean
    }
    Step 'another OpenVPN cannot open the adapter while connected' {
        $null = Connect-Alice
        $other = Start-OtherOpenVpn
        try {
            if (!$other.WaitForExit(15000)) { throw 'The other OpenVPN did not give up.' }
            Wait-OtherLog $other "Failed to open ovpn-dco adapter: $adapterName"
        } finally { Stop-OtherOpenVpn $other }
        Assert-Traffic $alice
        Assert-Reply (Invoke-Client $alice @('status')) 'connected'
    }

    # Nothing here asks the service to disconnect or for its status until the network is clean again.
    Step 'openvpn.exe killed' {
        $null = Connect-Alice
        $null = Assert-Traffic $alice
        $process = @(Get-ServiceOpenVpn)[0].ProcessId
        Invoke-Tool "$system32\taskkill.exe" /F /PID $process
        Wait-Clean
        Assert-NoTraffic $alice
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected' 'openvpn_exited'
    }
    Step 'service process killed' {
        $null = Connect-Alice
        $null = Assert-Traffic $alice
        $old = (Get-ServiceEntry).ProcessId
        Invoke-Tool "$system32\taskkill.exe" /F /PID $old
        Wait-Clean
        $null = Wait-Service Running $old
        Assert-NoTraffic $alice
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
    }
    Step 'service stopped while connected' {
        $null = Connect-Alice
        $null = Assert-Traffic $alice
        Invoke-Tool "$system32\sc.exe" stop $serviceName
        $service = Wait-Service Stopped
        if ($service.ExitCode -ne 0) { throw "The service ended with $($service.ExitCode)." }
        Wait-Clean
        Assert-NoTraffic $alice
        Start-OurService
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
    }
    Step 'a tunnel that would take over another route is refused' {
        $null = Invoke-Client $alice @('disconnect')
        $null = Wait-Clean
        $uplink = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Sort-Object RouteMetric | Select-Object -First 1).ifIndex
        $null = New-NetRoute -DestinationPrefix '10.77.0.0/16' -InterfaceIndex $uplink -NextHop '0.0.0.0' -PolicyStore ActiveStore
        try { Assert-Reply (Invoke-Client $alice @('connect', $validProfile)) 'route_conflict' }
        finally {
            Save-ServiceLogs
            Remove-NetRoute -DestinationPrefix '10.77.0.0/16' -InterfaceIndex $uplink -PolicyStore ActiveStore -Confirm:$false
        }
        Wait-Clean
    }

    # Routes and DNS. First what the checks below rest on: without a tunnel, each of these works.
    Step 'without a tunnel, DNS and IPv6 go their usual way' {
        Assert-AllUndone
        Wait-ServerLink
        if (!(Test-DnsServer $serverAddress)) { throw 'The decoy does not answer.' }
        if (!(Test-DnsServer $oldServer $uplinkAddress)) { throw "The runner's DNS server does not answer." }
        if (!(Test-DnsServerByTcp $oldServer $uplinkAddress)) { throw "The runner's DNS server does not answer by TCP." }
        if (!(Test-DualSocket $oldServer 53 $uplinkAddress)) { throw "The runner's DNS server does not answer a socket for both kinds of addresses." }
        foreach ($page in '10.90.0.1:18081', '[fd77:77::1]:18082') {
            $body = Get-PlainPage $page
            if ($body -cne 'plain') { throw "${page}: $body" }
        }
        'the decoy, the old DNS server by UDP and TCP, IPv4 and IPv6 answer'
    }
    Step 'split tunnel: a network behind the server and its names' {
        # Windows has an answer from before the connect, and must not go on using it.
        $known = "$(New-Label).corp.example"
        Assert-Name $known '192.0.2.99' 'decoy'
        Connect-Alice $splitProfile $splitDetail
        Assert-Tunnel (Invoke-Client $alice @('status')) '10.81.0.2; 10.81.0.0/24 10.99.0.0/24; 10.81.0.1; corp.example'
        Assert-Traffic $alice '10.81.0' '10.99.0.1'
        $answer = @(Resolve-DnsName -Name $known -Type A -DnsOnly | Where-Object Type -eq 'A').IPAddress -join ','
        if ($answer -ne '10.99.0.1') { throw "$known is still $answer." }
        Assert-Name "$(New-Label).corp.example" '10.99.0.1' 'split'
        Assert-Name 'corp.example' '10.99.0.1' 'split'
        Assert-Name "$(New-Label).proof.example" '192.0.2.99' 'decoy'
        # As a program of the user does it.
        Assert-Traffic $alice '10.81.0' "$(New-Label).corp.example"
        if ((Get-PlainPage '[fd77:77::1]:18082') -cne 'plain') { throw 'A split tunnel stopped IPv6.' }
        Assert-NoFilter
        $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
        Assert-AllUndone
        # The answer from the tunnel is forgotten as well.
        $answer = @(Resolve-DnsName -Name $known -Type A -DnsOnly | Where-Object Type -eq 'A').IPAddress -join ','
        if ($answer -ne '192.0.2.99') { throw "$known is still $answer." }
    }
    # The server pushes a search domain. With it on the adapter, Windows asked that server for "wpad" and short names (WINDOWS_PRIVILEGED_SERVICE.md).
    # Windows asks for a short name with the suffix of an adapter only through that adapter. The runner's own suffix is on one from which the
    # decoy is not reached. So the one from which it is gets a suffix here, as in an office, and the same is asked without the tunnel first.
    Step 'with split DNS, short names are not asked for at the VPN' {
        $clean = $baseline
        try {
            Set-DnsClient -InterfaceIndex $wslIndex -ConnectionSpecificSuffix 'office.example'
            $baseline = Get-ComparableState
            $name = New-Label
            $alone = Find-ShortName $name
            "without the tunnel: $alone"
            if (@(Get-DnsQueries) -cnotcontains "decoy $name.office.example 1") { throw "Without a tunnel the decoy does not see a short name, so the rest would prove nothing. $alone" }

            $before = @(Get-DnsQueries).Count
            $said = Connect-Alice $splitProfile $splitDetail
            $said
            if ($said -cnotcontains 'left out: search domain corp.example (only some names go to the VPN)') { throw 'The reply does not say that the search domain was left out.' }
            Assert-Traffic $alice '10.81.0' '10.99.0.1'
            $name = New-Label
            $with = Find-ShortName $name
            $with
            # Shows that the VPN's server would have written down a question.
            $known = "$(New-Label).corp.example"
            Assert-Name $known '10.99.0.1' 'split'
            $seen = @(Get-DnsQueries | Select-Object -Skip $before)
            $wrong = @($seen | Where-Object { ($_.StartsWith('split ') -and $_ -notlike "split $known *") -or $_ -like "* $name.corp.example *" })
            if ($wrong.Count) { throw "Asked because of the search domain: $($wrong -join ', ')." }
            if ($seen -cnotcontains "decoy $name.office.example 1") { throw "With the tunnel the short name does not go where it went without. $with" }
            "the proxy was looked for at: $(@($seen | Where-Object { $_ -like '* wpad.*' } | Sort-Object -Unique) -join ', ')"
            $null = Invoke-Client $alice @('disconnect')
            Assert-AllUndone
        } finally {
            $baseline = $clean
            Set-DnsClient -InterfaceIndex $wslIndex -ResetConnectionSpecificSuffix
        }
        Wait-Clean
    }
    Step 'a pushed network around the VPN server does not cut it off' {
        Connect-Alice (Join-Path $profileDir 'narrow.ovpn') '10.85.0.2/24, *; 1 routes; DNS as before'
        $way = @(Get-NetRoute -DestinationPrefix '10.90.0.1/32')
        if ($way.Count -ne 1 -or $way[0].InterfaceIndex -ne $wslIndex -or $way[0].NextHop -ne $serverAddress) { throw 'The way to the server is missing.' }
        if (!@(Get-NetRoute -DestinationPrefix '10.90.0.0/24' -InterfaceIndex $adapterIndex).Count) { throw 'The pushed route is missing.' }
        # Now only the service's route to the server keeps the server out of the tunnel. Long enough for its pings to be missed, had the
        # tunnel lost its way (keepalive 5 30).
        Remove-NetRoute -DestinationPrefix $testRoute -InterfaceIndex $wslIndex -PolicyStore ActiveStore -Confirm:$false
        try {
            Start-Sleep 35
            Assert-Reply (Invoke-Client $alice @('status')) 'connected'
            Assert-Traffic $alice '10.85.0'
        } finally { $null = New-NetRoute -DestinationPrefix $testRoute -InterfaceIndex $wslIndex -NextHop $serverAddress -PolicyStore ActiveStore }
        $null = Invoke-Client $alice @('disconnect')
        Assert-AllUndone
    }
    Step 'a hostile server gets no more than its own networks' {
        $programs = @(Get-CimInstance Win32_Process -Filter "Name='calc.exe' OR Name='CalculatorApp.exe'").Count
        $said = Connect-Alice (Join-Path $profileDir 'hostile.ovpn') '10.83.0.2/24, *; 1 routes; DNS 10.83.0.1 for every name'
        $said
        foreach ($reason in '*this computer is in that network*', '*127.0.0.0/8 (not allowed*', '*224.0.0.0/4 (not allowed*',
            '*10.98.0.0/16 (unknown gateway*', '*2001:db8:5::/48 (IPv6*', '*fd00::2/64 (IPv6*', '*fd00::1*') {
            if (!@($said | Where-Object { $_ -clike "left out: $reason" }).Count) { throw "The reply does not say '$reason'." }
        }
        # Nobody misses that one, so only the log has it.
        if (@($said | Where-Object { $_ -clike '*the VPN server itself*' }).Count) { throw 'The reply warns of the route to the VPN server.' }
        $lastLines = @(Get-Content -LiteralPath (Join-Path $stateDir 'service.log') -Tail 60)
        if (!@($lastLines | Where-Object { $_ -clike '*not needed: route */32 (the VPN server itself)' }).Count) { throw 'The log does not have the route to the VPN server.' }
        $routes = @(Get-NetRoute -InterfaceIndex $adapterIndex -AddressFamily IPv4 | Where-Object DestinationPrefix -notlike '10.83.0.*' |
            Where-Object DestinationPrefix -notin '224.0.0.0/4', '255.255.255.255/32', '169.254.0.0/16' | Where-Object DestinationPrefix -notlike '169.254.*').DestinationPrefix -join ', '
        if ($routes -cne '10.99.0.0/24') { throw "The adapter has the routes $routes." }
        Assert-Traffic $alice '10.83.0' '10.99.0.1'
        Assert-Name "$(New-Label).proof.example" '192.0.2.98' 'hostile'
        if (@(Get-CimInstance Win32_Process -Filter "Name='calc.exe' OR Name='CalculatorApp.exe'").Count -gt $programs) { throw 'A pushed program was started.' }
        $null = Invoke-Client $alice @('disconnect')
        Assert-AllUndone
    }
    Step 'a DNS server that cannot be one ends the connect' {
        Assert-Reply (Invoke-Client $alice @('connect', (Join-Path $profileDir 'loopback-dns.ovpn'))) 'dns_not_allowed'
        Save-ServiceLogs
        Assert-AllUndone
    }

    Step 'full tunnel: everything goes through it, and DNS and IPv6 nowhere else' {
        Invoke-WithFullTunnel {
            Assert-FullTunnel
            "$(Get-FilterCount) filters"
            Find-ShortName (New-Label)
            if (!(Test-DualSocket '198.51.100.7' 18080 '' "token=$Token")) { throw 'A socket for both kinds of addresses does not get through the tunnel.' }
            if (Test-DualSocket $oldServer 53 $uplinkAddress) { throw "Such a socket can still ask the runner's DNS server past the tunnel." }
            $before = @(Get-DnsQueries).Count
            # Otherwise a missing answer would say nothing about the filter.
            Wait-ServerLink
            if (Test-DnsServer $serverAddress) { throw 'A program can still ask the DNS server of another adapter.' }
            if (Test-DnsServer $oldServer $uplinkAddress) { throw "A program can still ask the runner's DNS server past the tunnel." }
            if (Test-DnsServerByTcp $oldServer $uplinkAddress) { throw "A program can still ask the runner's DNS server by TCP." }
            $seen = @(Get-DnsQueries | Select-Object -Skip $before | Where-Object { $_.StartsWith('decoy ') -and $_ -like '*.example *' })
            if ($seen.Count) { throw "Questions left elsewhere: $($seen -join ', ')." }
            $body = Get-PlainPage '[fd77:77::1]:18082'
            if ($body -notin 'curl exit 7', 'curl exit 28') { throw "IPv6 goes around the tunnel: $body." }
            # The networks this computer is in keep working, as on the Mac.
            if ((Get-PlainPage '10.90.0.1:18081') -cne 'plain') { throw 'Another network of this computer was cut off.' }
        }
        Assert-AllUndone
        if (!(Test-DnsServer $oldServer $uplinkAddress)) { throw "The runner's DNS server is still blocked." }
        if ((Get-PlainPage '[fd77:77::1]:18082') -cne 'plain') { throw 'IPv6 is still blocked.' }
    }
    Step 'full tunnel, openvpn.exe killed' {
        Invoke-WithFullTunnel {
            $null = Assert-FullTunnel
            Invoke-Tool "$system32\taskkill.exe" /F /PID (@(Get-ServiceOpenVpn)[0].ProcessId)
            Assert-AllUndone
        }
    }
    Step 'full tunnel, service killed' {
        Invoke-WithFullTunnel {
            $null = Assert-FullTunnel
            $old = (Get-ServiceEntry).ProcessId
            Invoke-Tool "$system32\taskkill.exe" /F /PID $old
            # Windows takes the filters back by itself. The service does the rest when it starts again.
            Assert-NoFilter
            Assert-AllUndone
            $null = Wait-Service Running $old
        }
    }
    Step 'full tunnel, service stopped' {
        Invoke-WithFullTunnel {
            $null = Assert-FullTunnel
            Invoke-Tool "$system32\sc.exe" stop $serviceName
            $null = Wait-Service Stopped
            Assert-AllUndone
            Start-OurService
        }
    }
    Step 'another VPN that has all traffic is left alone' {
        # The way everything takes anyway, so the runner notices nothing. Not the lower half: the tunnel's own address is in it, and the
        # service would refuse that before it looks at any route.
        $null = New-NetRoute -DestinationPrefix '128.0.0.0/1' -InterfaceIndex $uplink.ifIndex -NextHop $uplink.NextHop -PolicyStore ActiveStore
        try { Invoke-WithFullTunnel { Assert-Reply (Invoke-Client $alice @('connect', $fullProfile)) 'route_conflict' 'another adapter has the route 128.0.0.0/1' } }
        finally {
            Save-ServiceLogs
            Remove-NetRoute -DestinationPrefix '128.0.0.0/1' -InterfaceIndex $uplink.ifIndex -PolicyStore ActiveStore -Confirm:$false
        }
        Assert-AllUndone
    }

    Step 'split tunnel, openvpn.exe killed' {
        $null = Connect-Alice $splitProfile $splitDetail
        Invoke-Tool "$system32\taskkill.exe" /F /PID (@(Get-ServiceOpenVpn)[0].ProcessId)
        Assert-AllUndone
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected' 'openvpn_exited'
    }
    Step 'a restart of Windows, and a journal that was cut off' {
        # A restart cannot be tried on the runner. This is what one leaves: a dead service, no routes, and what is in the registry.
        Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= ''
        try {
            $null = Connect-Alice $splitProfile $splitDetail
            Invoke-Tool "$system32\taskkill.exe" /F /PID (Get-ServiceEntry).ProcessId
            $null = Wait-Service Stopped
            for ($i = 0; $i -lt 50 -and @(Get-ServiceOpenVpn).Count; $i++) { Start-Sleep -Milliseconds 200 }
            Remove-NetRoute -DestinationPrefix '10.99.0.0/24' -InterfaceIndex $adapterIndex -Confirm:$false -ErrorAction SilentlyContinue
            $left = @(Compare-Object $baseline (Get-ComparableState) | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" })
            if (!@($left | Where-Object { $_ -like '=> name rule *' }).Count) { throw 'Nothing was left, so this shows nothing about the journal.' }
            "left by the dead service: $($left -join ', ')"
            [IO.File]::AppendAllText((Join-Path $stateDir 'journal.json'), '{"Number":99,"Change":{"$type":"rou')
            Start-OurService
            Assert-AllUndone
            if (Test-Path -LiteralPath (Join-Path $stateDir 'journal.json')) { throw 'The journal is still there.' }
        } finally {
            Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= restart/1000
            if ((Get-ServiceEntry).State -ne 'Running') { Start-OurService }
        }
    }
    Step 'the adapter is deleted while the service is dead' {
        Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= ''
        try {
            $null = Connect-Alice $splitProfile $splitDetail
            Invoke-Tool "$system32\taskkill.exe" /F /PID (Get-ServiceEntry).ProcessId
            $null = Wait-Service Stopped
            for ($i = 0; $i -lt 50 -and @(Get-ServiceOpenVpn).Count; $i++) { Start-Sleep -Milliseconds 200 }
            Invoke-Tool "$openvpnBin\tapctl.exe" delete $adapterName
            $script:adapterCreated = $false
            if (!(Test-Path -LiteralPath (Join-Path $stateDir 'journal.json'))) { throw 'There is no journal, so this shows nothing.' }
            Start-OurService
            if (Test-Path -LiteralPath (Join-Path $stateDir 'journal.json')) { throw 'The journal is still there.' }
            if (@(Get-ChildItem -LiteralPath $nameRules -ErrorAction SilentlyContinue | Where-Object PSChildName -like 'PassTunnel-*').Count) { throw 'The name rule is still there.' }
            if (@(Get-NetRoute -DestinationPrefix '10.99.0.0/24' -ErrorAction SilentlyContinue).Count) { throw 'The route is still there.' }
            Assert-NoFilter
            Assert-Name "$(New-Label).corp.example" '192.0.2.99' 'decoy'
            Assert-Reply (Invoke-Client $alice @('connect', $splitProfile)) 'adapter_missing'
        } finally {
            if (!$adapterCreated) {
                Invoke-Tool "$openvpnBin\tapctl.exe" create --name $adapterName --hwid ovpn-dco
                $script:adapterCreated = $true
                $script:adapterGuid = (Get-NetAdapter -Name $adapterName).InterfaceGuid
                Set-AdapterRecord
                $script:adapterIndex = (Get-NetAdapter -Name $adapterName).ifIndex
                $script:baseline = Get-SettledState
            }
            Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= restart/1000
            if ((Get-ServiceEntry).State -ne 'Running') { Start-OurService }
        }
        # With a new adapter it goes on.
        $null = Connect-Alice $splitProfile $splitDetail
        Assert-Traffic $alice '10.81.0' '10.99.0.1'
        $null = Invoke-Client $alice @('disconnect')
        Assert-AllUndone
    }
    Step 'a session that loses a route or its DNS rule ends' {
        foreach ($loss in @(
                @{ Reason = 'route_lost'; Do = { Remove-NetRoute -DestinationPrefix '10.99.0.0/24' -InterfaceIndex $adapterIndex -Confirm:$false } },
                @{ Reason = 'dns_lost'; Do = { Get-ChildItem -LiteralPath $nameRules | Where-Object PSChildName -like 'PassTunnel-*' | Remove-Item } })) {
            $null = Connect-Alice $splitProfile $splitDetail
            & $loss.Do
            $null = Assert-AllUndone
            Assert-Reply (Invoke-Client $alice @('status')) 'disconnected' $loss.Reason
        }
    }
    # Several connections. The other adapters go again afterwards.
    Step 'with one adapter there is one connection' {
        Connect-Named 'split' $splitDetail
        Assert-Reply (Invoke-Client $alice @('connect-as', 'valid', $validProfile)) 'too_many_connections'
        Assert-Several 'split'
        Disconnect-All
    }
    try {
        Step 'an adapter for each of four connections' {
            foreach ($name in $moreAdapters) {
                Invoke-Tool "$openvpnBin\tapctl.exe" create --name $name --hwid ovpn-dco
                $moreCreated.Add($name)
            }
            $script:oldBaseline = $baseline
            $script:baseline = Get-SettledState
            # Of somebody else, as far as the service knows.
            $null = Connect-Named 'split' $splitDetail
            "not in the record: $(Assert-Reply (Invoke-Client $alice @('connect-as', 'valid', $validProfile)) 'too_many_connections')"
            $null = Disconnect-All
            Set-AdapterRecord $moreAdapters
        }
        Step 'four connections at once, and no fifth' {
            Connect-Named 'valid'
            Connect-Named 'split' $splitDetail
            Connect-Named 'narrow'
            Assert-Several 'valid', 'split', 'narrow'
            # It wants every name, and a network that another one has already.
            $said = Connect-Named 'hostile'
            $said
            if (!@($said | Where-Object { $_ -like 'left out: *10.99.0.0/24*' }).Count) { throw 'The reply does not say that the network of the other one was left out.' }
            Assert-Several 'valid', 'split', 'narrow', 'hostile'
            Assert-Reply (Invoke-Client $alice @('connect-as', 'fifth', $validProfile)) 'too_many_connections'
            Assert-Reply (Invoke-Client $alice @('connect-as', 'split', $splitProfile)) 'already_connected'
            Assert-Reply (Invoke-Client $alice @('connect', $validProfile)) 'already_connected'
            Assert-Reply (Invoke-Client $bob @('connect-as', 'valid', $validProfile)) 'in_use'
            Assert-Reply (Invoke-Client $bob @('disconnect')) 'not_owner'
            $of = Invoke-Client $bob @('sessions')
            if ($of.code -cne 'disconnected' -or @($of.sessions).Count) { throw 'Another user hears of the sessions.' }
            Assert-NoTrace @($password)
            Assert-Several 'valid', 'split', 'narrow', 'hostile'
            Disconnect-All
        }
        Step 'one ends, is killed or loses its server, and the others go on' {
            $null = Connect-Named 'valid'
            $null = Connect-Named 'split' $splitDetail
            $null = Connect-Named 'narrow'
            Disconnect-Named 'split'
            Assert-Several 'valid', 'narrow'
            Assert-Name "$(New-Label).corp.example" '192.0.2.99' 'decoy'
            $null = Connect-Named 'split' $splitDetail
            Assert-Several 'valid', 'narrow', 'split'

            Invoke-Tool "$system32\taskkill.exe" /F /PID $started['narrow']
            Wait-End 'narrow' 'openvpn_exited' 15
            Assert-Several 'valid', 'split'

            Invoke-Linux pkill -STOP -f 'openvpn --config server.conf'
            try {
                Wait-End 'valid' 'server_lost' 60
                Assert-Several 'split'
            } finally { Invoke-Linux pkill -CONT -f 'openvpn --config server.conf' }
            # A route of one that is lost ends that one.
            $null = Connect-Named 'narrow'
            Remove-NetRoute -DestinationPrefix '10.99.0.0/24' -Confirm:$false
            Wait-End 'split' 'route_lost' 15
            Assert-Several 'narrow'
            Disconnect-All
        }
        Step 'several start at the same moment, and one starts while another ends' {
            $all = 'valid', 'split', 'narrow'
            $clients = foreach ($id in $all) { Start-As $alice $exe @('connect-as', $id, (Join-Path $profileDir "$id.ovpn")) }
            foreach ($client in $clients) { $null = Assert-Reply (ConvertFrom-Json (Wait-Output $client)) 'connected' }
            Save-ServiceLogs
            $ids = @(Get-Sessions).profileId
            if ((@($ids | Sort-Object) -join ' ') -cne 'narrow split valid') { throw "There are: $($ids -join ', ')." }
            $null = Assert-Traffic $alice
            $null = Assert-Traffic $alice '10.85.0'
            $null = Assert-Traffic $alice '10.81.0' '10.99.0.1'
            foreach ($round in 1..4) {
                $ending, $starting = $round % 2 ? ('split', 'hostile') : ('hostile', 'split')
                $session = (Get-Sessions | Where-Object profileId -ceq $ending).sessionId
                $start = Start-As $alice $exe @('connect-as', $starting, (Join-Path $profileDir "$starting.ovpn"))
                Start-Sleep -Milliseconds (300 * $round)
                $null = Assert-Reply (Invoke-Client $alice @('end', $session)) 'disconnected' 'requested'
                $null = Assert-Reply (ConvertFrom-Json (Wait-Output $start)) 'connected'
                $null = Assert-Traffic $alice
                $null = Assert-Traffic $alice '10.85.0'
            }
            'three at once, then four rounds'
            Disconnect-All
        }
        Step 'two that give this computer an address in the same network' {
            foreach ($pair in @('valid', 'overlap'), @('overlap', 'valid')) {
                $null = Connect-Named $pair[0]
                $reply = Invoke-Client $alice @('connect-as', $pair[1], (Join-Path $profileDir "$($pair[1]).ovpn"))
                "$($pair[1]) after $($pair[0]): $(Assert-Reply $reply 'address_conflict' $pair[0])"
                Assert-Several $pair[0]
                $null = Disconnect-All
            }
        }
        Step 'openvpn.exe of two and the service are gone, as after a restart of Windows' {
            Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= ''
            try {
                $null = Connect-Named 'split' $splitDetail
                $null = Connect-Named 'narrow'
                Invoke-Tool "$system32\taskkill.exe" /F /PID (Get-ServiceEntry).ProcessId
                $null = Wait-Service Stopped
                for ($i = 0; $i -lt 50 -and @(Get-ServiceOpenVpn).Count; $i++) { Start-Sleep -Milliseconds 200 }
                if (@(Get-ServiceOpenVpn).Count) { throw 'An openvpn.exe has outlived the service.' }
                $journals = @(Get-ChildItem -LiteralPath $stateDir -Filter 'journal*.json' | Sort-Object Name).Name -join ', '
                if ($journals -cne 'journal-2.json, journal.json' -and $journals -cne 'journal.json, journal-2.json') { throw "The journals are '$journals'." }
                if (!@(Compare-Object $baseline (Get-ComparableState)).Count) { throw 'Nothing was left, so this shows nothing.' }
                Start-OurService
                Assert-AllUndone
                if (@(Get-ChildItem -LiteralPath $stateDir -Filter 'journal*.json').Count) { throw 'A journal is still there.' }
            } finally {
                Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= restart/1000
                if ((Get-ServiceEntry).State -ne 'Running') { Start-OurService }
            }
            $null = Connect-Named 'split' $splitDetail
            $null = Connect-Named 'valid'
            $old = (Get-ServiceEntry).ProcessId
            Invoke-Tool "$system32\taskkill.exe" /F /PID $old
            Assert-AllUndone
            $null = Wait-Service Running $old
            "killed with two, and started again by Windows"
        }
        Step 'all traffic in one, after a split one' {
            $null = Connect-Named 'split' $splitDetail
            Invoke-WithFullTunnel {
                Connect-Named 'full'
                Assert-Several 'split', 'full'
                $before = @(Get-DnsQueries).Count
                if (Test-DnsServer $serverAddress) { throw 'A program can ask the DNS server of another adapter.' }
                if (Test-DnsServer $oldServer $uplinkAddress) { throw "A program can ask the runner's DNS server past the tunnel." }
                $seen = @(Get-DnsQueries | Select-Object -Skip $before | Where-Object { $_.StartsWith('decoy ') -and $_ -like '*.example *' })
                if ($seen.Count) { throw "Questions left elsewhere: $($seen -join ', ')." }
                if ((Get-PlainPage '[fd77:77::1]:18082') -notin 'curl exit 7', 'curl exit 28') { throw 'IPv6 goes around the tunnel.' }
                Disconnect-Named 'split'
                Assert-Several 'full'
                if ((Get-PlainPage '[fd77:77::1]:18082') -notin 'curl exit 7', 'curl exit 28') { throw 'IPv6 goes around the tunnel after the end of the other one.' }
            }
            Assert-AllUndone
        }
        Step 'all traffic in one, before a split one, and no second one with all traffic' {
            Invoke-WithFullTunnel {
                $null = Connect-Named 'full'
                # `corp.example` is the full one's own too, and it was first.
                $said = Connect-Named 'split' '10.81.0.2/24, *; 1 routes; DNS as before'
                $said
                if ($said -cnotcontains 'left out: DNS for corp.example (another VPN connection has a rule for it)') { throw 'The reply does not say that the name stays with the first.' }
                $assertBoth = {
                    Assert-Sessions 'full', 'split'
                    $null = Assert-Traffic $alice '10.82.0' '198.51.100.7'
                    $null = Assert-Traffic $alice '10.81.0' '10.99.0.1'
                    Assert-Name "$(New-Label).corp.example" '198.51.100.7' 'full'
                }
                & $assertBoth
                "the other one: $(Assert-Reply (Invoke-Client $alice @('connect-as', 'second-full', (Join-Path $profileDir 'second-full.ovpn'))) 'full_tunnel_conflict' 'full')"
                & $assertBoth
                Disconnect-Named 'full'
                Assert-Sessions 'split'
                $null = Assert-Traffic $alice '10.81.0' '10.99.0.1'
                Assert-NoFilter
                if ((Get-PlainPage '[fd77:77::1]:18082') -cne 'plain') { throw 'IPv6 is still blocked.' }
                Assert-Name "$(New-Label).proof.example" '192.0.2.99' 'decoy'
            }
            Assert-AllUndone
        }
        Step 'a server that wants what another connection has, beside one with all traffic' {
            Invoke-WithFullTunnel {
                $null = Connect-Named 'full'
                try { $said = Connect-Named 'greedy' } catch { throw "$($_.Exception.Message) Windows has blocked: $(Get-Blocked)" }
                $said
                foreach ($left in 'route 198.51.100.0/24 (past the tunnel *all traffic)', 'route 10.99.0.0/24 (past the tunnel *all traffic)', 'DNS for corp.example (another VPN connection *', 'DNS for example (more than one *') {
                    if (!@($said | Where-Object { $_ -like "left out: $left" }).Count) { throw "The reply does not say: $left" }
                }
                Assert-Several 'full', 'greedy'
                Assert-Name "$(New-Label).corp.example" '198.51.100.7' 'full'
                # Its server is on port 53 of an address that no tunnel has.
                if (Test-Arrival '10.90.0.1') { throw 'Another program reaches port 53 of the VPN server past the tunnel.' }
                'nobody else reaches its server'
            }
            Assert-AllUndone
        }
        Step 'the same the other way round, and beside a split one' {
            Invoke-WithFullTunnel {
                $null = Connect-Named 'greedy'
                if (!(Test-Arrival '10.90.0.1')) { throw 'Without a full tunnel the question does not arrive either, so the step before shows nothing.' }
                "all traffic after it: $(Assert-Reply (Invoke-Client $alice @('connect-as', 'full', $fullProfile)) 'full_tunnel_conflict' 'greedy')"
                Assert-NoFilter
                $said = Connect-Named 'split'
                $said
                if (!@($said | Where-Object { $_ -like 'left out: route 10.99.0.0/24 (another VPN connection has the route 10.99.0.0/24 past its tunnel)' }).Count) { throw 'The reply does not say that its network goes past the other tunnel.' }
                $null = Disconnect-All
                $null = Connect-Named 'split' $splitDetail
                $said = Connect-Named 'greedy'
                $said
                if (!@($said | Where-Object { $_ -like 'left out: route 10.99.0.0/24 (past the tunnel *10.99.0.0/24)' }).Count) { throw 'The reply does not say that the route past the tunnel was left out.' }
                Assert-Several 'split', 'greedy'
            }
            Assert-AllUndone
        }
        Step 'a VPN whose DNS server is in a network of another one tells that one no names' {
            $null = Connect-Named 'split' $splitDetail
            $said = Connect-Named 'leans' '10.93.0.2/24, *; 0 routes; DNS as before'
            $said
            if ($said -cnotcontains 'left out: DNS server 10.99.0.1 (another VPN connection has a route to it)') { throw 'The reply does not say that its DNS server is not used.' }
            Assert-Several 'split', 'leans'
            Assert-Name "$(New-Label).leans.proof.example" '192.0.2.99' 'decoy'
            $null = Disconnect-All
            # It has one when nobody else has that network.
            Connect-Named 'leans' '10.93.0.2/24, *; 1 routes; DNS 10.99.0.1 for leans.proof.example'
            Disconnect-All
        }
        # The full server again, by its address in the split one's tunnel.
        Step 'a server in the network of another connection has a way of its own there, which goes with that one' {
            Invoke-WithFullTunnel {
                $null = Connect-Named 'split' $splitDetail
                $splitIndex = @(Get-NetRoute -DestinationPrefix '10.99.0.0/24')[0].InterfaceIndex
                Connect-Named 'inside'
                $way = @(Get-NetRoute -DestinationPrefix '10.81.0.1/32')
                if ($way.Count -ne 1 -or $way[0].InterfaceIndex -ne $splitIndex) { throw "The ways to the server: $(($way | ForEach-Object { "$($_.InterfaceIndex) $($_.NextHop)" }) -join ', ')." }
                "the way to it: $($way[0].NextHop) on the adapter of the first"
                Assert-Sessions 'split', 'inside'
                $null = Assert-Traffic $alice '10.81.0' '10.99.0.1'
                $null = Assert-Traffic $alice '10.82.0' '198.51.100.7'
                Disconnect-Named 'split'
                # Nobody is there now, but it must not be asked through its own tunnel.
                $way = @(Get-NetRoute -DestinationPrefix '10.81.0.1/32')
                if ($way.Count -ne 1 -or $way[0].InterfaceIndex -ne $uplink.ifIndex) { throw "The ways to the server after that: $(($way | ForEach-Object { "$($_.InterfaceIndex) $($_.NextHop)" }) -join ', ')." }
                'and then past all tunnels'
            }
            Assert-AllUndone
        }
        Step 'too much of the internet beside one with all traffic, in both orders' {
            Invoke-WithFullTunnel {
                foreach ($pair in @('full', 'much'), @('much', 'full')) {
                    $null = Connect-Named $pair[0]
                    "$($pair[1]) after $($pair[0]): $(Assert-Reply (Invoke-Client $alice @('connect-as', $pair[1], (Join-Path $profileDir "$($pair[1]).ovpn"))) 'full_tunnel_conflict' $pair[0])"
                    Assert-Sessions $pair[0]
                    $null = Disconnect-All
                }
            }
            Assert-AllUndone
        }
        Step 'a profile with a DNS server as its VPN server opens no way to that one' {
            Invoke-WithFullTunnel {
                $null = Connect-Named 'full'
                $count = { [int](Invoke-Linux /bin/bash -c "grep -c '> $serverAddress\.53: ' $linuxRoot/packets.log || true") }
                $before = & $count
                $name = [Guid]::NewGuid().ToString('N')
                if (Test-DnsServer $serverAddress) { throw 'It is reached before the other one begins.' }
                if ((& $count) -ne $before) { throw 'A question to it has left.' }
                $client = Start-As $alice $exe @('connect-as', 'trap', (Join-Path $profileDir 'trap.ovpn'), $name)
                for ($i = 0; $i -lt 40 -and (& $count) -eq $before; $i++) { Start-Sleep -Milliseconds 250 }
                if ((& $count) -eq $before) { throw "openvpn.exe does not reach it either, so this shows nothing. Windows has blocked: $(Get-Blocked)" }
                foreach ($i in 1..3) { if (Test-DnsServer $serverAddress) { throw 'A program can ask the DNS server past the tunnel while the other one tries to connect.' } }
                if (Test-DnsServerByTcp $serverAddress $uplinkAddress) { throw 'By TCP it can.' }
                $trap = Get-Sessions | Where-Object profileId -ceq 'trap'
                if ($trap.code -cne 'connecting') { throw "The other one is '$($trap.code)', not connecting." }
                if ($trap.sessionId -cne $name) { throw "Its name is '$($trap.sessionId)', not the one it was given." }
                $null = Assert-Reply (Invoke-Client $alice @('end', $name)) 'disconnected' 'requested'
                $reply = ConvertFrom-Json (Wait-Output $client)
                if ($reply.sessionId -cne $name) { throw 'The reply to the connect does not have that name.' }
                "openvpn.exe alone sent $((& $count) - $before) packets there"
                Assert-Several 'full'
            }
            Assert-AllUndone
        }
        Step 'the server of one is reached through the tunnel of another, which then ends' {
            Invoke-WithFullTunnel {
                $null = Connect-Named 'full'
                Remove-NetRoute -DestinationPrefix $testRoute -InterfaceIndex $wslIndex -PolicyStore ActiveStore -Confirm:$false
                try {
                    $null = Connect-Named 'narrow'
                    $way = @(Get-NetRoute -DestinationPrefix '10.90.0.1/32')
                    if ($way.Count -ne 1 -or $way[0].InterfaceIndex -eq $wslIndex) { throw 'The way to the server does not lead through the other tunnel.' }
                    Assert-Several 'full', 'narrow'
                } finally { $null = New-NetRoute -DestinationPrefix $testRoute -InterfaceIndex $wslIndex -NextHop $serverAddress -PolicyStore ActiveStore }
                Disconnect-Named 'full'
                $way = @(Get-NetRoute -DestinationPrefix '10.90.0.1/32')
                if ($way.Count -ne 1 -or $way[0].InterfaceIndex -ne $wslIndex) { throw 'The way to the server is not the one without the tunnel.' }
                $clock = [Diagnostics.Stopwatch]::StartNew()
                do { try { $said = Assert-Several 'narrow' } catch { $said = $null; $why = $_.Exception.Message } } while (!$said -and $clock.Elapsed.TotalSeconds -lt 25)
                if (!$said) { throw "It does not go on: $why" }
                "goes on after $($clock.Elapsed.TotalSeconds.ToString('0.0')) s"
            }
            Assert-AllUndone
        }
        # The app and the service as one again (WholeWay.cs), with what the steps with one connection have left.
        Step 'the app with two connections: one ends, or is lost and comes back, and the other goes on' {
            $null = Invoke-Client $alice @('disconnect')
            $null = Wait-Clean
            $before = @(Get-SignIns)
            Invoke-AppReconnect $alice 'several' $profileDir
            # The first, and the one after the silent server. The tries that nobody answered sent nothing.
            Assert-SignIns $before @('alice appended accepted', 'alice appended accepted')
            Assert-AllUndone
            Assert-NoTrace @($password)
        }
        Step 'the app and two in one network: the service refuses, and the next time the app knows' {
            Invoke-App $alice 'conflicts' $profileDir
            Assert-AllUndone
        }
        Step 'the app and two with all traffic: the service refuses, and the next time the app knows' {
            Invoke-WithFullTunnel { Invoke-App $alice 'full' $profileDir }
            Assert-AllUndone
        }
    } finally {
        $null = Invoke-Client $alice @('disconnect')
        foreach ($name in @($moreCreated)) {
            Invoke-Tool "$openvpnBin\tapctl.exe" delete $name
            $null = $moreCreated.Remove($name)
        }
        # Windows takes a moment to delete them, and then cannot list the adapters: "a registry key that has been marked for deletion" (run 51675064820).
        for ($i = 0; $i -lt 30; $i++) {
            try { if (!@(Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object Name -in $moreAdapters).Count) { break } } catch { Write-Evidence "service: the adapters are not deleted yet: $($_.Exception.Message)" }
            Start-Sleep 1
        }
        Set-AdapterRecord
        if ($oldBaseline) { $baseline = Get-SettledState }
    }
    Step 'a name another program has a rule for stays there' {
        $script:ruleCreated = Add-NameRule $nameRules '.corp.example'
        $clean = $baseline
        $baseline = Get-ComparableState
        try {
            $said = Connect-Alice $splitProfile '10.81.0.2/24, *; 1 routes; DNS as before'
            $said
            if ($said -cnotcontains 'left out: DNS for corp.example (another program has a rule for it)') { throw 'The reply does not say so.' }
            Assert-Name "$(New-Label).corp.example" '192.0.2.99' 'decoy'
            $null = Invoke-Client $alice @('disconnect')
            Assert-AllUndone
        } finally {
            $baseline = $clean
            Remove-Item -LiteralPath $ruleCreated -Recurse
            $script:ruleCreated = $null
        }
        Wait-Clean
    }
    # After the steps with names, because Windows then reads its rules for names from another place.
    Step 'next to rules for names from group policy' {
        if (Test-Path -LiteralPath $policyRules) { throw 'The runner has such rules already.' }
        $script:policyCreated = $policyRules
        $null = Add-NameRule $policyRules '.other.example'
        $clean = $baseline
        $baseline = Get-ComparableState
        try {
            # Windows would not use a rule of the service now, so names stay as they were, and the reply says so.
            $said = Connect-Alice $splitProfile '10.81.0.2/24, *; 1 routes; DNS as before'
            $said
            if ($said -cnotcontains 'left out: DNS for corp.example (group policy has rules for names)') { throw 'The reply does not say so.' }
            Assert-Traffic $alice '10.81.0' '10.99.0.1'
            Assert-Name "$(New-Label).corp.example" '192.0.2.99' 'decoy'
            if (@(Get-ChildItem -LiteralPath $policyRules).Count -ne 1) { throw 'The service has changed the rules of group policy.' }
            $null = Invoke-Client $alice @('disconnect')
            Assert-AllUndone
            # All traffic without the names would be half a tunnel.
            Invoke-WithFullTunnel { Assert-Reply (Invoke-Client $alice @('connect', $fullProfile)) 'dns_conflict' 'group policy has rules for names' }
            Assert-AllUndone
        } finally { $baseline = $clean }
    }
    Step 'the other OpenVPN still runs' {
        if ($unrelated.HasExited) { throw "It ended with $($unrelated.ExitCode)." }
        "process $($unrelated.Id) was not touched"
    }
    # Last, so that it costs no other step anything. A sign-out needs a sign-in, and the runner has no second screen, so the user comes from
    # Linux by Remote Desktop. Two minutes for all of it. If nobody gets that far, nothing is wrong with the service, and nothing is shown.
    Step 'a connection outlasts a screen that is left, and ends when its user signs out' {
        $stepEnds = [DateTime]::UtcNow.AddMinutes(2)
        $place = $null
        $stage = 'the start'
        $secret = $null
        $viewerLog = "$linuxRoot/remote-desktop.log"
        try {
            $left = (Invoke-Client $alice @('status')).code
            if ($left -cin 'connected', 'connecting') { throw "A session is already there: $left." }
            # The rules of group policy are still there, and belong to what has to be the same afterwards.
            $baseline = Get-ComparableState
            try {
                $stage = 'Remote Desktop on the runner'
                $terminalServer = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
                $script:remoteDesktop = @{ Denied = (Get-ItemProperty $terminalServer).fDenyTSConnections; Task = 'PassTunnelProofConnect'; Rule = 'PassTunnelProofRemoteDesktop' }
                Set-ItemProperty $terminalServer fDenyTSConnections 0
                $null = New-NetFirewallRule -Name $remoteDesktop.Rule -DisplayName $remoteDesktop.Rule -Direction Inbound -Protocol TCP -LocalPort 3389 -RemoteAddress $serverAddress -Action Allow
                $members = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-555').Translate([Security.Principal.NTAccount]).Value.Split('\')[-1]
                ([ADSI]"WinNT://$env:COMPUTERNAME/$members,group").Add("WinNT://$env:COMPUTERNAME/$($alice.Name),user")
                $here = @(Get-NetIPAddress -InterfaceIndex $wslIndex -AddressFamily IPv4)[0].IPAddress

                $stage = 'the sign-in from Linux'
                # The password goes in by standard input, not on a command line or into a file.
                $secret = [Net.NetworkCredential]::new('', $alice.Password).Password
                # Without Kerberos, and u2u is a part of it: there is no server for it, and to look for one takes the client half a minute.
                $lines = "/v:$here", "/u:$($alice.Name)", "/d:$env:COMPUTERNAME", "/p:$secret", '/cert:ignore', '/size:1024x768', '/auth-pkg-list:!kerberos,!u2u'
                $view = "tr -d '\r' | timeout -k 5 110 xvfb-run -a xfreerdp3 /args-from:stdin > $viewerLog 2>&1"
                $viewer = Start-As $null "$system32\wsl.exe" @('-d', $distro, '-u', 'root', '--exec', '/bin/bash', '-c', $view) ($lines -join "`n")
                $remoteDesktop.Viewer = $viewer
                for ($i = 0; $i -lt 40 -and $null -eq $place -and !$viewer.HasExited; $i++) {
                    Start-Sleep 1
                    $place = Get-WindowsSession $alice | Select-Object -First 1
                }
                if ($null -eq $place) { throw 'nobody was signed in' }

                $stage = 'a connect in that session'
                $action = New-ScheduledTaskAction -Execute $exe -Argument "connect `"$validProfile`""
                $null = Register-ScheduledTask -TaskName $remoteDesktop.Task -Action $action -Principal (New-ScheduledTaskPrincipal -UserId "$env:COMPUTERNAME\$($alice.Name)" -LogonType Interactive)
                Start-ScheduledTask -TaskName $remoteDesktop.Task
                for ($i = 0; $i -lt 20 -and (Invoke-Client $alice @('status')).code -cne 'connected'; $i++) { Start-Sleep 1 }
                $null = Assert-Reply (Invoke-Client $alice @('status')) 'connected'
            } catch {
                $said = try { (Invoke-Limited "$system32\wsl.exe" @('-d', $distro, '-u', 'root', '--exec', 'tail', '-n', '5', $viewerLog)) -replace '\s+', ' ' } catch { 'nothing' }
                if ($secret) { $said = $said.Replace($secret, '***') }
                $notShown.Add('the end of a connection at a sign-out')
                return "NOT SHOWN: $stage did not work: $($_.Exception.Message); the client in Linux said: $said"
            }
            Invoke-Limited "$system32\tsdiscon.exe" $place
            # Longer than the service takes to look for a sign-out it was not told of.
            Start-Sleep 12
            if (@(Get-WindowsSession $alice) -notcontains $place) { throw 'The session is gone, so this shows nothing.' }
            $null = Assert-Reply (Invoke-Client $alice @('status')) 'connected'
            $clock = [Diagnostics.Stopwatch]::StartNew()
            Invoke-Limited "$system32\logoff.exe" $place
            Wait-Clean
            Assert-Reply (Invoke-Client $alice @('status')) 'disconnected' 'signed_out'
            "$($clock.Elapsed.TotalSeconds.ToString('0.0')) s after the sign-out began"
        } finally { Undo-RemoteDesktop }
    }
    # The last one, because Windows is not as before afterwards.
    Step 'the app connects again at once when the network is another one' {
        # With the rule for names from group policy, which stays until the end.
        $baseline = Get-ComparableState
        $before = @(Get-SignIns)
        Invoke-AppReconnect $alice 'moved'
        Assert-SignIns $before @(@('alice appended accepted') * 2)
        Wait-Clean
        Assert-NoFilter
    }
} catch {
    $problems.Add("setup: $($_.Exception.Message)")
    Write-Evidence "service FAIL setup: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
    Write-LogTail
} finally {
    # Each on its own, so that one failure does not keep the rest, above all the users, from being removed.
    $cleanup = @(
        { if (Get-ServiceEntry) { Stop-Service $serviceName -Force; Save-ServiceLogs; Invoke-Tool "$system32\sc.exe" delete $serviceName } }
        {
            foreach ($index in $oldDnsServers.Keys) {
                $old = @($oldDnsServers[$index] -split '[ ,]' | Where-Object { $_ })
                if ($old.Count) { Set-DnsClientServerAddress -InterfaceIndex $index -ServerAddresses $old }
                else { Set-DnsClientServerAddress -InterfaceIndex $index -ResetServerAddresses }
            }
        }
        { if ($ruleCreated) { Remove-Item -LiteralPath $ruleCreated -Recurse } }
        { & ([scriptblock]::Create($removeNameRules)) }
        { if ($policyCreated -and (Test-Path -LiteralPath $policyCreated)) { Remove-Item -LiteralPath $policyCreated -Recurse } }
        { if ($testRoute) { Remove-NetRoute -DestinationPrefix $testRoute -InterfaceIndex $wslIndex -PolicyStore ActiveStore -Confirm:$false } }
        { if ($testAddress) { Remove-NetIPAddress -IPAddress $testAddress -InterfaceIndex $wslIndex -PolicyStore ActiveStore -Confirm:$false } }
        { foreach ($process in $followers) { if (!$process.HasExited) { $process.Kill(); $null = $process.WaitForExit(10000) } } }
        { if ($unrelated -and !$unrelated.HasExited) { $unrelated.Kill(); $null = $unrelated.WaitForExit(10000) } }
        { Undo-RemoteDesktop }
        {
            # The folders of the test users. Windows needs a moment until it has let go of them.
            foreach ($user in $users) {
                $sid = [Security.Principal.NTAccount]::new($env:COMPUTERNAME, $user.Name).Translate([Security.Principal.SecurityIdentifier]).Value
                for ($i = 0; $i -lt 30 -and (Get-CimInstance Win32_UserProfile -Filter "SID='$sid' AND Loaded=TRUE"); $i++) { Start-Sleep 1 }
                Get-CimInstance Win32_UserProfile -Filter "SID='$sid'" | Remove-CimInstance
            }
        }
        { foreach ($user in $users) { $computer.Delete('User', $user.Name) } }
        { if (Get-CimInstance Win32_Group -Filter "LocalAccount=TRUE AND Name='$groupName'") { $computer.Delete('Group', $groupName) } }
        { foreach ($name in @($moreCreated)) { Invoke-Tool "$openvpnBin\tapctl.exe" delete $name } }
        { if ($adapterCreated) { Invoke-Tool "$openvpnBin\tapctl.exe" delete $adapterName } }
        { if ($recordMade) { Remove-Item -LiteralPath $recordKey -Recurse } }
        {
            foreach ($path in $profileDir, $unrelatedProfile, $otherProfile, $plantedElsewhere, $junctionTarget, $installDir, $toolDir) {
                # The programs of the proof work in one of them, and Windows can keep it a moment longer than the last of them runs (run 51700948838).
                for ($i = 0; $path -and (Test-Path -LiteralPath $path); $i++) {
                    try { Remove-Item -LiteralPath $path -Recurse -Force } catch {
                        $running = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$PID" | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', '
                        if ($i -ge 15) { throw "$($_.Exception.Message) Still running: $running" }
                        if ($i -eq 0) { Write-Evidence "service: $path cannot be deleted yet; still running: $running" }
                        Start-Sleep 1
                    }
                }
            }
        }
    )
    foreach ($action in $cleanup) {
        try { & $action } catch {
            $problems.Add("cleanup: $($_.Exception.Message)")
            Write-Evidence "service FAIL cleanup: $($_.Exception.Message)"
        }
    }
    $left = @(Get-CimInstance Win32_UserAccount -Filter 'LocalAccount=TRUE' | Where-Object Name -in $users.Name)
    if ($left.Count) { $problems.Add("$($left.Count) test users remain") }
    # In here, because one of the parts returns early.
    if ($problems.Count) { throw ("$($problems.Count) problems:`n" + ($problems -join "`n")) }
    Write-Evidence "service: every step passed$(if ($notShown.Count) { ", but this was not shown: $($notShown -join ', ')" })"
}
