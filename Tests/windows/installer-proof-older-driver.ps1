# The part of run-installer-proof.ps1 for a computer where another program has brought an older ovpn-dco (issue #402). It runs inside that script and uses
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
function Get-Theirs { Get-DcoAdapters | Where-Object Name -ne 'PassTunnel' | ForEach-Object { "$($_.Name) $($_.Id) $($_.Instance) $($_.Inf) $($_.Version) list=$($_.List)" } }

# The devices made for ovpn-dco, also those without a driver, which are in no other list.
function Get-DcoDevices {
    foreach ($entry in Get-ChildItem -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Enum\ROOT\NET' -ErrorAction SilentlyContinue) {
        if ($entry.GetValue('HardwareID') -notcontains 'ovpn-dco') { continue }
        $mark = (Get-ItemProperty -LiteralPath "$($entry.PSPath)\Device Parameters" -ErrorAction SilentlyContinue).PassTunnelAdapter
        [pscustomobject]@{ Instance = "ROOT\NET\$($entry.PSChildName)"; Driver = $entry.GetValue('Driver'); Mark = $mark }
    }
}

function Show-Driver([string]$When) {
    foreach ($device in Get-DcoDevices) { Say "${When}: $device" }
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
    if (@(Get-Packages).Count -ne 1) { throw 'A driver package was added.' }
    $probe = Get-Probe 'PassTunnel'
    if ($probe.loaded -ne '1.3.3') { throw "The driver $($probe.loaded) is loaded." }
    $null = Get-Probe 'PassTunnel' $alice
    $gone = @(Compare-Object $with @(Get-MachineState) | Where-Object SideIndicator -eq '<=').InputObject
    if ($gone) { throw "Changed or gone: $($gone -join ', ')" }
    "adapter on $($ours.Inf) $($ours.Version); theirs: $(Assert-Same $others { Get-Theirs } 0)"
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
    $marked = Get-DcoDevices | Where-Object Mark
    if ($marked.Instance -ne (Get-Ours).Instance -or $marked.Mark -ne (Get-Ours).Id) { throw "Our device has no mark: $marked" }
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
    # What the other OpenVPN may have left is not ours to judge.
    $theirDevices = @((Get-DcoDevices).Instance | Where-Object { $_ -ne (Get-Ours).Instance })
    Remove-Packages
    Start-Sleep 3
    Show-Driver 'driver taken away'
    $said = Assert-Reply (Invoke-Client $alice @('connect', $profilePath)) 'adapter_missing'
    Invoke-Installer $NewVersion 0
    Assert-Installed $NewVersion
    Register-Adapter
    Show-Driver 'repaired'
    Connect-Once
    if ((Get-Probe 'PassTunnel').loaded -ne '2.8.15') { throw 'Our driver is not loaded.' }
    Invoke-UninstallerCopy 0
    Assert-NoTraceOfUs
    if (@(Get-Packages).Count -or @(Get-DcoAdapters).Count -or @(Get-DcoDevices | Where-Object Instance -notin $theirDevices).Count) { throw "A driver or an adapter is left: $(Get-DcoDevices)" }
    $said
}
Remove-Rest
Step 'a device without a driver that only has the number of ours is left alone' {
    Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
    Register-Adapter
    $ours = Get-Ours
    Remove-Packages
    Start-Sleep 3
    Show-Driver 'driver taken away again'
    $device = Get-DcoDevices | Where-Object Instance -eq $ours.Instance
    if (!$device -or $device.Driver) { throw "This is not the device to try: $device" }
    # Whether Windows keeps the mark when the driver goes. If it does not, our own device would stay in the step above.
    if (!$device.Mark) { throw 'The mark went with the driver.' }
    try {
        # Without the mark it is what another program's would be that got the number of ours and never had a driver.
        Remove-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Enum\$($ours.Instance)\Device Parameters" -Name PassTunnelAdapter
        $log = @(Get-NewLog { Invoke-Installer $NewVersion 0 })
        Assert-Installed $NewVersion
        Register-Adapter
        Show-Driver 'repaired beside that device'
        if (!($log -like "*The device $($ours.Instance) stays*")) { throw "The log does not say it: $($log -join ' | ')" }
        if ((Get-Ours).Id -eq $ours.Id -or (Get-Ours).Instance -eq $ours.Instance) { throw 'There is no new adapter.' }
        Connect-Once
        Invoke-UninstallerCopy 0
        if ((Get-DcoDevices).Instance -notcontains $ours.Instance) { throw 'The device is gone.' }
        "$($ours.Instance) is still there"
    } finally { & "$system32\pnputil.exe" /remove-device $ours.Instance | Out-Host }
}
Remove-Rest
if (@(Get-Packages).Count) { Remove-Packages }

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
    $isNeeded = @(Get-DcoAdapters | Where-Object { $_.Name -ne 'PassTunnel' -and $_.Version -like $shipped }).Count -gt 0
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
