# The part of run-installer-proof.ps1 for a computer where another program has brought an older ovpn-dco (issue #402) or tap-windows6 (issue #458). It runs inside that script and uses
# its functions. What only a real computer can tell goes to the evidence, whether or not a step fails.

$classes = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}'
$serviceLog = Join-Path $installDir 'state\service.log'
$shipped = '2.8.15*'

function Say([string]$Text) { Write-Evidence "  $Text" }

# The packages for ovpn-dco that Windows keeps, with the name, the date and the version of each.
function Get-Packages {
    Get-ChildItem "$env:SystemRoot\INF" -Filter 'oem*.inf' | ForEach-Object {
        $text = Get-Content -LiteralPath $_.FullName -Raw
        if ($text -match '(?im)^[^;=\r\n]+=[^,;\r\n]+,\s*ovpn-dco\s*$' -and $text -match '(?im)^\s*DriverVer\s*=\s*([^,\s]+)\s*,\s*([0-9.]+)') {
            [pscustomobject]@{ Name = $_.Name.ToLowerInvariant(); Date = $Matches[1]; Version = $Matches[2] }
        }
    }
}

# The same for tap-windows6, and its adapters. AllowNonAdmin decides who may open one.
function Get-TapPackages {
    Get-ChildItem "$env:SystemRoot\INF" -Filter 'oem*.inf' | ForEach-Object {
        $text = Get-Content -LiteralPath $_.FullName -Raw
        if ($text -match '\btap0901\b' -and $text -match '(?im)^\s*DriverVer\s*=\s*([^,\s]+)\s*,\s*([0-9.]+)') { [pscustomobject]@{ Name = $_.Name.ToLowerInvariant(); Version = $Matches[2] } }
    }
}
function Get-Taps {
    foreach ($entry in Get-ChildItem -LiteralPath $classes -ErrorAction SilentlyContinue) {
        if ($entry.PSChildName -notmatch '^\d{4}$' -or $entry.GetValue('ComponentId') -notin 'root\tap0901', 'tap0901') { continue }
        $id = $entry.GetValue('NetCfgInstanceId')
        $connection = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}\$id\Connection" -ErrorAction SilentlyContinue
        [pscustomobject]@{ Name = $connection.Name; Id = $id; Instance = $connection.PnPInstanceId; Inf = "$($entry.GetValue('InfPath'))".ToLowerInvariant(); Version = $entry.GetValue('DriverVersion'); Allows = $entry.GetValue('AllowNonAdmin') -join ' ' }
    }
}
function Get-OurTap { Get-Taps | Where-Object Name -eq 'PassTunnel TAP' }
function Get-TheirTaps { Get-Taps | Where-Object Name -ne 'PassTunnel TAP' | ForEach-Object { "$_ $(Get-TapOpen $_.Name $alice)" } }
function Show-Taps([string]$When) {
    Say "${When}: packages of tap-windows6 $((Get-TapPackages | ForEach-Object { "$($_.Name) $($_.Version)" }) -join ', ')"
    foreach ($tap in Get-Taps) { Say "${When}: $tap" }
}

# What Windows has written down for each adapter with ovpn-dco.
function Get-DcoAdapters {
    foreach ($entry in Get-ChildItem -LiteralPath $classes -ErrorAction SilentlyContinue) {
        if ($entry.PSChildName -notmatch '^\d{4}$' -or $entry.GetValue('ComponentId') -ne 'ovpn-dco') { continue }
        $id = $entry.GetValue('NetCfgInstanceId')
        $connection = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}\$id\Connection" -ErrorAction SilentlyContinue
        $list = if ($connection.PnPInstanceId) { (Get-PnpDeviceProperty -InstanceId $connection.PnPInstanceId -KeyName 'DEVPKEY_Device_SecuritySDS' -ErrorAction SilentlyContinue).Data }
        [pscustomobject]@{ Name = $connection.Name; Id = $id; Instance = $connection.PnPInstanceId; Inf = "$($entry.GetValue('InfPath'))".ToLowerInvariant(); Version = $entry.GetValue('DriverVersion'); List = $list }
    }
}
function Get-Ours { Get-DcoAdapters | Where-Object Name -eq 'PassTunnel' }
function Get-Theirs { Get-DcoAdapters | Where-Object Name -notlike 'PassTunnel*' | ForEach-Object { "$($_.Name) $($_.Id) $($_.Instance) $($_.Inf) $($_.Version) list=$($_.List)" } }

# The devices made for ovpn-dco that have no driver, which are in no other list.
function Get-BareDevices {
    Get-ChildItem -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Enum\ROOT\NET' -ErrorAction SilentlyContinue |
        Where-Object { $_.GetValue('HardwareID') -contains 'ovpn-dco' -and !$_.GetValue('Driver') } | ForEach-Object { "ROOT\NET\$($_.PSChildName)" }
}

function Show-Driver([string]$When) {
    Say "${When}: packages $((Get-Packages | ForEach-Object { "$($_.Name) $($_.Date) $($_.Version)" }) -join ', ')"
    foreach ($adapter in Get-DcoAdapters) { Say "${When}: $adapter" }
    $kernel = Get-CimInstance Win32_SystemDriver -Filter "Name='ovpn-dco'"
    Say "${When}: kernel driver $($kernel.State) $($kernel.PathName) $((Get-FileHash -LiteralPath "$system32\drivers\ovpn-dco.sys" -ErrorAction SilentlyContinue).Hash)"
}

# Whether the adapter can be opened, its access list and the version that is loaded: as the administrator, and as alice, who stands for everybody.
function Get-Probe([string]$Adapter, $User) {
    $lines = if ($User) { (Wait-Output (Start-As $User $client @('adapter', $Adapter))) -split '\r?\n' } else { & $client adapter $Adapter }
    $probe = @{}
    foreach ($line in $lines) { if ($line -match '^(\w+)=(.*)$') { $probe[$Matches[1]] = $Matches[2] } }
    Say "'$Adapter' as $(if ($User) { 'a standard user' } else { 'administrator' }): $($lines -join '; ')"
    $probe
}

function Connect-Once {
    $before = if (Test-Path -LiteralPath $serviceLog) { @(Get-Content -LiteralPath $serviceLog).Count } else { 0 }
    try { Connect-User $alice }
    catch {
        # Whether OpenVPN has found the driver, which it says at the start.
        Get-Content -LiteralPath (Join-Path $installDir 'state\openvpn.log') -ErrorAction SilentlyContinue | Where-Object { $_ -match 'dco|offload|tap-windows' } | ForEach-Object { Say "openvpn.log: $_" }
        $null = Get-Probe 'PassTunnel'
        throw
    }
    finally { if (Test-Path -LiteralPath $serviceLog) { Get-Content -LiteralPath $serviceLog | Select-Object -Skip $before | Where-Object { $_ -match 'adapter|access list|driver|Win32Exception' } | ForEach-Object { Say "service.log: $_" } } }
    $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    Start-Sleep 2
}

function Remove-OpenVpn([string]$Release) {
    $msi = Join-Path $env:RUNNER_TEMP "passtunnel-openvpn-proof\OpenVPN-$Release-I001-amd64.msi"
    $code = Invoke-Program "$system32\msiexec.exe" @('/x', "`"$msi`"", '/qn', '/norestart')
    Say "the uninstaller of OpenVPN $Release ended with $code"
    if ($code -notin 0, 3010) { throw "OpenVPN $Release cannot be uninstalled ($code)." }
}

# Takes every package of ovpn-dco away, also from adapters that use it, as an uninstaller that forces Windows to would.
function Remove-Packages {
    foreach ($package in Get-Packages) { Say "pnputil on $($package.Name): $((& "$system32\pnputil.exe" /delete-driver $package.Name /uninstall /force) -join ' ')" }
}

# ---------------------------------------------------------------- 1. OpenVPN 2.6 with ovpn-dco 1.3.3 is there first

& "$PSScriptRoot/install-openvpn.ps1" -Release 2.6.19 | Out-Host
Start-Sleep 10
Show-Driver 'OpenVPN 2.6.19 alone'
$package = @(Get-Packages)
if ($package.Count -ne 1 -or $package[0].Version -notlike '1.3.3*') { throw "This is not the driver to try: $package" }
$theirAdapter = @(Get-DcoAdapters)[0].Name
$with = @(Get-MachineState)
$pathWith = Get-RawPath
$with | Set-Content -LiteralPath (Join-Path $results 'before-older-driver.txt')
$others = @(Get-Theirs)

Step 'who may open an adapter of 1.3.3 as Windows makes it' {
    if (!$theirAdapter) { throw 'OpenVPN has made no adapter.' }
    $administrator = Get-Probe $theirAdapter
    if ($administrator.open -ne '0' -or $administrator.loaded -ne '1.3.3') { throw 'It cannot be opened, or another driver is loaded.' }
    "a standard user: $((Get-Probe $theirAdapter $alice).open) (0: may, 5: may not)"
}
Step 'installed beside OpenVPN 2.6, and connected for a standard user' {
    Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
    Assert-Installed $OldVersion
    Register-Adapter
    Show-Driver 'installed'
    Connect-Once
    $ours = Get-Ours
    if ($ours.Inf -ne $package[0].Name) { throw "Our adapter has $($ours.Inf)." }
    if (@(Get-DcoAdapters | Where-Object { $_.Name -like 'PassTunnel*' -and $_.Inf -eq $package[0].Name }).Count -ne 4) { throw 'Not all of ours have the driver that was there.' }
    Connect-User $alice
    Connect-Second $alice
    $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    Start-Sleep 2
    if (@(Get-Packages).Count -ne 1) { throw 'A driver package was added.' }
    $probe = Get-Probe 'PassTunnel'
    if ($probe.loaded -ne '1.3.3') { throw "The driver $($probe.loaded) is loaded." }
    $null = Get-Probe 'PassTunnel' $alice
    Assert-NothingGone $with $pathWith
    "adapter on $($ours.Inf) $($ours.Version); theirs: $(Assert-Same $others { Get-Theirs } 0)"
}
# The filter lets openvpn.exe alone reach a VPN server on the port of DNS, but the packets are the driver's.
Step 'a VPN server on port 53 beside one with all traffic, with their driver' {
    $text = [IO.File]::ReadAllText($profilePath)
    $fullProfile, $greedyProfile = foreach ($name in 'full', 'greedy') { Join-Path $shareDir "$name.ovpn" }
    [IO.File]::WriteAllText($fullProfile, $text.Replace(' 11940', ' 11944'))
    [IO.File]::WriteAllText($greedyProfile, $text.Replace("$serverAddress 11940", '10.90.0.1 53'))
    $index = @(Find-NetRoute -RemoteIPAddress $serverAddress)[0].InterfaceIndex
    $null = New-NetRoute -DestinationPrefix '10.90.0.0/25' -InterfaceIndex $index -NextHop $serverAddress -PolicyStore ActiveStore
    # The runner may not be cut off for long, whatever happens here.
    $watchdog = Start-Process (Get-Process -Id $PID).Path -ArgumentList '-NoProfile', '-NonInteractive', '-Command', '"Start-Sleep 60; Stop-Process -Name PassTunnel.Service -Force"' -PassThru -WindowStyle Hidden
    try {
        Assert-Reply (Invoke-Client $alice @('connect-as', 'full', $fullProfile)) 'connected' '10.82.0.2/24, *all IPv4 traffic*'
        Assert-Reply (Invoke-Client $alice @('connect-as', 'greedy', $greedyProfile)) 'connected' '10.91.0.2/24, *'
        $name = "n$([Random]::Shared.Next(1000000, 10000000)).greedy.proof.example"
        $answer = @(Resolve-DnsName -Name $name -Type A -DnsOnly | Where-Object Type -eq 'A').IPAddress -join ','
        if ($answer -ne '192.0.2.98') { throw "$name is '$answer'." }
        "$name was answered through the tunnel"
    } finally {
        $null = Invoke-Client $alice @('disconnect')
        if (!$watchdog.HasExited) { $watchdog.Kill() }
        Remove-NetRoute -DestinationPrefix '10.90.0.0/25' -InterfaceIndex $index -PolicyStore ActiveStore -Confirm:$false
        Remove-Item -LiteralPath $fullProfile, $greedyProfile
    }
    Start-Sleep 2
    $probe = Get-Probe 'PassTunnel'
    if ($probe.loaded -ne '1.3.3') { throw "The driver $($probe.loaded) is loaded." }
}
Step 'an adapter that only administrators may open gets an access list, and nobody else may open it' {
    # As the runner may not do it by itself, it is made so.
    Say "denied: $((& $client adapter PassTunnel deny) -join '; ')"
    if ((Get-Probe 'PassTunnel' $alice).open -ne '5') { throw 'A standard user may still open it, so this shows nothing.' }
    Connect-Once
    if (!(Select-String -LiteralPath $serviceLog -SimpleMatch 'gets an access list' -Quiet)) { throw 'The service did not give it one.' }
    $probe = Get-Probe 'PassTunnel'
    if ($probe.list -notlike '*;;;LS)*' -or $probe.list -match ';;;(WD|BU|AU|IU)\)') { throw "The list is $($probe.list)." }
    if ((Get-Probe 'PassTunnel' $alice).open -ne '5') { throw 'A standard user may open it.' }
    Connect-Once
    "theirs: $(Assert-Same $others { Get-Theirs } 0)"
}
Step 'an adapter that another program holds is in use, and nothing about it is changed' {
    $before = (Get-Ours).List
    $said = Join-Path $proofRoot 'hold.txt'
    $holder = Start-Process -FilePath $client -ArgumentList 'adapter', 'PassTunnel', 'hold' -PassThru -RedirectStandardOutput $said
    try {
        for ($i = 0; $i -lt 50 -and !(Get-Content -LiteralPath $said -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 200 }
        if ((Get-Content -LiteralPath $said) -ne 'held') { throw "The adapter is not held: $(Get-Content -LiteralPath $said)" }
        $lines = @(Get-Content -LiteralPath $serviceLog).Count
        Assert-Reply (Invoke-Client $alice @('connect', $profilePath)) 'adapter_in_use'
        if (Get-Content -LiteralPath $serviceLog | Select-Object -Skip $lines | Where-Object { $_ -like '*gets an access list*' }) { throw 'The service changed the access list.' }
        if ($holder.HasExited) { throw 'It was not held to the end.' }
    } finally { if (!$holder.HasExited) { $holder.Kill($true); $holder.WaitForExit() } }
    if ((Get-Ours).List -ne $before) { throw 'It has another list.' }
    Connect-Once
}
Step 'connected after the driver was unloaded and loaded again' {
    $devices = @((Get-DcoAdapters).Instance)
    try {
        foreach ($device in $devices) { Disable-PnpDevice -InstanceId $device -Confirm:$false }
        for ($i = 0; $i -lt 20 -and ($state = (Get-CimInstance Win32_SystemDriver -Filter "Name='ovpn-dco'").State) -ne 'Stopped'; $i++) { Start-Sleep 1 }
        Say "with every adapter off, the driver is $state"
        if ($state -ne 'Stopped') { $notShown.Add('the driver unloaded while its adapters are off') }
    } finally { foreach ($device in $devices) { Enable-PnpDevice -InstanceId $device -Confirm:$false } }
    Start-Sleep 5
    $probe = Get-Probe 'PassTunnel'
    if ($probe.loaded -ne '1.3.3') { throw "The driver $($probe.loaded) is loaded." }
    if ($probe.list -notlike '*;;;LS)*') { $notShown.Add('the access list of the adapter after that') }
    Connect-Once
    "it was $state"
}
Step 'updated and repaired beside OpenVPN 2.6' {
    foreach ($round in 'update', 'repair') {
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        if ((Get-Ours).Id -ne $ourAdapters[0]) { throw 'It is another adapter.' }
        if (@(Get-Packages).Count -ne 1) { throw 'A driver package was added.' }
        Connect-Once
    }
    "theirs: $(Assert-Same $others { Get-Theirs } 0)"
}
# For a later step, before the folder goes.
$driverCopy = Join-Path $proofRoot 'driver'
if (Test-Path -LiteralPath "$installDir\driver\win11") { Copy-Item -LiteralPath "$installDir\driver\win11" -Destination $driverCopy -Recurse }
if (Test-Path -LiteralPath "$installDir\driver\tap") { Copy-Item -LiteralPath "$installDir\driver\tap" -Destination (Join-Path $proofRoot 'tap') -Recurse }
Step 'uninstalled, and OpenVPN 2.6 is as it was' {
    Invoke-UninstallerCopy 0
    Assert-NoTraceOfUs
    Get-MachineState | Set-Content -LiteralPath (Join-Path $results 'after-older-driver.txt')
    Assert-Same $with { Get-MachineState }
    "theirs: $(Assert-Same $others { Get-Theirs } 0)"
    Assert-TheirDriver
}
Remove-Rest

# ---------------------------------------------------------------- 2. a newer package that nobody uses

Step 'an adapter that would change their driver is not made' {
    $added = $null
    try {
        & "$system32\pnputil.exe" /add-driver "$driverCopy\ovpn-dco.inf" | Out-Host
        $added = Get-Packages | Where-Object Version -like $shipped
        if (!$added) { throw 'Windows did not take the package.' }
        Show-Driver 'with a newer package'
        $now = @(Get-MachineState)
        Invoke-Installer $NewVersion 21
        Get-SetupLogEnd
        Assert-Same $now { Get-MachineState }
    } finally { if ($added) { & "$system32\pnputil.exe" /delete-driver $added.Name | Out-Host } }
    "theirs: $(Assert-Same $others { Get-Theirs } 0)"
}

Step 'an adapter that got the device number of ours is not taken for ours' {
    Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
    Register-Adapter
    $ours = Get-Ours
    $entry = "HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}\$($ours.Id)\Connection"
    & "$theirs\tapctl.exe" delete $ours.Id | Out-Host
    try {
        & "$theirs\tapctl.exe" create --name ProofOfTheirs --hwid ovpn-dco | Out-Host
        $other = Get-DcoAdapters | Where-Object Name -eq 'ProofOfTheirs'
        if (!$other) { throw 'OpenVPN made no adapter.' }
        Say "ours was $($ours.Instance), theirs is $($other.Instance); our entry is left by Windows: $(Test-Path -LiteralPath $entry)"
        # As Windows can leave it.
        $null = New-Item -Path $entry -Force
        $null = New-ItemProperty -LiteralPath $entry -Name Name -Value PassTunnel -Force
        $null = New-ItemProperty -LiteralPath $entry -Name PnPInstanceId -Value $other.Instance -Force
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        Register-Adapter
        if ((Get-Ours).Id -eq $ours.Id) { throw 'There is no new adapter.' }
        if ((Get-DcoAdapters | Where-Object Name -eq 'ProofOfTheirs').Id -ne $other.Id) { throw 'Their adapter is gone.' }
        Connect-Once
        Invoke-UninstallerCopy 0
        if ((Get-DcoAdapters | Where-Object Name -eq 'ProofOfTheirs').Id -ne $other.Id) { throw 'Their adapter is gone.' }
    } finally { & "$theirs\tapctl.exe" delete ProofOfTheirs | Out-Host }
    Assert-Same $with { Get-MachineState }
}
Remove-Rest

# ---------------------------------------------------------------- 3. the other program goes while PassTunnel is there

Step 'OpenVPN 2.6 is uninstalled, and PassTunnel still connects' {
    Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
    Register-Adapter
    Connect-Once
    Remove-OpenVpn 2.6.19
    Start-Sleep 5
    Show-Driver 'OpenVPN uninstalled'
    # If its uninstaller did take the driver away, the next step is about that.
    if (Get-Ours) {
        # The name went with their adapter if theirs was the first, and then the service has to get it back.
        $before = (Get-Probe 'PassTunnel').name
        Connect-Once
        $after = (Get-Probe 'PassTunnel').name
        if ($before -notin '0', '5') {
            if (!(Select-String -LiteralPath $serviceLog -SimpleMatch "the driver's name went away" -Quiet)) { throw 'The service did not restart the adapter, so something else has brought the name back.' }
        } else { $notShown.Add('the name of the driver gone with the adapter of the other OpenVPN') }
        if ($after -ne '0') { throw "The name cannot be opened: $after" }
        $restarts = @(Select-String -LiteralPath $serviceLog -SimpleMatch 'is restarted to get it').Count
        Connect-Once
        if (@(Select-String -LiteralPath $serviceLog -SimpleMatch 'is restarted to get it').Count -ne $restarts) { throw 'The adapter was restarted again.' }
        "the name before: $before, after: $after"
    } else { $notShown.Add('a connection after OpenVPN 2.6 was uninstalled'); 'NOT SHOWN: our adapter has no driver now' }
}
Step 'the driver is taken away, the user is told, and the installer repairs it' {
    $id = (Get-Ours).Id
    Remove-Packages
    Start-Sleep 3
    Show-Driver 'driver taken away'
    Say "driver taken away: without a driver $(Get-BareDevices); Windows' entry for our adapter is there: $(Test-Path -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}\$id\Connection")"
    $said = Assert-Reply (Invoke-Client $alice @('connect', $profilePath)) 'adapter_missing'
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    Register-Adapter
    Show-Driver 'repaired'
    Connect-Once
    if ((Get-Probe 'PassTunnel').loaded -ne '2.8.15') { throw 'Our driver is not loaded.' }
    Invoke-UninstallerCopy 0
    Assert-NoTraceOfUs
    if (@(Get-Packages).Count -or @(Get-DcoAdapters).Count -or @(Get-TapPackages).Count -or @(Get-Taps).Count) { throw 'A driver or an adapter is left.' }
    # Told, not judged: once Windows has deleted the entry for our adapter, nothing says whose device it is.
    "devices left without a driver: $(Get-BareDevices)"
    $said
}
Remove-Rest

# ---------------------------------------------------------------- 4. OpenVPN 2.6 comes after PassTunnel, and moves its adapter to the older driver

Step 'OpenVPN 2.6 comes after PassTunnel, which still connects, and its package goes with it' {
    Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
    Register-Adapter
    Connect-Once
    # Everybody may open it here, unlike our own list: for the comparison in the documentation.
    $null = Get-Probe 'PassTunnel' $alice
    & "$PSScriptRoot/install-openvpn.ps1" -Release 2.6.19 | Out-Host
    Start-Sleep 10
    Show-Driver 'OpenVPN 2.6.19 after PassTunnel'
    $null = Get-Probe 'PassTunnel'
    $null = Get-Probe 'PassTunnel' $alice
    Connect-Once
    Invoke-Installer $NewVersion 0
    Connect-Once
    $isNeeded = @(Get-DcoAdapters | Where-Object { $_.Name -notlike 'PassTunnel*' -and $_.Version -like $shipped }).Count -gt 0
    Invoke-UninstallerCopy 0
    Show-Driver 'PassTunnel uninstalled'
    # The same the other way round: what is left for their adapter if ours was the first. Told, not judged.
    foreach ($adapter in Get-DcoAdapters) { $null = Get-Probe $adapter.Name }
    if (@(Get-Packages | Where-Object Version -like '1.3.3*').Count -ne 1) { throw 'Their driver is gone.' }
    if ([bool](Get-Packages | Where-Object Version -like $shipped) -ne $isNeeded) { throw "Our driver: an adapter of theirs uses it: $isNeeded" }
    Assert-TheirDriver
}
Remove-Rest

# ---------------------------------------------------------------- 5. a driver that is too old

Step 'beside ovpn-dco 1.2.1 it stops before it changes anything' {
    if (Test-Path -LiteralPath "$theirs\openvpn.exe") { Remove-OpenVpn 2.6.19 }
    Remove-Packages
    & "$PSScriptRoot/install-openvpn.ps1" -Release 2.6.12 | Out-Host
    Start-Sleep 10
    Show-Driver 'OpenVPN 2.6.12'
    $now = @(Get-MachineState)
    Invoke-Installer $NewVersion 21
    $said = Get-SetupLogEnd
    if ($said -notlike '*ovpn-dco 1.2.1*Nothing was changed.' -or $said -match 'update OpenVPN') { throw "It says: $said" }
    $said
    Assert-Same $now { Get-MachineState }
}
Remove-Rest
Step 'an installer that comes later and brings ovpn-dco 1.2.1: no session with it' {
    if (Test-Path -LiteralPath "$theirs\openvpn.exe") { Remove-OpenVpn 2.6.12 }
    Remove-Packages
    Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
    Register-Adapter
    Connect-Once
    & "$PSScriptRoot/install-openvpn.ps1" -Release 2.6.12 | Out-Host
    Start-Sleep 10
    Show-Driver 'OpenVPN 2.6.12 after PassTunnel'
    if ((Get-Ours).Version -notlike '1.2.1*') { throw 'It did not move our adapter, so this shows nothing.' }
    Assert-Reply (Invoke-Client $alice @('connect', $profilePath)) 'driver_not_supported' 'ovpn-dco 1.2.1*'
    if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN was started.' }
    Invoke-Installer $NewVersion 21
    Assert-Installed $NewVersion
    Invoke-UninstallerCopy 0
    if (!(Get-Packages | Where-Object Version -like '1.2.1*')) { throw 'Their driver is gone.' }
}
Remove-Rest

# ---------------------------------------------------------------- 6. an older tap-windows6 alone, as VPN programs without ovpn-dco have it

$with = $null
$tapCopy = Join-Path $proofRoot 'tap'
Step 'beside tap-windows6 9.26 the adapter for AnyConnect uses that driver, and theirs is as it was' {
    if (Test-Path -LiteralPath "$theirs\openvpn.exe") { Remove-OpenVpn 2.6.12 }
    Remove-Packages
    # What that leaves of ovpn-dco, and what our uninstaller would tidy up with our own.
    & "$system32\sc.exe" delete ovpn-dco | Out-Null
    & "$PSScriptRoot/install-openvpn.ps1" -Release 2.6.4 -Features 'OpenVPN,Drivers,Drivers.TAPWindows6' | Out-Host
    Start-Sleep 10
    Show-Taps 'OpenVPN 2.6.4'
    $package = @(Get-TapPackages)
    if ($package.Count -ne 1 -or $package[0].Version -notlike '9.26*' -or @(Get-Packages).Count) { throw 'These are not the drivers to try.' }
    $script:with = @(Get-MachineState)
    $script:others = @(Get-TheirTaps)
    if ($others.Count -ne 1 -or $others[0] -notlike '*tap=0') { throw "Their adapter is not one that everybody may open: $others" }
    Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
    Assert-Installed $OldVersion
    Register-Adapter
    Show-Taps 'installed'
    Connect-Once
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    if ((Get-OurTap).Inf -ne $package[0].Name -or @(Get-TapPackages).Count -ne 1) { throw 'Ours does not use their driver.' }
    Assert-Same $others { Get-TheirTaps } 0
    Invoke-UninstallerCopy 0
    Assert-Same $with { Get-MachineState }
    Assert-Same $others { Get-TheirTaps } 0
}
Remove-Rest
Step 'where a new adapter would change their tap-windows6, ours is left out with a reason' {
    try {
        # As OpenVPN 2.7 leaves it when it comes after 2.6.4: the new one is there, and the adapter is on the old one.
        & "$system32\pnputil.exe" /add-driver "$tapCopy\OemVista.inf" | Out-Host
        $added = Get-TapPackages | Where-Object Version -like '9.27*'
        if (!$added) { throw 'Windows did not take the package.' }
        $now = @(Get-MachineState)
        $new = Get-NewLog { Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)") }
        $said = @($new -like '*it would change the driver tap-windows6 9.26*')
        if ($said.Count -ne 1) { throw "The log says it $($said.Count) times." }
        $said[0]
        Assert-Installed $NewVersion -WithoutTap other_driver
        Connect-Once
        Assert-Same $others { Get-TheirTaps } 0
        Invoke-UninstallerCopy 0
        Assert-Same $now { Get-MachineState }
    } finally { if ($added) { & "$system32\pnputil.exe" /delete-driver $added.Name | Out-Host } }
    Assert-Same $with { Get-MachineState }
}
Remove-Rest
Step 'an uninstaller of theirs that takes ours along: the next installer makes it again, with our driver' {
    Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
    $id = (Get-OurTap).Id
    Remove-OpenVpn 2.6.4
    Start-Sleep 5
    Show-Taps 'OpenVPN 2.6.4 uninstalled'
    if (Get-OurTap) { $notShown.Add('the adapter for AnyConnect taken away by the uninstaller of OpenVPN') }
    Connect-Once
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    Show-Taps 'installed again'
    Invoke-UninstallerCopy 0
    Assert-NoTraceOfUs
    if (@(Get-TapPackages).Count -or @(Get-Taps).Count -or (Test-Path -LiteralPath "$system32\drivers\tap0901.sys")) { throw 'A driver or an adapter is left.' }
    "it was $id"
}
Remove-Rest
Step 'when their adapter has got the newer driver, as the app advises, the next installer makes ours' {
    & "$PSScriptRoot/install-openvpn.ps1" -Release 2.6.4 -Features 'OpenVPN,Drivers,Drivers.TAPWindows6' | Out-Host
    Start-Sleep 10
    & "$system32\pnputil.exe" /add-driver "$tapCopy\OemVista.inf" | Out-Host
    Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
    Assert-Installed $OldVersion -WithoutTap other_driver
    # As "Update driver" in the Device Manager.
    & "$system32\pnputil.exe" /add-driver "$tapCopy\OemVista.inf" /install | Out-Host
    Start-Sleep 5
    Show-Taps 'their driver updated'
    $others = @(Get-TheirTaps)
    if ($others.Count -ne 1 -or $others[0] -notlike '*Version=9.27*') { throw "Their adapter has not got the newer driver: $others" }
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    Connect-Once
    Invoke-UninstallerCopy 0
    Assert-Same $others { Get-TheirTaps } 0
    if (@(Get-TapPackages | Where-Object Version -like '9.27*').Count -ne 1) { throw 'Their driver is gone.' }
}
Remove-Rest
