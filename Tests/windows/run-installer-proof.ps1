# Proves the installer (docs/WINDOWS_INSTALLER.md) on a disposable Windows runner that has neither PassTunnel nor OpenVPN. It installs, updates and
# removes for real, and connects to a server in the runner's own Linux (wsl-server.sh). No password or key is ever written to the evidence.
[CmdletBinding()]
param(
    # Three installers as scripts/build-windows-installer.ps1 makes them: an older one, a newer one, and a still newer one whose service cannot start.
    [Parameter(Mandatory)] [string]$Installers,
    [Parameter(Mandatory)] [string]$OldVersion,
    [Parameter(Mandatory)] [string]$NewVersion,
    [Parameter(Mandatory)] [string]$BrokenVersion
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$proofRoot = Join-Path $env:RUNNER_TEMP 'passtunnel-installer-proof'
$null = New-Item -ItemType Directory -Force -Path $proofRoot
# What is uploaded.
$results = Join-Path $proofRoot 'results'
$pictures = Join-Path $results 'pictures'
$null = New-Item -ItemType Directory -Force -Path $pictures
$evidence = Join-Path $results 'evidence.log'
$setupLog = Join-Path $results 'setup.log'

$Installers = (Resolve-Path -LiteralPath $Installers).Path
$installDir = Join-Path $env:ProgramFiles 'PassTunnel'
$toolDir = Join-Path $env:ProgramFiles 'PassTunnelProofTools'
$shareDir = Join-Path $toolDir 'share'
$client = Join-Path $toolDir 'client\PassTunnel.Service.Tests.exe'
$appChecks = Join-Path $toolDir 'app\PassTunnel.App.Checks.exe'
$clicker = Join-Path $toolDir 'clicker\PassTunnel.Installer.Windows.exe'
$appStart = Join-Path $toolDir 'app-start\PassTunnel.App.Start.exe'
$system32 = [Environment]::SystemDirectory
$groupName = 'PassTunnel Users'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PassTunnel'
$computer = [ADSI]"WinNT://$env:COMPUTERNAME,computer"
$users = [System.Collections.Generic.List[object]]::new()
$problems = [System.Collections.Generic.List[string]]::new()
$notShown = [System.Collections.Generic.List[string]]::new()
$distro = "InstallerProof-$([guid]::NewGuid())"
$linuxRoot = '/tmp/passtunnel-openvpn-proof'
$serverProcess = $null
$imported = $false

function Write-Evidence([string]$Text) { "[$([DateTime]::UtcNow.ToString('HH:mm:ss'))] $Text" | Tee-Object -FilePath $evidence -Append | Out-Host }

function Step([string]$Title, [scriptblock]$Body) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        $detail = (& $Body) -join '; '
        Write-Evidence "PASS ${Title}: $detail ($($clock.Elapsed.TotalSeconds.ToString('0')) s)"
    } catch {
        $problems.Add("${Title}: $($_.Exception.Message)")
        Write-Evidence "FAIL ${Title}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
        if (Test-Path -LiteralPath $setupLog) { Get-Content -LiteralPath $setupLog -Tail 25 | ForEach-Object { Write-Evidence "  setup.log: $_" } }
        foreach ($name in 'service.log', 'openvpn.log') {
            $path = Join-Path $installDir "state\$name"
            if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Tail 15 | ForEach-Object { Write-Evidence "  ${name}: $_" } }
        }
    }
}

function Invoke-Linux {
    $output = & wsl.exe -d $distro -u root --exec @args
    if ($LASTEXITCODE -ne 0) { throw "WSL failed ($LASTEXITCODE) running $args" }
    $output
}

# ---------------------------------------------------------------- users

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

# Each start is a sign-in of its own, so the process has the groups the user is in at that moment.
function Start-As($User, [string]$File, [string[]]$Arguments, [string]$InputLine) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardInput = [bool]$InputLine
    $info.WorkingDirectory = $toolDir
    $info.UserName = $User.Name
    $info.Domain = $env:COMPUTERNAME
    $info.Password = $User.Password
    $info.LoadUserProfile = $true
    $process = [Diagnostics.Process]::Start($info)
    if ($InputLine) { $process.StandardInput.WriteLine($InputLine); $process.StandardInput.Close() }
    $process
}

function Wait-Output($Process, [int]$Seconds = 120) {
    $output = $Process.StandardOutput.ReadToEndAsync()
    if (!$Process.WaitForExit($Seconds * 1000)) { $Process.Kill($true); throw "$([IO.Path]::GetFileName($Process.StartInfo.FileName)) did not end in time." }
    $output.Result.Trim()
}

function Invoke-Client($User, [string[]]$Arguments) {
    $text = Wait-Output (Start-As $User $client $Arguments)
    $line = $text -split '\r?\n' | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
    if (!$line) { throw "The client printed nothing for '$Arguments'." }
    ConvertFrom-Json $line
}

function Assert-Reply($Reply, [string]$Code, [string]$Detail = '*') {
    $said = "$($Reply.reason) $($Reply.detail)".Trim()
    if ($Reply.code -cne $Code -or $said -cnotlike $Detail) { throw "Expected $Code ($Detail), got $($Reply.code) ($said)." }
    "$($Reply.code) $said".Trim()
}

function Connect-User($User) {
    Assert-Reply (Invoke-Client $User @('connect', $profilePath)) 'connected' '10.77.0.2/24, *'
    # Several tries: the server's own link comes and goes (wsl-server.sh).
    for ($i = 1; $i -le 10; $i++) {
        $body = Wait-Output (Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', 'http://10.77.0.1:18080/'))
        if ($body -ceq "token=$token;source=10.77.0.2") { return "token received through the tunnel at try $i" }
        Start-Sleep 1
    }
    throw 'No token through the tunnel.'
}

# What the user has, by the hashes. "running" is only there while the app runs.
function Get-UserFiles($User) {
    $folder = Join-Path (Split-Path $env:PUBLIC) "$($User.Name)\AppData\Local\PassTunnel"
    if (!(Test-Path -LiteralPath $folder)) { return }
    Get-ChildItem -LiteralPath $folder -Recurse -File -Force | Where-Object Name -ne 'running' | Sort-Object FullName |
        ForEach-Object { "$($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }
}

function Assert-UserFiles {
    if (($aliceFiles -join '|') -cne ((Get-UserFiles $alice) -join '|')) { throw "Alice's files have changed." }
    if (($bobFiles -join '|') -cne ((Get-UserFiles $bob) -join '|')) { throw "Bob's files have changed." }
    "$(@($aliceFiles).Count) and $(@($bobFiles).Count) files of two users unchanged"
}

# ---------------------------------------------------------------- the installer

function Get-Installer([string]$Version) { Join-Path $Installers "PassTunnel-$Version-Windows-x64.exe" }

function Invoke-Installer([string]$Version, [int]$Expected, [string[]]$Options = @()) {
    Write-Evidence "Running the installer of $Version"
    Add-Content -LiteralPath $setupLog -Value "---- install $Version $Options"
    $process = Start-Process -FilePath (Get-Installer $Version) -ArgumentList (@('/S') + $Options + "/LOG=$setupLog") -PassThru
    # Without this, the exit code can be lost.
    $null = $process.Handle
    if (!$process.WaitForExit(300000)) { $process.Kill($true); throw 'The installer did not end.' }
    if ($process.ExitCode -ne $Expected) { throw "The installer ended with $($process.ExitCode), expected $Expected." }
    "exit code $Expected"
}

function Get-SetupLogEnd { @(Get-Content -LiteralPath $setupLog)[-1] }

function Invoke-Uninstaller([string[]]$Options = @()) {
    Add-Content -LiteralPath $setupLog -Value "---- uninstall $Options"
    # It goes on as a copy of itself, which -Wait waits for too. The first one's exit code says nothing.
    Start-Process -FilePath (Join-Path $installDir 'Uninstall.exe') -ArgumentList (@('/S') + $Options + "/LOG=$setupLog") -Wait
    if ((Get-SetupLogEnd) -notlike '*PassTunnel is removed') { throw "The uninstaller's last words: $(Get-SetupLogEnd)" }
    'uninstalled'
}

function Assert-Installed([string]$Version) {
    $service = Get-CimInstance Win32_Service -Filter "Name='PassTunnel'"
    if ($service.State -ne 'Running' -or $service.StartMode -ne 'Auto') { throw "The service is $($service.State), $($service.StartMode)." }
    if ($service.PathName -ne "`"$installDir\PassTunnel.Service.exe`"") { throw "The service is $($service.PathName)." }
    foreach ($name in 'PassTunnel.exe', 'PassTunnel.Service.exe') {
        $found = (Get-Item -LiteralPath (Join-Path $installDir $name)).VersionInfo.FileVersion
        if ($found -ne "$Version.0") { throw "$name is $found, not $Version." }
    }
    $shown = Get-ItemProperty $uninstallKey
    if ($shown.DisplayVersion -ne $Version -or (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Version -ne $Version) { throw "Windows shows $($shown.DisplayVersion)." }
    foreach ($left in "$installDir.new", "$installDir.old") { if (Test-Path -LiteralPath $left) { throw "$left is left." } }
    $adapter = @(Get-NetAdapter -IncludeHidden | Where-Object Name -eq 'PassTunnel')
    if ($adapter.Count -ne 1 -or $adapter[0].InterfaceDescription -notlike '*OpenVPN Data Channel Offload*') { throw "$($adapter.Count) adapters: $($adapter.InterfaceDescription)" }
    if (!(Test-Path -LiteralPath (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\PassTunnel.lnk'))) { throw 'There is no shortcut.' }
    "$Version runs, adapter $($adapter[0].InterfaceGuid)"
}

# ---------------------------------------------------------------- the computer, before and after

# Lines that an uninstalled PassTunnel must leave as they were.
function Get-MachineState {
    Get-CimInstance Win32_Service | ForEach-Object { "service $($_.Name -replace '_[0-9a-f]{4,8}$', '')" } | Sort-Object -Unique
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services' | ForEach-Object { "service entry $($_.PSChildName -replace '_[0-9a-f]{4,8}$', '')" } | Sort-Object -Unique
    Get-ChildItem "$env:SystemRoot\INF" -Filter 'oem*.inf' | ForEach-Object { "driver package $((Get-FileHash -LiteralPath $_.FullName).Hash) $($_.Name)" }
    Get-ChildItem "$system32\DriverStore\FileRepository" -Directory -Filter 'ovpn*' | ForEach-Object { "driver folder $($_.Name)" }
    Get-ChildItem "$system32\drivers" -File | Where-Object Name -match '^(ovpn|tap)' | ForEach-Object { "driver file $($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }
    Get-NetAdapter -IncludeHidden | ForEach-Object { "adapter $($_.InterfaceGuid) $($_.Name)" }
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}' | ForEach-Object { "adapter entry $($_.PSChildName)" }
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Enum\ROOT\NET' -ErrorAction SilentlyContinue | ForEach-Object { "network device $($_.PSChildName)" }
    Get-LocalGroup | ForEach-Object { "group $($_.Name)" }
    foreach ($folder in $env:ProgramFiles, "$env:ProgramFiles\Common Files", ${env:ProgramFiles(x86)}, $env:ProgramData, "$env:ProgramData\Microsoft\Windows\Start Menu\Programs", $env:PUBLIC, "$env:PUBLIC\Desktop") {
        Get-ChildItem -LiteralPath $folder -Force | ForEach-Object { "in ${folder}: $($_.Name)" }
    }
    foreach ($key in 'HKLM:\SOFTWARE', 'HKLM:\SOFTWARE\WOW6432Node', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\SOFTWARE\Microsoft\SystemCertificates\TrustedPublisher\Certificates', 'HKLM:\SOFTWARE\Microsoft\SystemCertificates\ROOT\Certificates') {
        Get-ChildItem -LiteralPath $key -ErrorAction SilentlyContinue | ForEach-Object { "key $($_.Name)" }
    }
    foreach ($key in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run') {
        $item = Get-Item -LiteralPath $key -ErrorAction SilentlyContinue
        if ($item) { foreach ($name in $item.GetValueNames()) { "value $key $name" } }
    }
    foreach ($place in 'SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig', 'SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig') {
        Get-ChildItem -LiteralPath "HKLM:\$place" -ErrorAction SilentlyContinue | ForEach-Object { "name rule $($_.Name)" }
    }
    Get-NetFirewallRule | Where-Object { !$_.Owner } | ForEach-Object { "firewall rule $($_.Name)" }
    Get-ScheduledTask | Where-Object { $_.TaskPath -notlike '\Microsoft\*' } | ForEach-Object { "task $($_.TaskPath)$($_.TaskName)" }
    if (Test-Path -LiteralPath "$env:ProgramFiles\OpenVPN") {
        Get-ChildItem -LiteralPath "$env:ProgramFiles\OpenVPN" -Recurse -File | ForEach-Object { "OpenVPN file $($_.FullName) $((Get-FileHash -LiteralPath $_.FullName -ErrorAction SilentlyContinue).Hash)" }
        Get-CimInstance Win32_Service -Filter "Name LIKE 'OpenVPN%'" | ForEach-Object { "OpenVPN service $($_.Name) $($_.State) $($_.StartMode) $($_.PathName)" }
    }
}

function Get-NetworkState {
    Get-NetIPAddress | ForEach-Object { "address $($_.InterfaceIndex) $($_.IPAddress)/$($_.PrefixLength)" }
    Get-NetRoute | ForEach-Object { "route $($_.InterfaceIndex) $($_.DestinationPrefix) via $($_.NextHop) metric $($_.RouteMetric)" }
    Get-DnsClientServerAddress | ForEach-Object { "dns $($_.InterfaceIndex) $($_.AddressFamily) $($_.ServerAddresses -join ',')" }
}

# Windows takes a moment. What only comes or goes with Windows itself is seen by the word it has.
function Assert-Same([object[]]$Before, [scriptblock]$State, [int]$Seconds = 60, [string]$Except = '^$') {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        $changes = @(Compare-Object $Before @(& $State) | Where-Object { $_.InputObject -notmatch $Except })
        if (!$changes.Count) { return "$($Before.Count) entries as before" }
        Start-Sleep 3
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "Different: $(($changes | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" }) -join ', ')"
}

function Assert-NoTraceOfUs {
    $left = @(
        Get-Process -Name 'PassTunnel*', 'openvpn' -ErrorAction SilentlyContinue | ForEach-Object { "process $($_.Name)" }
        Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces' | Where-Object PSChildName -in $ourAdapters | ForEach-Object { "Windows' settings of the adapter $($_.PSChildName)" }
    )
    if ($left -like 'process *') { throw ($left -join ', ') }
    # Windows keeps this for every adapter there ever was. It is told, not judged.
    "left by Windows itself: $(if ($left) { $left -join ', ' } else { 'nothing' })"
}

$ourAdapters = [System.Collections.Generic.List[string]]::new()
function Register-Adapter { (Get-NetAdapter -IncludeHidden | Where-Object Name -eq 'PassTunnel').InterfaceGuid | ForEach-Object { $ourAdapters.Add($_) } }

# The rest of a test: the next one begins with a computer without PassTunnel, whatever happened.
function Remove-Rest {
    if (!(Test-Path -LiteralPath (Join-Path $installDir 'Uninstall.exe'))) { return }
    try { Write-Evidence "Cleaning up: $(Invoke-Uninstaller)" } catch { Write-Evidence "Cleaning up failed: $($_.Exception.Message)" }
}

try {
    # ---------------------------------------------------------------- what the tests need

    foreach ($version in $OldVersion, $NewVersion, $BrokenVersion) {
        $expected = (Get-Content -LiteralPath (Join-Path $Installers "PassTunnel-$version-Windows-SHA256SUMS.txt") | Where-Object { $_ -like '*-x64.exe' }).Split(' ')[0]
        if ((Get-FileHash -LiteralPath (Get-Installer $version)).Hash -ne $expected) { throw "The installer of $version has another hash." }
    }
    if (Test-Path "$env:ProgramFiles\OpenVPN") { throw 'This runner has OpenVPN already.' }

    foreach ($tool in @{ Project = 'privileged-service'; Folder = 'client' }, @{ Project = 'app'; Folder = 'app' }, @{ Project = 'installer-windows'; Folder = 'clicker' }, @{ Project = 'app-start'; Folder = 'app-start' }) {
        & dotnet publish "$PSScriptRoot/$($tool.Project)" -c Release --artifacts-path (Join-Path $proofRoot 'build') -o (Join-Path $toolDir $tool.Folder) --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish of $($tool.Project) failed with $LASTEXITCODE." }
    }
    $alice = New-ProofUser 'ptalice'
    $bob = New-ProofUser 'ptbob'

    $image = 'ubuntu-base-24.04.5-base-amd64.tar.gz'
    $archive = Join-Path $proofRoot $image
    Invoke-WebRequest "https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/$image" -OutFile $archive -TimeoutSec 180
    # Published in SHA256SUMS alongside the release.
    if ((Get-FileHash $archive -Algorithm SHA256).Hash -ne 'e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86') { throw 'Ubuntu Base checksum mismatch.' }
    & wsl.exe --import $distro (Join-Path $proofRoot 'linux') $archive --version 2
    if ($LASTEXITCODE -ne 0) { throw "WSL2 import failed ($LASTEXITCODE)." }
    $imported = $true
    $null = Invoke-Linux apt-get -o Acquire::Retries=3 -o APT::Update::Error-Mode=any update -qq
    $null = Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends openvpn openssl python3 iproute2 tcpdump >/dev/null'
    $shell = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'wsl-server.sh'))
    [IO.File]::WriteAllText((Join-Path $proofRoot 'wsl-server.sh'), $shell.Replace("`r`n", "`n"))
    $serverProcess = Start-Process wsl.exe -WorkingDirectory $proofRoot -ArgumentList "-d $distro -u root --exec /bin/bash ./wsl-server.sh" -PassThru -RedirectStandardOutput (Join-Path $proofRoot 'session.log') -RedirectStandardError (Join-Path $proofRoot 'server.log.err')
    $ready = $false
    for ($i = 0; $i -lt 60 -and !$serverProcess.HasExited; $i++) {
        Start-Sleep 1
        & wsl.exe -d $distro -u root --exec test -f "$linuxRoot/ready"
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
    }
    if (!$ready) { throw "The server in WSL did not start: $(Get-Content -LiteralPath (Join-Path $proofRoot 'server.log.err') -Tail 5)" }
    if (((Invoke-Linux ip -4 route get 1.1.1.1) -join ' ') -notmatch '\bsrc ([0-9.]+)') { throw 'Cannot determine the WSL IPv4 address.' }
    $serverAddress = $Matches[1]
    $token = Invoke-Linux cat "$linuxRoot/token"

    # The profile, for alice and bob alone.
    $null = New-Item -ItemType Directory -Force -Path $shareDir
    & "$system32\icacls.exe" $shareDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "$($alice.Name):(OI)(CI)RX" "$($bob.Name):(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'icacls failed.' }
    $profilePath = Join-Path $shareDir 'client.ovpn'
    $ca = (Invoke-Linux cat "$linuxRoot/ca.crt") -join "`n"
    $cert = (Invoke-Linux cat "$linuxRoot/client.crt") -join "`n"
    $key = (Invoke-Linux cat "$linuxRoot/client.key") -join "`n"
    $text = "client`ndev tun`nproto udp4`nremote $serverAddress 11940`nnobind`npersist-key`npersist-tun`nremote-cert-tls server`ndata-ciphers AES-256-GCM:AES-128-GCM`nverb 4`n" +
        "<ca>`n$ca`n</ca>`n<cert>`n$cert`n</cert>`n<key>`n$key`n</key>`n"
    [IO.File]::WriteAllText($profilePath, $text)
    # One that wants a sign-in, for the app.
    $appProfile = Join-Path $shareDir 'app.ovpn'
    [IO.File]::WriteAllText($appProfile, $text.Replace(' 11940', ' 11948') + "auth-user-pass`nsetenv opt block-outside-dns`n")

    # Bob has something in the folder of the app that nobody may touch.
    $null = Wait-Output (Start-As $bob "$system32\cmd.exe" @('/d', '/c', 'mkdir %LOCALAPPDATA%\PassTunnel & echo bob> %LOCALAPPDATA%\PassTunnel\mine.txt'))
    if (!@(Get-UserFiles $bob).Count) { throw "Bob's file was not written." }
    # Signs in before there is a group. This process waits, and then starts the app with the rights of that moment.
    $gate = Join-Path $shareDir 'installed'
    $early = Start-As $alice (Get-Process -Id $PID).Path @('-NoProfile', '-NonInteractive', '-Command',
        "while (!(Test-Path '$gate')) { Start-Sleep 1 }; 'example' | & '$appChecks' whole '$installDir\PassTunnelAppCore.dll' '$appProfile' NeedsSignIn")

    Write-Evidence "Server ready on $serverAddress"
    $clean = @(Get-MachineState)
    $clean | Set-Content -LiteralPath (Join-Path $results 'before.txt')

    # ---------------------------------------------------------------- 1. a computer without OpenVPN

    Step 'a silent installation for a standard user' {
        Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
        if (!(Select-String -LiteralPath $setupLog -SimpleMatch 'has to sign out of Windows and in again' -Quiet)) { throw 'The log does not say that alice has to sign in again.' }
        Assert-Installed $OldVersion
        Register-Adapter
        $members = @(Get-LocalGroupMember -Name $groupName).Name -join ', '
        if ($members -ne "$env:COMPUTERNAME\$($alice.Name)") { throw "The group has $members." }
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $installDir 'openvpn\openvpn.exe')
        if ($signature.Status -ne 'Valid') { throw "openvpn.exe: $($signature.Status)" }
    }
    Step 'the app tells a user who is new in the group to sign out once' {
        $null = New-Item -ItemType File -Path $gate
        $line = (Wait-Output $early 180) -split '\r?\n' | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
        if (!$line) { throw 'The app said nothing.' }
        Assert-Reply (ConvertFrom-Json $line) 'NeedsSignIn'
    }
    # The profile that app has just stored is what updates and the uninstaller must leave alone.
    $aliceFiles = @(Get-UserFiles $alice)
    $bobFiles = @(Get-UserFiles $bob)
    Step 'after the next sign-in the user connects through the installed service' {
        if (!$aliceFiles.Count) { throw 'Alice has no profile, so the later steps show nothing about it.' }
        Connect-User $alice
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
        "bob: $(Assert-Reply (Invoke-Client $bob @('status')) 'win32' '5')"
    }
    Step 'the installed app starts, with a picture of its window' {
        & $appStart (Join-Path $installDir 'PassTunnel.exe') (Join-Path $pictures 'app') | ForEach-Object { Write-Evidence "  $_" }
        if ($LASTEXITCODE -ne 0) { throw "The app did not start as it should ($LASTEXITCODE)." }
    }
    Step 'a standard user cannot change what was installed' {
        foreach ($folder in $installDir, "$installDir\openvpn", "$installDir\driver\win11") { $null = Assert-Reply (Invoke-Client $alice @('hostile', 'mkdir', "$folder\hers")) 'win32' '5' }
        'three folders refused'
    }

    # ---------------------------------------------------------------- 2. updates

    Step 'an update ends the connection and keeps the rest' {
        Start-Sleep 5
        $network = @(Get-NetworkState | Where-Object { $_ -notmatch ' 169\.254\.' })
        $adapter = $ourAdapters[0]
        Connect-User $alice
        if (!@(Compare-Object $network @(Get-NetworkState)).Count) { throw 'The snapshot does not show the tunnel.' }
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        if ((Get-NetAdapter -IncludeHidden | Where-Object Name -eq 'PassTunnel').InterfaceGuid -ne $adapter) { throw 'It is another adapter.' }
        if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN still runs.' }
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
        # Windows gives an unused adapter an address of its own when it likes to.
        Assert-Same $network { Get-NetworkState } 60 ' 169\.254\.'
        Assert-UserFiles
        Connect-User $alice
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    }
    Step 'an older version is refused' {
        Invoke-Installer $OldVersion 20
        Get-SetupLogEnd
        Assert-Installed $NewVersion
    }
    Step 'an update that fails while connected leaves the old version working' {
        Connect-User $alice
        Invoke-Installer $BrokenVersion 30
        Get-SetupLogEnd
        Assert-Installed $NewVersion
        Assert-UserFiles
        Connect-User $alice
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    }
    Step 'the same version again repairs' {
        Stop-Service PassTunnel
        Remove-Item -LiteralPath (Join-Path $installDir 'PassTunnelServiceCore.dll')
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        Connect-User $alice
    }

    # ---------------------------------------------------------------- 3. away again

    Step 'the uninstaller removes everything while connected, and no profiles' {
        # As the switch in the app's settings does it, for a user whose part of the registry is there.
        $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        if (!(Test-Path -LiteralPath $run)) { $null = New-Item -Path $run }
        $null = New-ItemProperty -LiteralPath $run -Name PassTunnel -Value "`"$installDir\PassTunnel.exe`" --background" -Force
        Invoke-Uninstaller
        if ((Get-Item -LiteralPath $run).GetValueNames() -contains 'PassTunnel') { throw 'The entry for the start is left.' }
        Assert-UserFiles
        Assert-NoTraceOfUs
        Get-MachineState | Set-Content -LiteralPath (Join-Path $results 'after.txt')
        Assert-Same $clean { Get-MachineState }
    }
    Remove-Rest

    # ---------------------------------------------------------------- 4. with the windows

    $mine = Join-Path $env:LOCALAPPDATA 'PassTunnel'
    Step 'installing with the windows' {
        & $clicker install (Get-Installer $NewVersion) $pictures | ForEach-Object { Write-Evidence "  $_" }
        if ($LASTEXITCODE -ne 0) { throw 'It did not go through all pages.' }
        Assert-Installed $NewVersion
        Register-Adapter
        "members: $(@(Get-LocalGroupMember -Name $groupName).Name -join ', ')"
        for ($i = 0; $i -lt 60 -and !($app = @(Get-Process -Name PassTunnel -ErrorAction SilentlyContinue)).Count; $i++) { Start-Sleep -Milliseconds 500 }
        if ($app.Count) { 'the last page has started the app' } else { $notShown.Add('the app started from the last page'); 'NOT SHOWN: the app was not started from the last page' }
    }
    Step 'uninstalling with the windows, with the profiles of the person who is there' {
        $null = New-Item -ItemType Directory -Force -Path $mine
        Set-Content -LiteralPath (Join-Path $mine 'mine.txt') -Value 'mine'
        & $clicker uninstall (Join-Path $installDir 'Uninstall.exe') $pictures --forget | ForEach-Object { Write-Evidence "  $_" }
        if ($LASTEXITCODE -ne 0) { throw 'It did not go through all pages.' }
        if (Test-Path -LiteralPath $mine) { throw 'The profiles are still there.' }
        Assert-UserFiles
        Assert-NoTraceOfUs
        Assert-Same $clean { Get-MachineState }
    }
    Remove-Rest
    if (Test-Path -LiteralPath $mine) { Remove-Item -LiteralPath $mine -Recurse -Force }

    # ---------------------------------------------------------------- 5. a computer that has OpenVPN

    & "$PSScriptRoot/install-openvpn.ps1"
    $theirs = Join-Path $env:ProgramFiles 'OpenVPN\bin'
    Start-Sleep 5
    $withOpenVpn = @(Get-MachineState)
    if (!@(Compare-Object $clean $withOpenVpn).Count) { throw 'The snapshot does not show OpenVPN.' }
    Step "beside somebody else's OpenVPN" {
        Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
        Assert-Installed $NewVersion
        Register-Adapter
        Connect-User $alice
        $path = (Get-Process -Name openvpn).Path
        if ($path -ne "$installDir\openvpn\openvpn.exe") { throw "It uses $path." }
        # Only what is ours may be new, and nothing may be gone.
        $gone = @(Compare-Object $withOpenVpn @(Get-MachineState) | Where-Object SideIndicator -eq '<=').InputObject
        if ($gone) { throw "Changed or gone: $($gone -join ', ')" }
        'nothing of it was changed'
        Invoke-Uninstaller
        Assert-NoTraceOfUs
        Assert-Same $withOpenVpn { Get-MachineState }
    }
    Step 'their OpenVPN still works' {
        $version = @(& "$theirs\openvpn.exe" --version)[0]
        if ($version -notlike 'OpenVPN 2.7.10*') { throw "It says $version." }
        & "$theirs\tapctl.exe" create --name ProofOfTheirs --hwid ovpn-dco | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'It cannot make an adapter with its driver any more.' }
        & "$theirs\tapctl.exe" delete ProofOfTheirs | Out-Null
        'its version, and an adapter with its driver'
    }
    Remove-Rest
} catch {
    $problems.Add("$($_.Exception.Message)")
    Write-Evidence "FAIL: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
} finally {
    # Each on its own, so that one failure does not keep the rest, above all the key of the test server, from being removed.
    foreach ($action in @(
            { if ($profilePath -and (Test-Path -LiteralPath $profilePath)) { Remove-Item -LiteralPath $profilePath, $appProfile -ErrorAction SilentlyContinue } }
            { if ($early -and !$early.HasExited) { $early.Kill($true) } }
            {
                if ($imported) {
                    & wsl.exe -d $distro -u root --exec tail -n 200 "$linuxRoot/openvpn.log" | Set-Content -LiteralPath (Join-Path $results 'server.log')
                    & wsl.exe --terminate $distro
                    & wsl.exe --unregister $distro
                }
            }
            { foreach ($user in $users) { $computer.Delete('User', $user.Name) } })) {
        try { $null = & $action } catch { Write-Evidence "Cleanup: $($_.Exception.Message)" }
    }
}
if ($problems.Count) { throw ("$($problems.Count) problems:`n" + ($problems -join "`n")) }
Write-Evidence "Every step passed$(if ($notShown.Count) { ", but this was not shown: $($notShown -join ', ')" })"
