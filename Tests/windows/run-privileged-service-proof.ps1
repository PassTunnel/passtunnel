# Proves the privileged service in windows/PassTunnel.Service (docs/WINDOWS_PRIVILEGED_SERVICE.md) on a disposable Windows
# runner, with the clients in privileged-service/. Called by run-openvpn-proof.ps1, whose Write-Evidence, Get-NetworkSnapshot,
# Invoke-Linux, $linuxRoot and $proofRoot it uses. No password or code is ever written to the evidence.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$ProfilePath,
    [Parameter(Mandatory)] [string]$Token,
    # PassTunnelServiceCore.dll with the Swift runtime linked in.
    [Parameter(Mandatory)] [string]$Core
)
$ErrorActionPreference = 'Stop'

$serviceName = 'PassTunnel'
$groupName = 'PassTunnel Users'
$adapterName = 'PassTunnel'
$pipeName = 'ProtectedPrefix\Administrators\PassTunnel'
$controlPipe = 'ProtectedPrefix\Administrators\PassTunnelControl'
$installDir = Join-Path $env:ProgramFiles 'PassTunnel'
$toolDir = Join-Path $env:ProgramFiles 'PassTunnelProofTools'
$stateDir = Join-Path $installDir 'state'
$serviceExe = Join-Path $installDir 'PassTunnel.Service.exe'
$installedCore = Join-Path $installDir 'PassTunnelServiceCore.dll'
$exe = Join-Path $toolDir 'PassTunnel.Service.Tests.exe'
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

# What the service and OpenVPN said last, so that the evidence alone explains a failure.
function Write-LogTail {
    foreach ($name in 'service.log', 'openvpn.log') {
        $path = Join-Path $stateDir $name
        if (!(Test-Path -LiteralPath $path)) { Write-Evidence "  no $name"; continue }
        try { Get-Content -LiteralPath $path -Tail 15 | ForEach-Object { Write-Evidence "  ${name}: $_" } }
        catch { Write-Evidence "  ${name}: $($_.Exception.Message)" }
    }
}

function Step([string]$Title, [scriptblock]$Body) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        $detail = (& $Body) -join '; '
        Write-Evidence "service PASS ${Title}: $detail ($($clock.Elapsed.TotalSeconds.ToString('0.0'))s)"
    } catch {
        $problems.Add("${Title}: $($_.Exception.Message)")
        Write-Evidence "service FAIL ${Title}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
        Write-LogTail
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
function Start-As($User, [string]$File, [string[]]$Arguments, [string]$InputLine) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardInput = [bool]$InputLine
    $info.WorkingDirectory = $toolDir
    if ($User) {
        $info.UserName = $User.Name
        $info.Domain = $env:COMPUTERNAME
        $info.Password = $User.Password
    }
    $process = [Diagnostics.Process]::Start($info)
    if ($InputLine) { $process.StandardInput.WriteLine($InputLine); $process.StandardInput.Close() }
    $process
}

function Wait-Output($Process) {
    $output = $Process.StandardOutput.ReadToEndAsync()
    if (!$Process.WaitForExit(120000)) { $Process.Kill(); throw 'A test client did not end.' }
    $output.Result.Trim()
}

# The reply to one request.
function Invoke-Client($User, [string[]]$Arguments, [string]$InputLine) {
    $text = Wait-Output (Start-As $User $exe $Arguments $InputLine)
    if (!$text) { throw "The client printed nothing for '$Arguments'." }
    $text -split '\r?\n' | Where-Object { $_.StartsWith('{') } | ForEach-Object { ConvertFrom-Json $_ }
}

function Assert-Reply($Reply, [string]$Code, [string]$Detail = '*') {
    if ($Reply.code -cne $Code -or "$($Reply.detail)" -cnotlike $Detail) {
        throw "Expected $Code ($Detail), got $($Reply.code) ($($Reply.detail))."
    }
    "$($Reply.code) $($Reply.detail)".Trim()
}

# One try and no retry: "connected" has to mean that the tunnel carries traffic. 10.79.0 and 10.80.0 are the servers that want a sign-in.
function Assert-Traffic($User, [string]$Network = '10.77.0') {
    $curl = Start-As $User "$system32\curl.exe" @('-q', '--noproxy', '*', '--connect-timeout', '3', '--max-time', '5', '--silent', "http://$Network.1:18080/")
    $body = Wait-Output $curl
    if ($curl.ExitCode -ne 0 -or $body -cne "token=$Token;source=$Network.2") {
        throw "No token through the tunnel at the first try (curl exit $($curl.ExitCode))."
    }
    "token received from $Network.2 at the first try"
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
    @(Get-NetworkSnapshot | Where-Object { $_ -notmatch "^(adapter $adapterIndex |(address|route) $adapterIndex 169\.254\.)" })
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
    $source = Join-Path $stateDir 'openvpn.log'
    if (Test-Path -LiteralPath $source) {
        Add-Content -LiteralPath (Join-Path $proofRoot 'service-openvpn.log') -Value (Get-Content -LiteralPath $source)
    }
    $source = Join-Path $stateDir 'service.log'
    if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $proofRoot 'service.log') -Force }
}

function Connect-Alice {
    $null = Invoke-Client $alice @('disconnect')
    $null = Wait-Clean
    $reply = Invoke-Client $alice @('connect', $validProfile)
    Save-ServiceLogs
    $text = Assert-Reply $reply 'connected' '10.77.0.2/24, *'
    if (@(Get-ServiceOpenVpn).Count -ne 1) { throw 'Expected one openvpn.exe of the service.' }
    # Shows that Wait-Clean would notice what is there now.
    if (!@(Compare-Object $baseline (Get-ComparableState)).Count) { throw 'The snapshot does not show the tunnel.' }
    $text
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
    $unexpected = @($names | Where-Object { $_ -notin 'journal.json', 'openvpn.log', 'service.log' })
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
                        @{ Project = "$PSScriptRoot/privileged-service"; Folder = $toolDir }) {
        & dotnet publish $target.Project -c Release --artifacts-path (Join-Path $proofRoot 'service-build') -o $target.Folder --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish of $($target.Project) failed with $LASTEXITCODE." }
    }
    Copy-Item -LiteralPath $Core -Destination $installedCore
    Invoke-Tool "$system32\icacls.exe" $installDir /setowner '*S-1-5-32-544' /T
    Step 'hostile inputs, without the service' {
        $output = & $exe policy-checks $installedCore
        if ($LASTEXITCODE -ne 0) { throw ($output -join '; ') }
        $output
    }

    Invoke-Tool "$openvpnBin\tapctl.exe" create --name $adapterName --hwid ovpn-dco
    $adapterCreated = $true
    $adapterIndex = (Get-NetAdapter -Name $adapterName).ifIndex
    $group = $computer.Create('Group', $groupName)
    $group.SetInfo()
    $alice = New-ProofUser 'ptalice'
    $bob = New-ProofUser 'ptbob'
    $mallory = New-ProofUser 'ptmallory'
    foreach ($member in $alice, $bob) { $group.Add("WinNT://$env:COMPUTERNAME/$($member.Name),user") }
    $null = New-Service -Name $serviceName -BinaryPathName "`"$serviceExe`"" -StartupType Manual
    Invoke-Tool "$system32\sc.exe" failure $serviceName reset= 0 actions= restart/1000

    $null = New-Item -ItemType Directory -Force -Path $profileDir
    Invoke-Tool "$system32\icacls.exe" $profileDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "$($alice.Name):(OI)(CI)R" "$($bob.Name):(OI)(CI)R"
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
    $password = Invoke-Linux cat "$linuxRoot/password"

    # Somebody else's OpenVPN: it never gets an answer and keeps trying.
    $unrelatedProfile = Join-Path $proofRoot 'service-unrelated.ovpn'
    [IO.File]::WriteAllText($unrelatedProfile, "disable-dco`n" + ($validText -replace '(?m)^dev tun$', 'dev null' -replace '(?m)^remote .*$', 'remote 127.0.0.1 9'))
    Invoke-Tool "$system32\icacls.exe" $unrelatedProfile /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F'
    $unrelated = Start-Process "$openvpnBin\openvpn.exe" -ArgumentList "--config `"$unrelatedProfile`" --log `"$proofRoot\service-unrelated.log`"" -PassThru

    # One for the service's own adapter, used later. 192.0.2.1 is a documentation address.
    [IO.File]::WriteAllText($otherProfile, "dev-node `"$adapterName`"`n" + ($validText -replace '(?m)^remote .*$', 'remote 192.0.2.1 1194'))
    Invoke-Tool "$system32\icacls.exe" $otherProfile /inheritance:r /grant:r '*S-1-5-18:F' '*S-1-5-32-544:F'

    # A new adapter needs a moment until Windows has given it its addresses.
    for ($i = 0; $i -lt 10; $i++) {
        $before = Get-ComparableState
        Start-Sleep 3
        $baseline = Get-ComparableState
        if (!@(Compare-Object $before $baseline).Count) { break }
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
        Assert-Reply (Invoke-Client $alice @('hostile', 'listen', $pipeName, '0')) 'win32' '5'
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
        Assert-Reply (Invoke-Client $mallory @('status')) 'win32' '5'
    }
    $control = Start-As $null $exe @('hostile', 'listen', $controlPipe, '60')
    try {
        if ($control.StandardOutput.ReadLine() -ne 'listening') { throw 'The control pipe did not start.' }
        Step 'an anonymous client is refused' {
            Assert-Reply (Invoke-Client $alice @('hostile', 'open-anonymous', $pipeName)) 'win32' '5'
            $open = Invoke-Client $alice @('hostile', 'open-anonymous', $controlPipe)
            "for comparison, a pipe open to anonymous: $($open.code) $($open.detail)"
        }
        Step 'a remote client is refused' {
            $null = Assert-Reply (Invoke-Client $alice @('hostile', 'open', 'localhost', $controlPipe)) 'opened'
            $reply = Invoke-Client $alice @('hostile', 'open', 'localhost', $pipeName)
            $null = Assert-Reply $reply 'win32'
            # Not found, no network path, no share, and failed sign-ins would be other reasons.
            if ($reply.detail -in '2', '53', '67', '1326', '1385') { throw "Refused for another reason ($($reply.detail))." }
            "error $($reply.detail) over the network, where an open pipe accepts the same user"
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

    # Dangerous profiles: each is the valid profile with one change
    Step 'dangerous profiles are refused' {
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
        $file = Join-Path $profileDir 'hostile.ovpn'
        $wrong = @(); $checked = 0
        foreach ($name in $cases.Keys) {
            $text, $code, $detail = $cases[$name]
            if ($text -ceq $validText) { throw "${name}: the profile was not changed." }
            [IO.File]::WriteAllText($file, $text)
            $replies = @(Invoke-Client $alice @('connect', $file))
            try {
                if ($replies.Count -ne 1) { throw "$($replies.Count) replies." }
                $null = Assert-Reply $replies[0] $code $detail
                $checked++
            } catch { $wrong += "${name}: $($_.Exception.Message)" }
        }
        if ($wrong.Count) { throw ($wrong -join '; ') }
        # Written out, so that a case lost on the way here is noticed.
        if ($checked -ne 36) { throw "Checked $checked profiles instead of 36." }
        if (Test-Path -LiteralPath (Join-Path $stateDir 'openvpn.log')) { throw 'OpenVPN was started for a refused profile.' }
        "$checked profiles, each with the expected code"
    }

    # The tunnel
    Step 'a standard user connects, gets the token and disconnects' {
        Assert-NoTraffic $alice
        Connect-Alice
        Assert-Traffic $alice
        Assert-Reply (Invoke-Client $alice @('status')) 'connected'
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

    Step 'while connected, nobody else gets in the way' {
        $null = Connect-Alice
        Assert-Reply (Invoke-Client $alice @('connect', $validProfile)) 'already_connected'
        Assert-Reply (Invoke-Client $bob @('connect', $validProfile)) 'in_use'
        Assert-Reply (Invoke-Client $bob @('status')) 'in_use'
        Assert-Reply (Invoke-Client $bob @('disconnect')) 'not_owner'
        Assert-Reply (Invoke-Client $mallory @('disconnect')) 'win32' '5'
        Assert-Reply (Invoke-Client $alice @('hostile', 'read', $validProfile)) 'read'
        Assert-Reply (Invoke-Client $alice @('hostile', 'read', (Join-Path $stateDir 'openvpn.log'))) 'win32' '5'
        Assert-Traffic $alice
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
    Step 'the other OpenVPN still runs' {
        if ($unrelated.HasExited) { throw "It ended with $($unrelated.ExitCode)." }
        "process $($unrelated.Id) was not touched"
    }
} catch {
    $problems.Add("setup: $($_.Exception.Message)")
    Write-Evidence "service FAIL setup: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
    Write-LogTail
} finally {
    # Each on its own, so that one failure does not keep the rest, above all the users, from being removed.
    $cleanup = @(
        { if (Get-ServiceEntry) { Stop-Service $serviceName -Force; Save-ServiceLogs; Invoke-Tool "$system32\sc.exe" delete $serviceName } }
        { if ($unrelated -and !$unrelated.HasExited) { $unrelated.Kill(); $null = $unrelated.WaitForExit(10000) } }
        { foreach ($user in $users) { $computer.Delete('User', $user.Name) } }
        { if (Get-CimInstance Win32_Group -Filter "LocalAccount=TRUE AND Name='$groupName'") { $computer.Delete('Group', $groupName) } }
        { if ($adapterCreated) { Invoke-Tool "$openvpnBin\tapctl.exe" delete $adapterName } }
        {
            foreach ($path in $profileDir, $unrelatedProfile, $otherProfile, $plantedElsewhere, $junctionTarget, $installDir, $toolDir) {
                if ($path -and (Test-Path -LiteralPath $path)) { Remove-Item -LiteralPath $path -Recurse -Force }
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
}
if ($problems.Count) { throw ("$($problems.Count) problems:`n" + ($problems -join "`n")) }
Write-Evidence 'service: every step passed'
