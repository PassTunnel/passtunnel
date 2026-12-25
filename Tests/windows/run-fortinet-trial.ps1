[CmdletBinding()]
param(
    # openconnect.exe, libopenconnect-5.dll and host.exe, from Tests/windows/fortinet/build.sh.
    [Parameter(Mandatory)] [string]$Programs
)

# The trial for issue 457: openconnect against the stand-in for a FortiGate of Tests/windows/fortinet, on Windows. OpenVPN is installed already
# (install-openvpn.ps1), which brings the tap driver and tapctl.exe.
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:RUNNER_TEMP 'passtunnel-fortinet-trial'
$folder = Join-Path $env:ProgramFiles 'PassTunnelTrial'
$evidence = Join-Path $root 'evidence.log'
$openvpnBin = Join-Path $env:ProgramFiles 'OpenVPN\bin'
$system32 = [Environment]::SystemDirectory
$hosts = "$system32\drivers\etc\hosts"
$distro = "FortinetTrial-$([guid]::NewGuid())"
$url = 'https://vpn.example.com:10443/'
$problems = [System.Collections.Generic.List[string]]::new()
$code = 100000
$null = New-Item -ItemType Directory -Force -Path $root, $folder

function Write-Evidence([string]$Text) { $Text | Tee-Object -FilePath $evidence -Append | Out-Host }

function Step([string]$Title, [scriptblock]$Body) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try { Write-Evidence "PASS ${Title}: $((& $Body) -join '; ') ($($clock.Elapsed.TotalSeconds.ToString('0.0')) s)" }
    catch {
        $problems.Add($Title)
        Write-Evidence "FAIL ${Title}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
    }
}

function Get-Pinned([string]$Url, [string]$Sha256) {
    $file = Join-Path $root ([IO.Path]::GetFileName($Url))
    Invoke-WebRequest $Url -OutFile $file -TimeoutSec 300 -MaximumRetryCount 3 -RetryIntervalSec 5
    if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $Sha256) { throw "Wrong hash: $Url" }
    $file
}

function Invoke-Linux {
    $output = & wsl.exe -d $distro -u root --exec @args
    if ($LASTEXITCODE -ne 0) { throw "WSL failed ($LASTEXITCODE) running $args" }
    $output
}

# Without a user, as the administrator that this script runs as.
function Invoke-Program([string]$Name, [string[]]$Arguments, [string[]]$Lines, $User) {
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $folder $Name))
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $info.RedirectStandardError = $info.RedirectStandardInput = $true
    $info.WorkingDirectory = $folder
    if ($User) { $info.UserName = $User.Name; $info.Domain = $env:COMPUTERNAME; $info.Password = $User.Password }
    $process = [Diagnostics.Process]::Start($info)
    $output, $errors = $process.StandardOutput.ReadToEndAsync(), $process.StandardError.ReadToEndAsync()
    foreach ($line in $Lines) { $process.StandardInput.Write("$line`n") }
    $process.StandardInput.Close()
    if (!$process.WaitForExit(60000)) { $process.Kill($true); throw "$Name did not end: $($errors.Result)" }
    [pscustomobject]@{ Code = $process.ExitCode; Output = $output.Result; Errors = $errors.Result }
}

function Invoke-SignIn([string[]]$Lines, [string]$At = $url) {
    $result = Invoke-Program 'host.exe' @('signin', $At) $Lines $alice
    @($result.Output -split '\r?\n' | Where-Object { $_.StartsWith('{"event"') } | ForEach-Object { ConvertFrom-Json $_ })
}

function Assert-Event($Events, [string]$Name) {
    $found = $Events | Where-Object event -eq $Name | Select-Object -First 1
    if (!$found) { throw "Expected $Name, got $($Events | Select-Object -ExcludeProperty cookie | ConvertTo-Json -Compress)" }
    $found
}

# openconnect.exe as it is, with an administrator's rights. Its script only writes down what it is told, and this script sets the address and the route.
function Test-Stock([string]$Cookie, [string]$Adapter) {
    $told = Join-Path $root 'told.txt'
    Remove-Item $told -ErrorAction Ignore
    $log = Join-Path $root "openconnect-$($Adapter -replace ' ', '-').log"
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $folder 'openconnect.exe'))
    foreach ($argument in '--protocol=fortinet', '--cookie-on-stdin', "--servercert=pin-sha256:$pin", "--interface=$Adapter", "--script=$folder\tell.js", '--no-dtls', '-v', $url) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardError = $info.RedirectStandardOutput = $true
    $info.Environment['TELL_FILE'] = $told
    $process = [Diagnostics.Process]::Start($info)
    $output, $errors = $process.StandardOutput.ReadToEndAsync(), $process.StandardError.ReadToEndAsync()
    try {
        $process.StandardInput.Write("$Cookie`n")
        $process.StandardInput.Close()
        for ($i = 0; $i -lt 60 -and !((Test-Path $told) -and (Select-String -Path $told -SimpleMatch 'reason=connect' -Quiet)); $i++) {
            if ($process.HasExited) { throw "openconnect.exe ended with $($process.ExitCode)" }
            Start-Sleep -Milliseconds 500
        }
        Start-Sleep 1
        $null = New-NetIPAddress -InterfaceAlias $Adapter -IPAddress 10.91.0.2 -PrefixLength 32 -SkipAsSource $false -PolicyStore ActiveStore
        $null = New-NetRoute -InterfaceAlias $Adapter -DestinationPrefix 10.99.0.0/24 -NextHop 0.0.0.0 -PolicyStore ActiveStore
        $page = & curl.exe -q --noproxy '*' --silent --retry 10 --retry-all-errors --retry-delay 1 --connect-timeout 2 --max-time 30 http://10.99.0.1:18080/
        if ($page -cne "token=$token;source=10.91.0.2") { throw "The page said '$page'." }
        "the page answers through $((Get-NetAdapter -Name $Adapter).InterfaceDescription), the script was told: $((Get-Content $told | Select-String '^(INTERNAL|CISCO|TUNDEV)') -join ' ')"
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        ($output.Result + $errors.Result).Replace($Cookie, '[cookie]') -replace 'SVPNCOOKIE=[^;\s]+', '[cookie]' | Set-Content $log
        Get-NetIPAddress -IPAddress 10.91.0.2 -ErrorAction Ignore | Remove-NetIPAddress -Confirm:$false
        # The tap adapter stays, and so would this.
        Get-NetRoute -DestinationPrefix 10.99.0.0/24 -ErrorAction Ignore | Remove-NetRoute -Confirm:$false
    }
}

$server = $openvpn = $user = $null
$imported = $false
try {
    Copy-Item (Join-Path $Programs '*') $folder
    $archive = Get-Pinned 'https://www.wintun.net/builds/wintun-0.14.1.zip' '07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51'
    Expand-Archive $archive (Join-Path $root 'wintun')
    Copy-Item (Join-Path $root 'wintun\wintun\bin\amd64\wintun.dll') $folder
    @'
var shell = WScript.CreateObject("WScript.Shell"), files = WScript.CreateObject("Scripting.FileSystemObject");
var all = new Enumerator(shell.Environment("Process")), file = files.OpenTextFile(shell.Environment("Process")("TELL_FILE"), 8, true);
for (; !all.atEnd(); all.moveNext()) if (/^(reason|INTERNAL|CISCO|TUNDEV)/.test(all.item())) file.WriteLine(all.item());
file.Close();
'@ | Set-Content -Encoding ascii (Join-Path $folder 'tell.js')
    foreach ($file in Get-ChildItem $folder -File) { Write-Evidence "$($file.Name) $($file.Length) bytes, signature $((Get-AuthenticodeSignature $file.FullName).Status)" }

    $image = Get-Pinned 'https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/ubuntu-base-24.04.5-base-amd64.tar.gz' 'e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86'
    & wsl.exe --import $distro (Join-Path $root 'linux') $image --version 2
    if ($LASTEXITCODE -ne 0) { throw "WSL2 import failed ($LASTEXITCODE)." }
    $imported = $true
    $null = Invoke-Linux apt-get -o Acquire::Retries=3 -o APT::Update::Error-Mode=any update -qq
    $null = Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ppp python3 python3-openssl openssl iproute2 openvpn kmod 2>&1'
    Write-Evidence "WSL $(Invoke-Linux uname -r); $((Invoke-Linux dpkg-query -W ppp openvpn python3-openssl openssl) -join '; ')"
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $root 'server')
    foreach ($name in 'server.sh', 'server.py') {
        [IO.File]::WriteAllText((Join-Path $root "server\$name"), [IO.File]::ReadAllText((Join-Path $PSScriptRoot "fortinet\$name")).Replace("`r`n", "`n"))
    }
    $server = Start-Process wsl.exe -WorkingDirectory (Join-Path $root 'server') -ArgumentList "-d $distro -u root --exec /bin/bash ./server.sh" -PassThru -RedirectStandardOutput (Join-Path $root 'server.out') -RedirectStandardError (Join-Path $root 'server.err')
    for ($i = 0; ; $i++) {
        Start-Sleep 1
        & wsl.exe -d $distro -u root --exec test -f /tmp/fortinet/ready
        if ($LASTEXITCODE -eq 0) { break }
        if ($i -eq 45 -or $server.HasExited) { throw "The server did not start: $(Get-Content -Raw (Join-Path $root 'server.err'))" }
    }
    if (((Invoke-Linux ip -4 route get 1.1.1.1) -join ' ') -notmatch '\bsrc ([0-9.]+)') { throw 'No address of WSL.' }
    $address = $Matches[1]
    Add-Content $hosts "`r`n$address vpn.example.com"
    $password, $pin, $token = 'password', 'pin', 'token' | ForEach-Object { Invoke-Linux cat "/tmp/fortinet/$_" }

    # The adapter, as the setup makes its own today, but with the other driver.
    Step 'tapctl makes an adapter for tap-windows6' {
        & (Join-Path $openvpnBin 'tapctl.exe') create --hwid 'root\tap0901' --name 'PassTunnel TAP' 2>&1
        if ($LASTEXITCODE -ne 0) { throw "tapctl ended with $LASTEXITCODE" }
        Get-CimInstance Win32_PnPSignedDriver -Filter "DeviceClass = 'NET'" | Where-Object DeviceName -match 'TAP|Data Channel' |
            ForEach-Object { "$($_.DeviceName) $($_.DriverVersion) signed by $($_.Signer)" }
        "tap0901.sys has $((Get-Item "$system32\drivers\tap0901.sys").Length) bytes"
    }

    # A second VPN beside it, over ovpn-dco.
    foreach ($name in 'client.key', 'client.crt') { (Invoke-Linux cat "/tmp/fortinet/$name") -join "`n" | Set-Content -Encoding ascii (Join-Path $root $name) }
    $fingerprint = ((Invoke-Linux openssl x509 -in /tmp/fortinet/server.crt -noout -fingerprint -sha256) -split '=')[1]
    $openvpn = Start-Process (Join-Path $openvpnBin 'openvpn.exe') -WorkingDirectory $root -PassThru -ArgumentList "--client --dev tun --proto udp4 --remote $address 11940 --nobind --cert client.crt --key client.key --peer-fingerprint $fingerprint --data-ciphers AES-256-GCM --verb 3 --log openvpn-client.log"
    Step 'OpenVPN beside it' {
        $log = Join-Path $root 'openvpn-client.log'
        for ($i = 0; $i -lt 30 -and !((Test-Path $log) -and (Select-String -Path $log -Pattern 'Initialization Sequence Completed' -SimpleMatch -Quiet)); $i++) { Start-Sleep 1 }
        $index = (Get-NetIPAddress -IPAddress '10.77.0.*' | Select-Object -First 1).InterfaceIndex
        "connected over $((Get-NetAdapter -InterfaceIndex $index).InterfaceDescription)"
    }

    # The sign-in, by a standard user.
    $secret = 'Aa1!' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    $alice = [pscustomobject]@{ Name = "ptalice$(Get-Random -Minimum 1000 -Maximum 9999)"; Password = (ConvertTo-SecureString $secret -AsPlainText -Force) }
    $user = New-LocalUser -Name $alice.Name -Password $alice.Password
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $alice.Name
    $before = @(Invoke-Linux cat /tmp/fortinet/server.log).Count
    Step 'a certificate that Windows does not know' { "$(Assert-Event (Invoke-SignIn 'alice', $password) 'certificate_refused')" }
    Step 'no password was sent to it' {
        $new = @(Invoke-Linux cat /tmp/fortinet/server.log) | Select-Object -Skip $before
        if ($new -match 'sign-in') { throw "$new" }
        'right'
    }
    (Invoke-Linux cat /tmp/fortinet/ca.crt) -join "`n" | Set-Content -Encoding ascii (Join-Path $root 'ca.crt')
    $null = Import-Certificate (Join-Path $root 'ca.crt') -CertStoreLocation Cert:\LocalMachine\Root
    Step 'a certificate for another name' { "$(Assert-Event (Invoke-SignIn 'alice', $password "https://${address}:10443/") 'certificate_refused')" }
    Step 'a wrong password' { "$(Assert-Event (Invoke-SignIn 'alice', 'wrong') 'refused')" }
    Step 'a wrong code' { "$(Assert-Event (Invoke-SignIn 'bob', $password, '000000') 'refused')" }
    $script:cookies = @()
    Step 'password alone' { $done = Assert-Event (Invoke-SignIn 'alice', $password) 'signed_in'; $script:cookies += $done.cookie; "$($done | Select-Object -ExcludeProperty cookie)" }
    Step 'password and code' {
        $null = Invoke-Linux /bin/bash -c "echo 135790 >/tmp/fortinet/code"
        $all = Invoke-SignIn 'bob', $password, '135790'
        $done = Assert-Event $all 'signed_in'
        $script:cookies += $done.cookie
        "$(Assert-Event $all 'code_wanted'); $($done | Select-Object -ExcludeProperty cookie)"
    }

    # openconnect.exe itself.
    foreach ($case in @{ Title = 'password alone, on tap'; User = 'alice'; Adapter = 'PassTunnel TAP' }, @{ Title = 'password and code, on Wintun'; User = 'bob'; Adapter = 'PassTunnel Wintun' }) {
        Step "openconnect.exe, $($case.Title)" {
            $script:code++
            $null = Invoke-Linux /bin/bash -c "echo $code >/tmp/fortinet/code"
            $signIn = Invoke-Program 'openconnect.exe' @('--protocol=fortinet', '--authenticate', '--passwd-on-stdin', "--user=$($case.User)", "--form-entry=_challenge:code=$code", "--servercert=pin-sha256:$pin", $url) @($password)
            if ($signIn.Output -notmatch "COOKIE='([^']+)'") { throw "No cookie: $($signIn.Errors)" }
            Test-Stock $Matches[1] $case.Adapter
        }
    }

    # The service's part, as SYSTEM.
    $given = Join-Path $root 'given.txt'
    @($password, "pin-sha256:$pin", $token) + $cookies | Set-Content -Encoding ascii $given
    $tool = Join-Path $folder 'service'
    & dotnet publish (Join-Path $PSScriptRoot 'privileged-service') -c Release --artifacts-path (Join-Path $root 'build') -o $tool --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    $steps = Join-Path $root 'steps.log'
    Step 'the service''s part, as SYSTEM' {
        $dotnet = (Get-Command dotnet).Source
        $action = New-ScheduledTaskAction -Execute $dotnet -Argument "`"$tool\PassTunnel.Service.Tests.dll`" fortinet-trial `"$folder`" $address `"$given`" `"$steps`""
        $null = Register-ScheduledTask -TaskName PassTunnelTrial -Action $action -User 'NT AUTHORITY\SYSTEM' -RunLevel Highest -Force
        Start-ScheduledTask PassTunnelTrial
        $deadline = [datetime]::UtcNow.AddMinutes(15)
        do { Start-Sleep 2 } while ((Get-ScheduledTask PassTunnelTrial).State -eq 'Running' -and [datetime]::UtcNow -lt $deadline)
        if (Test-Path $steps) { Get-Content $steps | ForEach-Object { Write-Evidence "  $_" } }
        $result = (Get-ScheduledTaskInfo PassTunnelTrial).LastTaskResult
        if ($result -ne 0) { throw "ended with $result" }
        'all steps'
    }
    Step 'afterwards' {
        $left = @(Get-NetIPAddress | Where-Object IPAddress -like '10.91.*') + @(Get-NetRoute | Where-Object DestinationPrefix -match '^(10\.99|198\.51)') + @(Get-DnsClientNrptRule)
        if ($left) { throw "left: $left" }
        if ($openvpn.HasExited) { throw 'The other VPN ended.' }
        "nothing left, the other VPN still answers: $(Test-Connection 10.77.0.1 -Count 1 -Quiet)"
    }
} catch {
    $problems.Add('the trial itself')
    Write-Evidence "FAIL $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
} finally {
    if ($openvpn -and !$openvpn.HasExited) { $openvpn.Kill() }
    if ($user) { Remove-LocalUser $user }
    Get-ScheduledTask PassTunnelTrial -ErrorAction Ignore | Unregister-ScheduledTask -Confirm:$false
    if ($imported) {
        foreach ($name in 'server.log', 'openvpn.log') { & wsl.exe -d $distro -u root --exec cat "/tmp/fortinet/$name" | Set-Content (Join-Path $root "linux-$name") }
        & wsl.exe -d $distro -u root --exec bash -c 'tail -n 60 /tmp/fortinet/pppd-*.log' | Set-Content (Join-Path $root 'linux-pppd.log')
        & wsl.exe --terminate $distro
        & wsl.exe --unregister $distro
    }
    $out = New-Item -ItemType Directory -Force -Path (Join-Path $root 'evidence')
    Get-ChildItem $root -File | Where-Object Extension -in '.log', '.err' | Copy-Item -Destination $out
}
if ($problems.Count) { throw "Failed: $($problems -join ', ')" }
