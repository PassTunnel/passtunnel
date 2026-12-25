# Proves the installer (docs/WINDOWS_INSTALLER.md) on a disposable Windows runner that has neither PassTunnel nor OpenVPN. It installs, updates and
# removes for real, and connects to a server in the runner's own Linux (wsl-server.sh). No password or key is ever written to the evidence.
[CmdletBinding()]
param(
    # Three installers as scripts/build-windows-installer.ps1 makes them: an older one, a newer one, and a still newer one whose service cannot start.
    [Parameter(Mandatory)] [string]$Installers,
    [Parameter(Mandatory)] [string]$OldVersion,
    [Parameter(Mandatory)] [string]$NewVersion,
    [Parameter(Mandatory)] [string]$BrokenVersion,
    # "older-driver" is installer-proof-older-driver.ps1 instead of the tests here, on a runner of its own, "anyconnect" installer-proof-anyconnect.ps1, "update" installer-proof-update.ps1, and
    # the others are in installer-proof-silent.ps1.
    [ValidateSet('main', 'anyconnect', 'older-driver', 'update', 'silent', 'silent-waits', 'silent-connections', 'silent-refused', 'silent-failures', 'silent-obstacles', 'silent-click', 'published', 'published-updater')] [string]$Part = 'main',
    # For the updates: a beta between the old and the new one, and where the old one and the beta look for updates.
    [string]$BetaVersion,
    [int]$UpdatePort,
    # For "published" and "published-updater": the source of the first published beta as a test build, older than the old one, and this code with a version above that beta.
    [string]$FromVersion,
    [string]$NextVersion,
    # And the second one, the first whose service installs updates.
    [string]$SilentVersion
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
# Always this one, and only administrators can read it.
$setupLog = Join-Path $env:SystemRoot 'Logs\PassTunnel\setup.log'
# What the installer's own window was doing. Only there after one that did not go well.
$trace = Join-Path $env:SystemRoot 'Logs\PassTunnel\installer.log'

$Installers = (Resolve-Path -LiteralPath $Installers).Path
$installDir = Join-Path $env:ProgramFiles 'PassTunnel'
$setupDir = "$installDir.setup"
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
$desktop = $null
$imported = $false

function Write-Evidence([string]$Text) { "[$([DateTime]::UtcNow.ToString('HH:mm:ss'))] $Text" | Tee-Object -FilePath $evidence -Append | Out-Host }

function Step([string]$Title, [scriptblock]$Body) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    # So that a machine that goes silent has said where.
    Write-Evidence "BEGIN $Title"
    try {
        $detail = (& $Body) -join '; '
        Write-Evidence "PASS ${Title}: $detail ($($clock.Elapsed.TotalSeconds.ToString('0')) s)"
    } catch {
        $problems.Add("${Title}: $($_.Exception.Message)")
        Write-Evidence "FAIL ${Title}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
        if (Test-Path -LiteralPath $setupLog) { Get-Content -LiteralPath $setupLog -Tail 25 | ForEach-Object { Write-Evidence "  setup.log: $_" } }
        foreach ($name in 'service.log', 'openvpn.log', 'openvpn-2.log', 'connect.log') {
            $path = Join-Path $installDir "state\$name"
            if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Tail 15 | ForEach-Object { Write-Evidence "  ${name}: $_" } }
        }
        # Its connections would be in the way of the next steps.
        if ($Part -ceq 'anyconnect') { try { $null = Invoke-Client $alice @('disconnect') } catch { Write-Evidence "  and it could not be disconnected: $($_.Exception.Message)" } }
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
function Start-As($User, [string]$File, [string[]]$Arguments, [string]$InputLine, [switch]$KeepsInput) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardInput = $KeepsInput -or [bool]$InputLine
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

# As in a new terminal: a new sign-in gets its PATH from the registry, and this script's own is never changed.
function Invoke-CommandLine($User, [string]$Words, [int]$Expected = 0) {
    $process = Start-As $User "$system32\cmd.exe" @('/d', '/c', "passtunnel $Words")
    $result = Wait-Output $process 30
    if ($process.ExitCode -ne $Expected -or !$result) { throw "passtunnel $Words failed the output or exit check." }
    $result
}

# A command that hangs: .NET waits at its start for a debugger that never comes.
function Start-HangingCommand($User) {
    $null = Start-As $User "$system32\cmd.exe" @('/d', '/c', 'set DOTNET_DefaultDiagnosticPortSuspend=1&& passtunnel status')
    for ($i = 0; $i -lt 100; $i++) {
        $found = @(Get-Process -Name passtunnel -ErrorAction SilentlyContinue | Where-Object Path -eq "$installDir\bin\passtunnel.exe")
        if ($found.Count -eq 1) {
            $null = $found[0].Handle
            Start-Sleep 5
            if ($found[0].HasExited) { throw 'The command does not hang, so this shows nothing.' }
            return $found[0]
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'The command did not start.'
}

# With its kind.
function Get-RawPath {
    $key = Get-Item 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
    "$($key.GetValueKind('Path')) $($key.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames))"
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

# With an ID beside other connections. Without one it has to be alone.
function Connect-User($User, [string]$Id) {
    $began = [DateTime]::UtcNow.ToString('HH:mm:ss.fff')
    $reply = Invoke-Client $User $(if ($Id) { @('connect-as', $Id, $profilePath) } else { @('connect', $profilePath) })
    # All of it and each time: the next connect starts a new log.
    $log = Join-Path $installDir 'state\openvpn.log'
    "[$began] connect: $($reply.code) $($reply.reason)", $(if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }) | Add-Content -LiteralPath (Join-Path $results 'client.log')
    Assert-Reply $reply 'connected' '10.77.0.2/24, *'
    # Several tries: the server's own link comes and goes (wsl-server.sh).
    for ($i = 1; $i -le 10; $i++) {
        $body = Wait-Output (Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', 'http://10.77.0.1:18080/'))
        if ($body -ceq "token=$token;source=10.77.0.2") { return "token received through the tunnel at try $i" }
        Start-Sleep 1
    }
    throw 'No token through the tunnel.'
}

# Beside that one, to a server with another network.
function Connect-Second($User) {
    $reply = Invoke-Client $User @('connect-as', 'second', $secondProfile)
    "connect second: $($reply.code) $($reply.reason)" | Add-Content -LiteralPath (Join-Path $results 'client.log')
    Assert-Reply $reply 'connected' '10.81.0.2/24, *'
    if (@(Get-Process -Name openvpn).Count -ne 2) { throw 'There are not two connections.' }
    foreach ($place in @('10.99.0.1', '10.81.0.2'), @('10.77.0.1', '10.77.0.2')) {
        for ($i = 1; $i -le 10; $i++) {
            $body = Wait-Output (Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', "http://$($place[0]):18080/"))
            if ($body -ceq "token=$token;source=$($place[1])") { break }
            Start-Sleep 1
        }
        if ($i -gt 10) { throw "With two connections, no token from $($place[0])." }
    }
    'two connections, each with its token'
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

# The exit code, or an error if it takes too long.
function Invoke-Program([string]$File, [string[]]$Arguments) {
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru
    # Without this, the exit code can be lost.
    $null = $process.Handle
    if (!$process.WaitForExit(300000)) { $process.Kill($true); throw "$([IO.Path]::GetFileName($File)) did not end." }
    $process.ExitCode
}

function Invoke-Installer([string]$Version, [int]$Expected, [string[]]$Options = @()) {
    Write-Evidence "Running the installer of $Version $Options"
    $code = Invoke-Program (Get-Installer $Version) (@('/S') + $Options)
    if ($code -ne $Expected) { throw "The installer ended with $code, expected $Expected. $(Get-SetupLogEnd)" }
    if (Test-Path -LiteralPath $setupDir) { throw "$setupDir is left." }
    # The old one can be from before there was a trace.
    if ($Version -ne $OldVersion) { Assert-Trace $Expected }
    "exit code $Expected"
}

function Assert-Trace([int]$Code) {
    if (!$Code) {
        if (Test-Path -LiteralPath $trace) { throw "The trace is left: $(@(Get-Content -LiteralPath $trace)[-1])" }
        return
    }
    $lines = @(Get-Content -LiteralPath $trace)
    if ($Code -ne 1 -and $lines[-1] -ne "the helper ended with $Code") { throw "The trace ends with `"$($lines[-1])`"." }
    if ((Get-Item -LiteralPath $trace).Length -gt 2048) { throw 'The trace is too long.' }
    foreach ($private in $alice.Name, $bob.Name, $env:USERNAME, $env:COMPUTERNAME, 'Users\') { if ("$lines".Contains($private, 'OrdinalIgnoreCase')) { throw 'The trace has a private word.' } }
    foreach ($path in $trace, (Split-Path $trace)) {
        $others = (Get-Acl -LiteralPath $path).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]).IdentityReference.Value | Where-Object { $_ -notin 'S-1-5-18', 'S-1-5-32-544' }
        if ($others) { throw "$path is open to $($others -join ', ')." }
    }
}

function Get-SetupLogEnd { if (Test-Path -LiteralPath $setupLog) { @(Get-Content -LiteralPath $setupLog)[-1] } }

# What the log has got since the script began to run.
function Get-NewLog([scriptblock]$Body) {
    $before = if (Test-Path -LiteralPath $setupLog) { @(Get-Content -LiteralPath $setupLog).Count } else { 0 }
    $null = & $Body
    if (Test-Path -LiteralPath $setupLog) { @(Get-Content -LiteralPath $setupLog | Select-Object -Skip $before) }
}

function Invoke-Uninstaller {
    # It goes on as a copy of itself, and the first one's exit code says nothing. Not -Wait, which waits for ever.
    $first = Start-Process -FilePath (Join-Path $installDir 'Uninstall.exe') -ArgumentList '/S' -PassThru
    $null = $first.Handle
    if (!$first.WaitForExit(60000)) { $first.Kill($true); throw 'The uninstaller did not go on as a copy.' }
    foreach ($child in Get-CimInstance Win32_Process -Filter "ParentProcessId=$($first.Id)" | Where-Object CreationDate -ge $first.StartTime) {
        $copy = Get-Process -Id $child.ProcessId -ErrorAction SilentlyContinue
        if ($copy -and !$copy.WaitForExit(120000)) { $copy.Kill($true); throw "The uninstaller did not end. $(Get-SetupLogEnd)" }
    }
    if ((Get-SetupLogEnd) -notlike '*PassTunnel is removed') { throw "The uninstaller's last words: $(Get-SetupLogEnd)" }
    'uninstalled'
}

# Goes through the windows. The end of its output is not waited for: a program that is left can keep that open.
function Invoke-Clicker([string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($clicker)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $process = [Diagnostics.Process]::Start($info)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $line = $process.StandardOutput.ReadLineAsync()
    while ($true) {
        if ($line.Wait(500)) {
            if ($null -eq $line.Result) { break }
            Write-Evidence "  $($line.Result)"
            $line = $process.StandardOutput.ReadLineAsync()
        } elseif ($process.HasExited) { break }
        elseif ($clock.Elapsed.TotalSeconds -gt 300) { $process.Kill($true); throw 'The program that goes through the pages did not end.' }
    }
    if (!$process.WaitForExit(10000)) { $process.Kill($true); throw 'The program that goes through the pages did not end.' }
    if ($process.ExitCode -ne 0) { throw 'It did not go through all pages.' }
}

# As docs/WINDOWS_INSTALLER.md tells an administrator who wants the exit code: a copy, which then does not go on as another one.
function Invoke-UninstallerCopy([int]$Expected) {
    $copy = Join-Path $toolDir 'Uninstall.exe'
    Copy-Item -LiteralPath (Join-Path $installDir 'Uninstall.exe') -Destination $copy -Force
    # The last one, and without quotes although it has a space.
    $code = Invoke-Program $copy @('/S', "_?=$installDir")
    if ($code -ne $Expected) { throw "The uninstaller ended with $code, expected $Expected. $(Get-SetupLogEnd)" }
    if (Test-Path -LiteralPath $setupDir) { throw "$setupDir is left." }
    Assert-Trace $Expected
    "uninstaller's exit code $Expected"
}

# Windows can say that a service is stopped while its process is still ending, with the files of its program loaded. For a step that changes them.
function Stop-ServiceAndWait([string]$Name) {
    $id = (Get-CimInstance Win32_Service -Filter "Name='$Name'").ProcessId
    # Taken before the stop, so that a later process with the same number is not waited for. 0 is no process.
    $process = if ($id) { Get-Process -Id $id -ErrorAction SilentlyContinue }
    Stop-Service $Name
    if ($process -and !$process.WaitForExit(30000)) { throw "The service $Name is stopped, but its process $id did not end in 30 s." }
}

# "tap=0" if this script, or that user, may open an adapter with tap-windows6, and "tap=5" if not.
function Get-TapOpen([string]$Adapter, $User) {
    for ($i = 0; ; $i++) {
        $said = "$(if ($User) { Wait-Output (Start-As $User $client @('tap', $Adapter)) } else { & $client tap $Adapter })".Trim()
        # Its device is away for a moment after it was made.
        if ($said -ne 'tap=2' -or $i -ge 20) { return $said }
        Start-Sleep -Milliseconds 500
    }
}

# WithoutTap is the reason that the record has to give why there is no adapter for AnyConnect.
function Assert-Installed([string]$Version, [ValidateSet('', 'other_driver', 'not_added')] [string]$WithoutTap = '', [switch]$HasTunnel) {
    $service = Get-CimInstance Win32_Service -Filter "Name='PassTunnel'"
    if ($service.State -ne 'Running' -or $service.StartMode -ne 'Auto') { throw "The service is $($service.State), $($service.StartMode)." }
    if ($service.PathName -ne "`"$installDir\PassTunnel.Service.exe`"" -or $service.StartName -ne 'LocalSystem') { throw "The service is $($service.PathName) as $($service.StartName)." }
    foreach ($name in 'PassTunnel.exe', 'PassTunnel.Service.exe') {
        $found = (Get-Item -LiteralPath (Join-Path $installDir $name)).VersionInfo.FileVersion
        if ($found -ne "$($Version -replace '-.*').0") { throw "$name is $found, not $Version." }
    }
    $shown = Get-ItemProperty $uninstallKey
    if ($shown.DisplayVersion -ne $Version -or (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Version -ne $Version) { throw "Windows shows $($shown.DisplayVersion)." }
    foreach ($left in "$installDir.new", "$installDir.old", "$installDir.undone") { if (Test-Path -LiteralPath $left) { throw "$left is left." } }
    $adapter = @(Get-NetAdapter -IncludeHidden | Where-Object Name -eq 'PassTunnel')
    if ($adapter.Count -ne 1 -or $adapter[0].InterfaceDescription -notlike '*OpenVPN Data Channel Offload*') { throw "$($adapter.Count) adapters: $($adapter.InterfaceDescription)" }
    # One for each connection, and one for AnyConnect. The first versions could have one connection.
    $isFirst = $Version -in $FromVersion, $SilentVersion, '1.9.1-beta.1', '1.9.2-beta.1'
    $names = @(Get-NetAdapter -IncludeHidden | Where-Object Name -like 'PassTunnel*' | Sort-Object Name).Name -join ', '
    $expected = ($isFirst ? 'PassTunnel' : 'PassTunnel, PassTunnel 2, PassTunnel 3, PassTunnel 4') + ($isFirst -or $WithoutTap ? '' : ', PassTunnel TAP')
    if ($names -cne $expected) { throw "The adapters are $names." }
    $tap = Get-NetAdapter -IncludeHidden | Where-Object Name -eq 'PassTunnel TAP'
    $record = Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel'
    if ("$($record.TapAdapter)" -ne "$($tap.InterfaceGuid)") { throw "The record has $($record.TapAdapter) for AnyConnect, and the adapter is $($tap.InterfaceGuid)." }
    if ("$($record.TapProblem)" -cne $WithoutTap) { throw "The reason in the record is '$($record.TapProblem)', not '$WithoutTap'." }
    # The service passes it on, to members alone. That of the first versions does not know it.
    if (!$isFirst -and @(Get-LocalGroupMember -Name $groupName).Name -contains "$env:COMPUTERNAME\$($alice.Name)") {
        $status = Invoke-Client $alice @('sessions')
        if ($null -eq $status.sessions -or "$($status.anyConnectProblem)" -cne $WithoutTap) { throw "The service says $($status.code) and '$($status.anyConnectProblem)' of the adapter for AnyConnect, not '$WithoutTap'." }
    }
    if ($tap) {
        if ($tap.InterfaceDescription -notlike 'TAP-Windows*') { throw "The adapter for AnyConnect is $($tap.InterfaceDescription)." }
        $open = "$(Get-TapOpen 'PassTunnel TAP') and $(Get-TapOpen 'PassTunnel TAP' $alice)"
        # The driver lets one program in at a time, and that is ours while AnyConnect is connected.
        if ($open -ne ($HasTunnel ? 'tap=31 and tap=5' : 'tap=0 and tap=5')) { throw "The adapter for AnyConnect, for an administrator and for a standard user: $open." }
    }
    if (!(Test-Path -LiteralPath (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\PassTunnel.lnk'))) { throw 'There is no shortcut.' }
    "$Version runs, adapter $($adapter[0].InterfaceGuid)"
}

# ---------------------------------------------------------------- the computer, before and after

# Short, and the same for the same content.
function Get-Digest([string]$Text) { [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Text))).Substring(0, 16) }

function Get-AccessList([string]$Path) { Get-Digest (Get-Acl -LiteralPath $Path -ErrorAction SilentlyContinue).Sddl }

# Names and contents.
function Get-Values($Key) {
    foreach ($name in $Key.GetValueNames()) {
        $value = $Key.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
        "value $($Key.Name) $name $(Get-Digest ($value -join '|'))"
    }
}

# Lines that an uninstalled PassTunnel must leave as they were.
function Get-MachineState {
    Get-CimInstance Win32_Service | ForEach-Object { "service $($_.Name -replace '_[0-9a-f]{4,8}$', '')" } | Sort-Object -Unique
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services' | ForEach-Object {
        $entry = $_
        # Defender's own temporary drivers, which come and go.
        if ($entry.PSChildName -cmatch '^MpKsl[0-9a-f]{8}$') { return }
        # Another one, which it adds by itself. Only from its own folder: anything else with this name counts.
        if ($entry.PSChildName -eq 'KslD' -and $entry.GetValue('ImagePath') -match '^system32\\drivers\\wd\\[^\\]+$') { return }
        # Defender updates itself at any time, with another path and other rights. Of its services, only that they are there.
        if ($entry.PSChildName -in 'MDCoreSvc', 'WdAiNisDrv', 'WdFilter', 'WdNisSvc', 'WinDefend') { return "service entry $($entry.PSChildName)" }
        # Windows itself changes how these two start: the second one does it by its own downloads.
        $settings = foreach ($name in 'ImagePath', 'ObjectName', 'Type', 'Start') { if ($name -ne 'Start' -or $entry.PSChildName -notin 'TrustedInstaller', 'BITS') { "$name=$($entry.GetValue($name))" } }
        # Not even administrators may read it for each.
        $security = try { $entry.OpenSubKey('Security') } catch { }
        if ($security) { $settings += "access=$(Get-Digest ($security.GetValue('Security') -join ','))" }
        "service entry $($entry.PSChildName -replace '_[0-9a-f]{4,8}$', '') $($settings -join ' ')"
    } | Sort-Object -Unique
    Get-ChildItem "$env:SystemRoot\INF" -Filter 'oem*.inf' | ForEach-Object { "driver package $((Get-FileHash -LiteralPath $_.FullName).Hash) $($_.Name)" }
    Get-ChildItem "$system32\DriverStore\FileRepository" -Directory | Where-Object Name -match '^(ovpn|oemvista)' | ForEach-Object { "driver folder $($_.Name)" }
    Get-ChildItem "$system32\drivers" -File | Where-Object Name -match '^(ovpn|tap)' | ForEach-Object { "driver file $($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }
    Get-NetAdapter -IncludeHidden | ForEach-Object { "adapter $($_.InterfaceGuid) $($_.Name)" }
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}' | ForEach-Object { "adapter entry $($_.PSChildName)" }
    Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Enum\ROOT\NET' -ErrorAction SilentlyContinue | ForEach-Object { "network device $($_.PSChildName)" }
    foreach ($group in Get-LocalGroup) {
        "group $($group.Name)"
        Get-LocalGroupMember -Group $group -ErrorAction SilentlyContinue | ForEach-Object { "member of $($group.Name) $($_.SID)" }
    }
    Get-LocalUser | ForEach-Object { "user $($_.Name) $($_.Enabled)" }
    foreach ($folder in $env:ProgramFiles, "$env:ProgramFiles\Common Files", ${env:ProgramFiles(x86)}, $env:ProgramData, "$env:ProgramData\Microsoft\Windows\Start Menu\Programs", $env:PUBLIC, "$env:PUBLIC\Desktop") {
        "access to $folder $(Get-AccessList $folder)"
        Get-ChildItem -LiteralPath $folder -Force | ForEach-Object { "in ${folder}: $($_.Name)" }
    }
    foreach ($folder in "$env:SystemRoot\Logs", "$env:SystemRoot\INF", "$system32\drivers") { "access to $folder $(Get-AccessList $folder)" }
    Get-ChildItem -LiteralPath $env:ProgramFiles -Force -Directory | ForEach-Object { "access to $($_.FullName) $(Get-AccessList $_.FullName)" }
    foreach ($key in 'HKLM:\SOFTWARE', 'HKLM:\SYSTEM\CurrentControlSet\Services', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall') { "access to $key $(Get-AccessList $key)" }
    foreach ($key in 'HKLM:\SOFTWARE', 'HKLM:\SOFTWARE\WOW6432Node', 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\SOFTWARE\Microsoft\SystemCertificates\TrustedPublisher\Certificates', 'HKLM:\SOFTWARE\Microsoft\SystemCertificates\ROOT\Certificates') {
        Get-ChildItem -LiteralPath $key -ErrorAction SilentlyContinue | ForEach-Object { "key $($_.Name)" }
    }
    foreach ($key in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run', 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run') {
        $item = Get-Item -LiteralPath $key -ErrorAction SilentlyContinue
        if ($item) { Get-Values $item }
    }
    foreach ($place in 'SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig', 'SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig') {
        Get-ChildItem -LiteralPath "HKLM:\$place" -ErrorAction SilentlyContinue | ForEach-Object { "name rule $($_.Name)"; Get-Values $_ }
    }
    foreach ($key in 'HKLM:\SOFTWARE\OpenVPN', 'HKLM:\SOFTWARE\PassTunnel') {
        $item = Get-Item -LiteralPath $key -ErrorAction SilentlyContinue
        if ($item) { Get-Values $item }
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

# While we are installed: only what is ours may be new, and nothing may be gone. The PATH is one value, so it is compared on its own.
function Assert-NothingGone([object[]]$Before, [string]$PathBefore) {
    $gone = @(Compare-Object $Before @(Get-MachineState) | Where-Object SideIndicator -eq '<=' | Where-Object InputObject -notmatch '\\Session Manager\\Environment Path ').InputObject
    if ($gone) { throw "Changed or gone: $($gone -join ', ')" }
    if ((Get-RawPath) -cne "$PathBefore;$installDir\bin") { throw 'The PATH is not the old one with the command.' }
}

function Assert-NoTraceOfUs {
    $left = @(
        # Not the program of the proof that stands for Explorer.
        Get-Process -Name 'PassTunnel*', 'openvpn' -ErrorAction SilentlyContinue | Where-Object { !$desktop -or $_.Id -ne $desktop.Id } | ForEach-Object { "process $($_.Name)" }
        Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces' | Where-Object PSChildName -in $ourAdapters | ForEach-Object { "Windows' settings of the adapter $($_.PSChildName)" }
    )
    if ($left -like 'process *') { throw ($left -join ', ') }
    # Windows keeps this for every adapter there ever was. It is told, not judged.
    "left by Windows itself: $(if ($left) { $left -join ', ' } else { 'nothing' })"
}

$ourAdapters = [System.Collections.Generic.List[string]]::new()
function Register-Adapter { (Get-NetAdapter -IncludeHidden | Where-Object Name -like 'PassTunnel*' | Sort-Object Name).InterfaceGuid | ForEach-Object { $ourAdapters.Add($_) } }

# What a program of a standard user tries, again and again until $Stop is there. Prints where it was and what it could do.
$attack = @'
param([string]$InstallDir, [string]$Log, [string]$Stop)
$seen = @{}
$done = @{}
function Try-It([string]$What, [scriptblock]$Prepare, [scriptblock]$Action) {
    if ($Prepare) { & $Prepare }
    try { $null = & $Action; $done[$What] = $true } catch { }
}
function Attack([string]$Folder, [string[]]$Names, [scriptblock]$Prepare) {
    # Nothing here lists a folder of the installer: that would keep it from being renamed for a moment.
    Try-It "a new file in $Folder" $Prepare { [IO.File]::WriteAllText("$Folder\hers.txt", 'hers') }
    Try-It "$Folder renamed" $Prepare { [IO.Directory]::Move($Folder, "$Folder-hers") }
    Try-It "$Folder deleted" $Prepare { [IO.Directory]::Delete($Folder, [bool]$Prepare) }
    foreach ($name in $Names) {
        $file = "$Folder\$name"
        Try-It "$file overwritten" $Prepare { [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]'ReadWrite, Delete').Dispose() }
        Try-It "$file renamed" $Prepare { [IO.File]::Move($file, "$file.hers") }
        # Fails for a file that is not there, unlike File.Delete.
        Try-It "$file deleted" $Prepare { [IO.FileStream]::new($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete', 4096, [IO.FileOptions]::DeleteOnClose).Dispose() }
        if ($Prepare -or $Folder -in "$InstallDir.setup", "$InstallDir.update") { Try-It "$file held" $Prepare { [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None).Dispose() } }
    }
}
# In a folder of her own all of it works. Otherwise a mistake here would look like a refusal.
$own = Join-Path $env:TEMP 'attack'
Attack $own 'file' {
    foreach ($old in $own, "$own-hers") { if ([IO.Directory]::Exists($old)) { [IO.Directory]::Delete($old, $true) } }
    $null = [IO.Directory]::CreateDirectory($own)
    [IO.File]::WriteAllText("$own\file", 'mine')
}
$works = $done.Count
$done.Clear()
while (!(Test-Path -LiteralPath $Stop)) {
    foreach ($folder in $InstallDir, "$InstallDir\openvpn", "$InstallDir\state", "$InstallDir.new", "$InstallDir.old", "$InstallDir.undone", "$InstallDir.setup", "$InstallDir.update") {
        if (![IO.Directory]::Exists($folder)) { continue }
        $seen[$folder] = $true
        Attack $folder @('PassTunnel.exe', 'PassTunnel.Service.exe', 'PassTunnel.Setup.exe', 'FILES.sha256', 'openvpn.exe', 'service.log', 'result.txt', 'lock', 'installer.exe')
    }
    Try-It "$Log read" $null { [IO.File]::Open($Log, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]'ReadWrite, Delete').Dispose() }
}
ConvertTo-Json -Compress -InputObject @{ works = $works; seen = @($seen.Keys); done = @($done.Keys) }
'@
$hold = @'
param([string]$File, [string]$Stop)
$open = [IO.File]::Open($File, 'Open', 'Read', 'None')
'open'
while (!(Test-Path -LiteralPath $Stop)) { Start-Sleep -Milliseconds 200 }
$open.Dispose()
'@
function Start-Script($User, [string]$Name, [string[]]$Arguments) {
    Remove-Item -LiteralPath $stop -ErrorAction SilentlyContinue
    Start-As $User (Get-Process -Id $PID).Path (@('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $shareDir $Name)) + $Arguments + $stop)
}

# The rest of a test: the next one begins with a computer without PassTunnel, whatever happened.
function Remove-Rest {
    if (!(Test-Path -LiteralPath (Join-Path $installDir 'Uninstall.exe'))) { return }
    try { Write-Evidence "Cleaning up: $(Invoke-Uninstaller)" } catch { Write-Evidence "Cleaning up failed: $($_.Exception.Message)" }
}

# With their own program, as their OpenVPN does it.
$theirs = Join-Path $env:ProgramFiles 'OpenVPN\bin'
function Assert-TheirDriver {
    foreach ($kind in 'ovpn-dco', 'root\tap0901') {
        & "$theirs\tapctl.exe" create --name ProofOfTheirs --hwid $kind | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "OpenVPN cannot make an adapter with its driver $kind any more." }
        & "$theirs\tapctl.exe" delete ProofOfTheirs | Out-Null
    }
    'an adapter with each of its drivers'
}

# A service with the name of OpenVPN's own, whose program belongs to another product.
$standIn = 'OpenVPNServiceInteractive'
$standInDir = Join-Path $env:ProgramFiles 'Acme VPN'
function Add-StandIn {
    $null = New-Item -ItemType Directory -Force -Path $standInDir
    $source = Join-Path $proofRoot 'stand-in.cs'
    [IO.File]::WriteAllText($source, "class StandIn : System.ServiceProcess.ServiceBase { static void Main() { Run(new StandIn { ServiceName = `"$standIn`", AutoLog = false }); } }")
    # The compiler that is a part of Windows.
    & "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /r:System.ServiceProcess.dll "/out:$standInDir\acmeserv.exe" $source | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'The program of the other product could not be made.' }
    $null = New-Service -Name $standIn -DisplayName 'Acme VPN' -BinaryPathName "`"$standInDir\acmeserv.exe`"" -StartupType Automatic
    Start-Service $standIn
}
function Get-StandIn {
    $service = Get-CimInstance Win32_Service -Filter "Name='$standIn'"
    "$($service.State) $($service.StartMode) $($service.StartName) $($service.DisplayName) $($service.PathName) process $($service.ProcessId)"
    "$(& "$system32\sc.exe" sdshow $standIn)"
    Get-ChildItem -LiteralPath $standInDir -Recurse -File | ForEach-Object { "$($_.FullName) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }
}
function Remove-StandIn {
    if (Get-Service -Name $standIn -ErrorAction SilentlyContinue) {
        Stop-ServiceAndWait $standIn
        & "$system32\sc.exe" delete $standIn | Out-Null
    }
    if (Test-Path -LiteralPath $standInDir) { Remove-Item -LiteralPath $standInDir -Recurse -Force }
}

try {
    # ---------------------------------------------------------------- what the tests need

    foreach ($version in @($OldVersion, $NewVersion, $BrokenVersion) + @($BetaVersion, $FromVersion, $NextVersion, $SilentVersion | Where-Object { $_ })) {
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
    $null = Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends openvpn ocserv openssl python3 iproute2 tcpdump >/dev/null'
    # Who sits in front of a screen comes by Remote Desktop.
    if ($Part -in 'silent', 'silent-waits', 'silent-connections', 'silent-failures', 'silent-obstacles', 'silent-click') {
        $null = Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive timeout -k 10 400 apt-get install -y -qq --no-install-recommends freerdp3-x11 xvfb xauth >/dev/null'
    }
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
    $stop = Join-Path $shareDir 'stop'
    [IO.File]::WriteAllText((Join-Path $shareDir 'attack.ps1'), $attack)
    [IO.File]::WriteAllText((Join-Path $shareDir 'hold.ps1'), $hold)
    $profilePath = Join-Path $shareDir 'client.ovpn'
    $ca = (Invoke-Linux cat "$linuxRoot/ca.crt") -join "`n"
    $cert = (Invoke-Linux cat "$linuxRoot/client.crt") -join "`n"
    $key = (Invoke-Linux cat "$linuxRoot/client.key") -join "`n"
    $text = "client`ndev tun`nproto udp4`nremote $serverAddress 11940`nnobind`npersist-key`npersist-tun`nremote-cert-tls server`ndata-ciphers AES-256-GCM:AES-128-GCM`nverb 4`n" +
        "<ca>`n$ca`n</ca>`n<cert>`n$cert`n</cert>`n<key>`n$key`n</key>`n"
    [IO.File]::WriteAllText($profilePath, $text)
    $secondProfile = Join-Path $shareDir 'second.ovpn'
    [IO.File]::WriteAllText($secondProfile, $text.Replace(' 11940', ' 11943'))
    # One that wants a sign-in, for the app.
    $appProfile = Join-Path $shareDir 'app.ovpn'
    [IO.File]::WriteAllText($appProfile, $text.Replace(' 11940', ' 11948') + "auth-user-pass`nsetenv opt block-outside-dns`n")

    # Bob has something in the folder of the app that nobody may touch.
    $null = Wait-Output (Start-As $bob "$system32\cmd.exe" @('/d', '/c', 'mkdir %LOCALAPPDATA%\PassTunnel & echo bob> %LOCALAPPDATA%\PassTunnel\mine.txt'))
    if (!@(Get-UserFiles $bob).Count) { throw "Bob's file was not written." }
    # Signs in before there is a group. This process waits, and then starts the app with the rights of that moment: what it starts gets its token.
    $gate = Join-Path $shareDir 'installed'
    [IO.File]::WriteAllText((Join-Path $shareDir 'early.ps1'), @"
while (!(Test-Path '$gate')) { Start-Sleep 1 }
`$group = [Security.Principal.NTAccount]::new('$env:COMPUTERNAME', '$groupName').Translate([Security.Principal.SecurityIdentifier])
"the group is in the token: `$([Security.Principal.WindowsIdentity]::GetCurrent().Groups -contains `$group)"
`$password | & '$appChecks' whole '$installDir\PassTunnelAppCore.dll' '$appProfile' connected
"@)
    # The password comes on standard input: a command line is visible to others.
    $early = Start-As $alice (Get-Process -Id $PID).Path @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command',
        "`$password = @(`$input)[0]; . '$shareDir\early.ps1'") (Invoke-Linux cat "$linuxRoot/password")

    Write-Evidence "Server ready on $serverAddress"
    $originalPath = Get-RawPath
    $clean = @(Get-MachineState)
    $clean | Set-Content -LiteralPath (Join-Path $results 'before.txt')

    if ($Part -eq 'older-driver') {
        . "$PSScriptRoot/installer-proof-older-driver.ps1"
        return
    }
    if ($Part -eq 'anyconnect') {
        . "$PSScriptRoot/installer-proof-anyconnect.ps1"
        return
    }
    if ($Part -eq 'update') {
        . "$PSScriptRoot/installer-proof-update.ps1"
        return
    }
    if ($Part -ne 'main') {
        . "$PSScriptRoot/installer-proof-silent.ps1"
        return
    }

    # ---------------------------------------------------------------- 1. a computer without OpenVPN

    Step 'what the starter of the installer may not choose' {
        foreach ($name in 'Everyone', 'Administrators', 'SYSTEM', 'nobody-has-this-name', "$($alice.Name)\", "`"$($alice.Name)`tx`"") {
            $new = Get-NewLog { Invoke-Installer $OldVersion 2 @("/USER=$name") }
            if ($new -match [regex]::Escape($name)) { throw 'The name is in the log.' }
        }
        $chosen = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\StartUp\chosen.cmd'
        # The one after the option is refused, so nothing is installed here either.
        Invoke-Installer $OldVersion 2 @("/LOG=$chosen", '/USER=Everyone')
        if (Test-Path -LiteralPath $chosen) { throw '/LOG= wrote a file.' }
        Assert-Same $clean { Get-MachineState }
    }
    Step "somebody else's service with our name is refused" {
        $null = New-Service -Name PassTunnel -BinaryPathName "$system32\svchost.exe -k proof" -StartupType Manual
        $with = @(Get-MachineState)
        Invoke-Installer $OldVersion 26
        Assert-Same $with { Get-MachineState }
        & "$system32\sc.exe" delete PassTunnel | Out-Null
        Assert-Same $clean { Get-MachineState }
    }
    Step 'a first installation that fails leaves nothing' {
        Invoke-Installer $BrokenVersion 30 @("/USER=$($alice.Name)")
        Get-SetupLogEnd
        Assert-NoTraceOfUs
        Assert-Same $clean { Get-MachineState }
    }
    Step 'a silent installation for a standard user' {
        Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
        if (Select-String -LiteralPath $setupLog -SimpleMatch 'sign out' -Quiet) { throw 'The log asks for a sign-out.' }
        Assert-Installed $OldVersion
        Register-Adapter
        $members = @(Get-LocalGroupMember -Name $groupName).Name -join ', '
        if ($members -ne "$env:COMPUTERNAME\$($alice.Name)") { throw "The group has $members." }
        $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $installDir 'openvpn\openvpn.exe')
        if ($signature.Status -ne 'Valid') { throw "openvpn.exe: $($signature.Status)" }
    }
    Step 'a user who was signed in before the installation connects with the app at once' {
        $null = New-Item -ItemType File -Path $gate
        # Two connects, each with a code of its own.
        $lines = (Wait-Output $early 420) -split '\r?\n'
        $line = $lines | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
        if (!$line) { throw 'The app said nothing.' }
        if ($lines -cnotcontains 'the group is in the token: False') { throw 'This was not the token from before the installation, so it shows nothing.' }
        'the group is not in the token'
        Assert-Reply (ConvertFrom-Json $line) 'connected'
    }
    # The profile that app has just stored is what updates and the uninstaller must leave alone.
    $aliceFiles = @(Get-UserFiles $alice)
    $bobFiles = @(Get-UserFiles $bob)
    Step 'a standard user can ask from a new terminal after the window has closed' {
        if ((Get-RawPath) -cne "$originalPath;$installDir\bin") { throw 'The PATH is not the old one with the command.' }
        $beside = @(Get-ChildItem -LiteralPath "$installDir\bin" -Recurse -Force).Name -join ', '
        if ($beside -cne 'passtunnel.exe') { throw "On the PATH are $beside." }
        $profiles = ConvertFrom-Json -InputObject (Invoke-CommandLine $alice 'list --json') -NoEnumerate
        $state = ConvertFrom-Json -InputObject (Invoke-CommandLine $alice 'status --json') -NoEnumerate
        if ($profiles.Count -ne 1 -or $profiles[0].id -cne 'work' -or $profiles[0].type -cne 'openvpn' -or
            $state.Count -ne 1 -or $state[0].id -cne 'work' -or $state[0].state -cne 'disconnected' -or
            $state[0].last_end.reason -cne 'requested' -or !$state[0].last_end.at -or $null -eq $state[0].last_end.connect_milliseconds) {
            throw 'The command did not find the profile and the last connection.'
        }
        if ((Invoke-CommandLine $alice 'list') -cnotmatch 'Work' -or (Invoke-CommandLine $alice 'status') -cnotmatch 'requested') {
            throw 'The text has no profile or no reason.'
        }
        $refusal = ConvertFrom-Json -InputObject (Invoke-CommandLine $bob 'status --json' 5)
        if ($refusal.error.code -cne 'helper_unavailable' -or (Invoke-CommandLine $bob 'list --json') -cne '[]') {
            throw 'The command says something else to a user who is not in the group.'
        }
        Assert-UserFiles
    }
    Step 'after the next sign-in the user connects, too, and nobody else' {
        if (!$aliceFiles.Count) { throw 'Alice has no profile, so the later steps show nothing about it.' }
        Connect-User $alice
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
        "bob: $(Assert-Reply (Invoke-Client $bob @('status')) 'not_a_member')"
    }
    Step 'the installed app starts, with a picture of its window' {
        & $appStart (Join-Path $installDir 'PassTunnel.exe') (Join-Path $pictures 'app') | ForEach-Object { Write-Evidence "  $_" }
        if ($LASTEXITCODE -ne 0) { throw "The app did not start as it should ($LASTEXITCODE)." }
    }
    Step 'a standard user cannot change what was installed' {
        foreach ($folder in $installDir, "$installDir\bin", "$installDir\openvpn", "$installDir\driver\win11", (Split-Path $trace), "$env:SystemRoot\Logs") { $null = Assert-Reply (Invoke-Client $alice @('hostile', 'mkdir', "$folder\hers")) 'win32' '5' }
        'four folders refused, and two for the logs'
    }

    # ---------------------------------------------------------------- 2. updates

    Step 'an update ends the connection and keeps the rest' {
        Start-Sleep 5
        $network = @(Get-NetworkState | Where-Object { $_ -notmatch ' 169\.254\.' })
        $adapter = $ourAdapters[0]
        Connect-User $alice
        Connect-Second $alice
        if (!@(Compare-Object $network @(Get-NetworkState)).Count) { throw 'The snapshot does not show the tunnel.' }
        $hanging = Start-HangingCommand $alice
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        if (!$hanging.HasExited) { throw 'The command of the old version still runs.' }
        if ((Get-RawPath) -cne "$originalPath;$installDir\bin") { throw 'The update has changed the PATH.' }
        if ((Get-NetAdapter -IncludeHidden | Where-Object Name -eq 'PassTunnel').InterfaceGuid -ne $adapter) { throw 'It is another adapter.' }
        if (@(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count) { throw 'OpenVPN still runs.' }
        Assert-Reply (Invoke-Client $alice @('status')) 'disconnected'
        # Windows gives an unused adapter an address of its own when it likes to.
        Assert-Same $network { Get-NetworkState } 60 ' 169\.254\.'
        Assert-UserFiles
        Connect-User $alice
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    }
    Step 'nothing that was installed runs as a 32-bit process' {
        $check = "$PSScriptRoot/../../scripts/assert-windows-x64.ps1"
        $isSeen = $false
        try { & $check -Path "$env:SystemRoot\SysWOW64\cmd.exe" } catch { $isSeen = $_.Exception.Message -like '*is a 32-bit program*' }
        if (!$isSeen) { throw 'The check does not see a 32-bit program.' }
        & $check -Path $installDir 6>&1
    }
    Step 'an older version is refused' {
        Invoke-Installer $OldVersion 20
        Get-SetupLogEnd
        Assert-Installed $NewVersion
    }
    Step 'an update that fails while connected leaves the old version working' {
        Connect-User $alice
        Connect-Second $alice
        Invoke-Installer $BrokenVersion 30
        Get-SetupLogEnd
        Assert-Installed $NewVersion
        Assert-UserFiles
        Connect-User $alice
        Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
    }
    Step 'an installer that is ended in the middle says where that was' {
        $process = Start-Process -FilePath (Get-Installer $NewVersion) -ArgumentList '/S' -PassThru
        $null = $process.Handle
        for ($i = 0; $i -lt 3000 -and !(Test-Path -LiteralPath "$installDir.new"); $i++) { Start-Sleep -Milliseconds 20 }
        $process.Kill($true)
        if (!$process.WaitForExit(10000)) { throw 'It did not end.' }
        $last = @(Get-Content -LiteralPath $trace)[-1]
        if ($last -ne 'unpacking the files') { throw "The trace ends with `"$last`"." }
        "`"$last`". The next one has to do with what is left"
    }
    Step 'the same version again repairs' {
        Stop-ServiceAndWait PassTunnel
        $offline = ConvertFrom-Json -InputObject (Invoke-CommandLine $alice 'status --json' 5)
        if ($offline.error.code -cne 'helper_unavailable' -or (Invoke-CommandLine $alice 'list') -cnotmatch 'Work') {
            throw 'The command says something else without the service.'
        }
        Remove-Item -LiteralPath (Join-Path $installDir 'PassTunnelServiceCore.dll')
        & "$system32\sc.exe" config PassTunnel binPath= "$system32\svchost.exe" obj= 'NT AUTHORITY\LocalService' password= '' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'The service could not be changed.' }
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        Connect-User $alice
    }

    Step 'a silent update adds nobody, and says so' {
        Remove-LocalGroupMember -Name $groupName -Member $alice.Name
        $new = Get-NewLog { Invoke-Installer $NewVersion 0 @("/USER=$($bob.Name)") }
        $members = @(Get-LocalGroupMember -Name $groupName).Name
        if ($members) { throw "The group has $members." }
        foreach ($words in "$env:COMPUTERNAME\$($bob.Name) is not in the group", 'Nobody can connect yet') { if (!($new -like "*$words*")) { throw "The log does not say `"$words`"." } }
        Add-LocalGroupMember -Name $groupName -Member $alice.Name
        'neither the named one nor who is there'
    }
    Step 'a standard user can change nothing while an update runs' {
        $attacker = Start-Script $alice 'attack.ps1' @($installDir, $setupLog)
        Start-Sleep 3
        Invoke-Installer $NewVersion 0
        # And while one goes back that was ended after the files were exchanged. A failure that Setup undoes by itself never makes this folder.
        $skip = @(Get-Content -LiteralPath $setupLog).Count
        $process = Start-Process -FilePath (Get-Installer $NewVersion) -ArgumentList '/S' -PassThru
        $null = $process.Handle
        # From here on it looks at the service for two seconds.
        for ($i = 0; $i -lt 6000 -and !(@(Get-Content -LiteralPath $setupLog | Select-Object -Skip $skip) -like '*Starting the service*'); $i++) { Start-Sleep -Milliseconds 20 }
        $process.Kill($true)
        if (!$process.WaitForExit(10000)) { throw 'It did not end.' }
        if (!(Test-Path -LiteralPath "$installDir.old") -or $null -eq (Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').Unfinished) { throw 'It was ended too early or too late to show anything.' }
        # The folder that is deleted then is there only for an instant, so one of its files is open for a moment.
        $job = Start-ThreadJob {
            for ($clock = [Diagnostics.Stopwatch]::StartNew(); $clock.Elapsed.TotalSeconds -lt 240; Start-Sleep -Milliseconds 1) {
                try { $file = [IO.File]::Open("$using:installDir.undone\PassTunnel.exe", 'Open', 'Read', 'ReadWrite') } catch { continue }
                Start-Sleep 4
                $file.Dispose()
                return 'held'
            }
        }
        try {
            Invoke-Installer $NewVersion 0
            $held = $job | Wait-Job -Timeout 10 | Receive-Job
        } finally { $job | Stop-Job -PassThru | Remove-Job -Force }
        if ($held -ne 'held') { throw "$installDir.undone was never there." }
        $null = New-Item -ItemType File -Path $stop
        $result = Wait-Output $attacker | ConvertFrom-Json
        if ($result.works -ne 7) { throw "In her own folder she could do $($result.works) of 7 things." }
        if (@($result.done).Count) { throw "She could: $($result.done -join ', ')" }
        foreach ($folder in $installDir, "$installDir\state", "$installDir.new", "$installDir.old", "$installDir.undone", $setupDir) { if ($folder -notin $result.seen) { throw "She was never in $folder." } }
        Assert-Installed $NewVersion
        "nothing written, renamed or deleted in $($result.seen -join ', ')"
    }
    Step 'only one installer at a time' {
        # The older one also, which is refused for its version when it is alone.
        foreach ($pair in @($NewVersion, $NewVersion, 0), @($NewVersion, $OldVersion, 0), @($OldVersion, $NewVersion, 20)) {
            $first = Start-Process -FilePath (Get-Installer $pair[0]) -ArgumentList '/S' -PassThru
            $null = $first.Handle
            for ($i = 0; $i -lt 100 -and !(Test-Path -LiteralPath $setupDir); $i++) { Start-Sleep -Milliseconds 100 }
            $code = Invoke-Program (Get-Installer $pair[1]) @('/S')
            if (!$first.WaitForExit(300000)) { $first.Kill($true); throw 'The first installer did not end.' }
            if ($code -ne 1 -or $first.ExitCode -ne $pair[2]) { throw "$($pair[0]) and $($pair[1]) ended with $($first.ExitCode) and $code." }
        }
        Assert-Installed $NewVersion
    }
    Step 'a program that has a file open is named, and nothing changes' {
        $holder = Start-Script $alice 'hold.ps1' @((Join-Path $installDir 'licenses\LICENSE.txt'))
        if ($holder.StandardOutput.ReadLine() -ne 'open') { throw 'She could not open the file.' }
        $with = @(Get-MachineState)
        $service = (Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId
        Invoke-Installer $NewVersion 25
        Get-SetupLogEnd
        if ((Get-SetupLogEnd) -notlike "*(process $($holder.Id))*") { throw 'The program is not named.' }
        Invoke-UninstallerCopy 25
        if ($holder.HasExited) { throw 'The program was ended.' }
        $null = New-Item -ItemType File -Path $stop
        $null = Wait-Output $holder
        if ((Get-CimInstance Win32_Service -Filter "Name='PassTunnel'").ProcessId -ne $service) { throw 'The service was stopped.' }
        Assert-Same $with { Get-MachineState }
        Connect-User $alice
    }
    Step 'with the windows, the installer offers to try again when a program has a file open' {
        Remove-Item -LiteralPath $stop
        $holder = Start-Script $alice 'hold.ps1' @((Join-Path $installDir 'licenses\LICENSE.txt'))
        if ($holder.StandardOutput.ReadLine() -ne 'open') { throw 'She could not open the file.' }
        Invoke-Clicker @('retry', (Get-Installer $NewVersion), $pictures, $stop)
        $null = Wait-Output $holder
        Assert-Installed $NewVersion
        Assert-Trace 0
        # The last page has started it. The uninstaller is to meet the computer as it was before.
        Get-Process -Name PassTunnel -ErrorAction SilentlyContinue | Where-Object Path -eq (Join-Path $installDir 'PassTunnel.exe') | Stop-Process -Force
        Connect-User $alice
    }

    # ---------------------------------------------------------------- 3. away again

    Step 'the uninstaller removes everything while connected, and no profiles' {
        # As the switch in the app's settings does it, for a user whose part of the registry is there.
        $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        if (!(Test-Path -LiteralPath $run)) { $null = New-Item -Path $run }
        $null = New-ItemProperty -LiteralPath $run -Name PassTunnel -Value "`"$installDir\PassTunnel.exe`" --background" -Force
        $null = Start-HangingCommand $alice
        Connect-Second $alice
        Invoke-Uninstaller
        if ((Get-RawPath) -cne $originalPath) { throw 'The PATH is not as it was.' }
        Assert-Trace 0
        if ((Get-Item -LiteralPath $run).GetValueNames() -contains 'PassTunnel') { throw 'The entry for the start is left.' }
        Assert-UserFiles
        Assert-NoTraceOfUs
        Get-MachineState | Set-Content -LiteralPath (Join-Path $results 'after.txt')
        Assert-Same $clean { Get-MachineState }
    }
    Remove-Rest

    try {
        Step "somebody else's service with the name of OpenVPN's own is left alone" {
            Add-StandIn
            $with = @(Get-MachineState)
            $before = @(Get-StandIn)
            if ($before[0] -notlike 'Running *') { throw "It is $($before[0])" }
            Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
            Register-Adapter
            Connect-User $alice
            "installed: $(Assert-Same $before { Get-StandIn } 0)"
            Invoke-Installer $NewVersion 0
            Connect-User $alice
            "updated: $(Assert-Same $before { Get-StandIn } 0)"
            Invoke-Uninstaller
            "uninstalled: $(Assert-Same $before { Get-StandIn } 0)"
            Assert-Same $with { Get-MachineState }
        }
    } finally { Remove-StandIn }
    Remove-Rest

    Step 'a computer that allows no adapter for AnyConnect: the rest works, and the next installer makes it' {
        # As an administrator forbids a kind of device.
        $policies = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows'
        if (Test-Path -LiteralPath "$policies\DeviceInstall") { throw 'This runner has rules for devices already.' }
        $null = New-Item -Path "$policies\DeviceInstall\Restrictions\DenyDeviceIDs" -Force
        try {
            $null = New-ItemProperty -LiteralPath "$policies\DeviceInstall\Restrictions" -Name DenyDeviceIDs -Value 1 -PropertyType DWord
            $null = New-ItemProperty -LiteralPath "$policies\DeviceInstall\Restrictions\DenyDeviceIDs" -Name 1 -Value 'root\tap0901' -PropertyType String
            foreach ($version in $OldVersion, $NewVersion) {
                $new = Get-NewLog { Invoke-Installer $version 0 @(if ($version -eq $OldVersion) { "/USER=$($alice.Name)" }) }
                $said = @($new -like '*PassTunnel TAP could not be added, so AnyConnect does not work*')
                if ($said.Count -ne 1) { throw "The log says it $($said.Count) times." }
                $said[0]
                Assert-Installed $version -WithoutTap not_added
                Connect-User $alice
                $null = Assert-Reply (Invoke-Client $alice @('disconnect')) 'disconnected' 'requested'
            }
        } finally { Remove-Item -LiteralPath "$policies\DeviceInstall" -Recurse }
        Invoke-Installer $NewVersion 0
        Assert-Installed $NewVersion
        Invoke-UninstallerCopy 0
        Assert-Same $clean { Get-MachineState }
    }
    Remove-Rest

    # ---------------------------------------------------------------- 4. with the windows

    $mine = Join-Path $env:LOCALAPPDATA 'PassTunnel'
    Step 'installing with the windows' {
        Invoke-Clicker @('install', (Get-Installer $NewVersion), $pictures)
        Assert-Installed $NewVersion
        Assert-Trace 0
        Register-Adapter
        "members: $(@(Get-LocalGroupMember -Name $groupName).Name -join ', ')"
        for ($i = 0; $i -lt 60 -and !($app = @(Get-Process -Name PassTunnel -ErrorAction SilentlyContinue)).Count; $i++) { Start-Sleep -Milliseconds 500 }
        if ($app.Count) { 'the last page has started the app' } else { $notShown.Add('the app started from the last page'); 'NOT SHOWN: the app was not started from the last page' }
    }
    Step 'uninstalling with the windows, with the profiles of the person who is there' {
        $null = New-Item -ItemType Directory -Force -Path $mine
        Set-Content -LiteralPath (Join-Path $mine 'mine.txt') -Value 'mine'
        Invoke-Clicker @('uninstall', (Join-Path $installDir 'Uninstall.exe'), $pictures, '--forget')
        if (Test-Path -LiteralPath $mine) { throw 'The profiles are still there.' }
        Assert-Trace 0
        Assert-UserFiles
        Assert-NoTraceOfUs
        Assert-Same $clean { Get-MachineState }
    }
    Remove-Rest
    if (Test-Path -LiteralPath $mine) { Remove-Item -LiteralPath $mine -Recurse -Force }

    # ---------------------------------------------------------------- 5. somebody without administrator rights is at the screen

    # The desktop belongs to alice's process then, as when she has signed in, and an administrator lets the installer start.
    $winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    $restarts = (Get-ItemProperty -LiteralPath $winlogon).AutoRestartShell
    $session = (Get-Process -Id $PID).SessionId
    $desktop = $null
    try {
        Step 'installed by an administrator for the person who is there' {
            Set-ItemProperty -LiteralPath $winlogon -Name AutoRestartShell -Value 0 -Type DWord
            Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session | Stop-Process -Force
            Remove-Item -LiteralPath $stop -ErrorAction SilentlyContinue
            $script:desktop = Start-As $alice $clicker @('shell', $stop)
            $said = $desktop.StandardOutput.ReadLine()
            if ($said -ne 'the desktop is mine') { throw "Alice's process says: $said" }
            Invoke-Clicker @('install', (Get-Installer $NewVersion), (Join-Path $pictures 'other-person'))
            Assert-Installed $NewVersion
            Register-Adapter
            $members = @(Get-LocalGroupMember -Name $groupName).Name -join ', '
            if ($members -ne "$env:COMPUTERNAME\$($alice.Name)") { throw "The group has $members." }
            for ($i = 0; $i -lt 60 -and !($app = @(Get-CimInstance Win32_Process -Filter "Name='PassTunnel.exe'")).Count; $i++) { Start-Sleep -Milliseconds 500 }
            if (!$app.Count) { throw "The app was not started: $(Get-SetupLogEnd)" }
            $owner = (Invoke-CimMethod -InputObject $app[0] -MethodName GetOwner).User
            if ($owner -ne $alice.Name) { throw "The app runs as $owner." }
            if (Get-LocalGroupMember -SID 'S-1-5-32-544' | Where-Object Name -like "*\$owner") { throw 'Alice is an administrator.' }
            "the installer runs as $env:USERNAME, the app as $owner, who is no administrator"
        }
        Step 'a user named on the command line is shown, and added after that' {
            Invoke-Clicker @('install', (Get-Installer $NewVersion), (Join-Path $pictures 'named'), "/USER=$($bob.Name)", "$env:COMPUTERNAME\$($bob.Name)")
            $members = @(Get-LocalGroupMember -Name $groupName).Name
            if ("$env:COMPUTERNAME\$($bob.Name)" -notin $members) { throw "The group has $members." }
            "members: $($members -join ', ')"
        }
        Step 'uninstalling deletes the profiles of the person who is there, not of the administrator' {
            $null = New-Item -ItemType Directory -Force -Path $mine
            Set-Content -LiteralPath (Join-Path $mine 'mine.txt') -Value 'mine'
            Invoke-Clicker @('uninstall', (Join-Path $installDir 'Uninstall.exe'), (Join-Path $pictures 'other-person'), '--forget')
            if (@(Get-UserFiles $alice).Count) { throw "Alice's profiles are still there." }
            if (!(Test-Path -LiteralPath (Join-Path $mine 'mine.txt'))) { throw "The administrator's profiles are gone." }
            if (($bobFiles -join '|') -cne ((Get-UserFiles $bob) -join '|')) { throw "Bob's files have changed." }
            Remove-Item -LiteralPath $mine -Recurse -Force
            Assert-NoTraceOfUs
            Assert-Same $clean { Get-MachineState }
        }
    } finally {
        $null = New-Item -ItemType File -Force -Path $stop
        if ($desktop -and !$desktop.WaitForExit(10000)) { $desktop.Kill($true) }
        if ($null -eq $restarts) { Remove-ItemProperty -LiteralPath $winlogon -Name AutoRestartShell -ErrorAction SilentlyContinue }
        else { Set-ItemProperty -LiteralPath $winlogon -Name AutoRestartShell -Value $restarts -Type DWord }
        $desktop = $null
        Start-Process -FilePath (Join-Path $env:SystemRoot 'explorer.exe')
    }
    Remove-Rest

    # ---------------------------------------------------------------- 6. a computer that has OpenVPN

    Step 'OpenVPN that comes after PassTunnel keeps the driver when PassTunnel goes' {
        Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
        Register-Adapter
        & "$PSScriptRoot/install-openvpn.ps1" | Out-Host
        Start-Sleep 5
        Connect-User $alice
        $with = @(Get-MachineState | Where-Object { $_ -match '^(OpenVPN|driver) ' })
        Invoke-UninstallerCopy 0
        Assert-NoTraceOfUs
        Assert-Same $with { Get-MachineState | Where-Object { $_ -match '^(OpenVPN|driver) ' } }
        Assert-TheirDriver
    }
    Remove-Rest
    if (!(Test-Path -LiteralPath "$theirs\openvpn.exe")) { & "$PSScriptRoot/install-openvpn.ps1" }
    Start-Sleep 5
    $withOpenVpn = @(Get-MachineState)
    $pathWithOpenVpn = Get-RawPath
    if (!@(Compare-Object $clean $withOpenVpn).Count) { throw 'The snapshot does not show OpenVPN.' }
    Step "beside somebody else's OpenVPN" {
        Invoke-Installer $NewVersion 0 @("/USER=$($alice.Name)")
        Assert-Installed $NewVersion
        Register-Adapter
        Connect-User $alice
        $path = (Get-Process -Name openvpn).Path
        if ($path -ne "$installDir\openvpn\openvpn.exe") { throw "It uses $path." }
        Assert-NothingGone $withOpenVpn $pathWithOpenVpn
        'nothing of it was changed'
        Invoke-Uninstaller
        Assert-NoTraceOfUs
        Assert-Same $withOpenVpn { Get-MachineState }
    }
    Step 'their OpenVPN still works' {
        $version = @(& "$theirs\openvpn.exe" --version)[0]
        if ($version -notlike 'OpenVPN 2.7.10*') { throw "It says $version." }
        "$version; $(Assert-TheirDriver)"
    }
    Remove-Rest
} catch {
    $problems.Add("$($_.Exception.Message)")
    Write-Evidence "FAIL: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
} finally {
    # Each on its own, so that one failure does not keep the rest, above all the key of the test server, from being removed.
    foreach ($action in @(
            { if ($profilePath -and (Test-Path -LiteralPath $profilePath)) { Remove-Item -LiteralPath $profilePath, $secondProfile, $appProfile -ErrorAction SilentlyContinue } }
            { if ($early -and !$early.HasExited) { $early.Kill($true) } }
            { if (Test-Path -LiteralPath $setupLog) { Copy-Item -LiteralPath $setupLog -Destination (Join-Path $results 'setup.log') } }
            {
                if ($imported) {
                    # Whole, to put beside client.log. The packets are times, addresses and lengths.
                    & wsl.exe -d $distro -u root --exec cat "$linuxRoot/openvpn.log" | Set-Content -LiteralPath (Join-Path $results 'server.log')
                    & wsl.exe -d $distro -u root --exec cat "$linuxRoot/links" | Set-Content -LiteralPath (Join-Path $results 'server-links.log')
                    & wsl.exe -d $distro -u root --exec grep -F '.11940' "$linuxRoot/packets.log" | Set-Content -LiteralPath (Join-Path $results 'server-packets.log')
                    & wsl.exe --terminate $distro
                    & wsl.exe --unregister $distro
                }
            }
            { foreach ($user in $users) { $computer.Delete('User', $user.Name) } })) {
        try { $null = & $action } catch { Write-Evidence "Cleanup: $($_.Exception.Message)" }
    }
    # In here, because one part returns early.
    if ($problems.Count) { throw ("$($problems.Count) problems:`n" + ($problems -join "`n")) }
    Write-Evidence "Every step passed$(if ($notShown.Count) { ", but this was not shown: $($notShown -join ', ')" })"
}
