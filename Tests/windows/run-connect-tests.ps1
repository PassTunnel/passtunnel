[CmdletBinding()]
param(
    # The folder `connect` that scripts/build-windows-connect.sh makes.
    [Parameter(Mandatory)] [string]$Program
)

# passtunnel-connect.exe on Windows against ocserv and a hostile server, both in WSL: docs/WINDOWS_CONNECT_PROGRAM.md, "Tests". For a runner that is thrown
# away. OpenVPN is installed already (install-openvpn.ps1), which brings the tap driver and tapctl.exe.
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:RUNNER_TEMP 'passtunnel-connect'
$folder = Join-Path $env:ProgramFiles 'PassTunnelTest'
$evidence = Join-Path $root 'evidence'
$summary = Join-Path $evidence 'summary.log'
$system32 = [Environment]::SystemDirectory
$distro = "ConnectTest-$([guid]::NewGuid())"
$problems = [System.Collections.Generic.List[string]]::new()
$null = New-Item -ItemType Directory -Force -Path $evidence, $folder

function Write-Evidence([string]$Text) { $Text | Tee-Object -FilePath $summary -Append | Out-Host }

function Step([string]$Title, [scriptblock]$Body) {
    Write-Evidence "== $Title"
    try { & $Body }
    catch {
        $problems.Add($Title)
        Write-Evidence "FAIL ${Title}: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
    }
}

function Invoke-Linux {
    $output = & wsl.exe -d $distro -u root --exec @args
    if ($LASTEXITCODE -ne 0) { throw "WSL failed ($LASTEXITCODE) running $args" }
    $output
}

# cases.py as a standard user, without elevation.
function Test-SignIn([string]$Mode) {
    $info = [Diagnostics.ProcessStartInfo]::new($python)
    foreach ($argument in '-I', '-X', 'utf8', "$folder\cases.py", $Mode, "$folder\connect\passtunnel-connect.exe", $address, '10443', $pin) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.WorkingDirectory = $folder
    $info.UserName, $info.Domain, $info.Password = $alice.Name, $env:COMPUTERNAME, $alice.Password
    $process = [Diagnostics.Process]::Start($info)
    $errors = $process.StandardError.ReadToEndAsync()
    while ($null -ne ($line = $process.StandardOutput.ReadLine())) { Write-Evidence "  $line" }
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "ended with $($process.ExitCode) $($errors.Result)" }
}

function Invoke-Task([string]$User, [string]$Command, [string]$Arguments, [string]$Log, [int]$Minutes) {
    $action = New-ScheduledTaskAction -Execute $Command -Argument $Arguments
    $null = Register-ScheduledTask -TaskName PassTunnelTest -Action $action -User $User -Force
    Start-ScheduledTask PassTunnelTest
    $deadline = [datetime]::UtcNow.AddMinutes($Minutes)
    do { Start-Sleep 2 } while ((Get-ScheduledTask PassTunnelTest).State -eq 'Running' -and [datetime]::UtcNow -lt $deadline)
    if (Test-Path $Log) { Get-Content $Log -Encoding utf8 | ForEach-Object { Write-Evidence "  $_" } }
    $result = (Get-ScheduledTaskInfo PassTunnelTest).LastTaskResult
    if ($result -ne 0) { throw "ended with $result" }
}

$server = $user = $null
$imported = $false
try {
    Copy-Item $Program (Join-Path $folder 'connect') -Recurse
    Copy-Item (Join-Path $PSScriptRoot 'connect\cases.py') $folder
    $python = (Get-Command python.exe).Source
    Write-Evidence "$([Environment]::OSVersion.VersionString); $(& $python --version) at $python"
    foreach ($file in Get-ChildItem "$folder\connect") { Write-Evidence "$($file.Name) $($file.Length) bytes $((Get-FileHash $file).Hash)" }

    $image = Join-Path $root 'ubuntu.tar.gz'
    Invoke-WebRequest 'https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/ubuntu-base-24.04.5-base-amd64.tar.gz' -OutFile $image -TimeoutSec 300 -MaximumRetryCount 3 -RetryIntervalSec 5
    if ((Get-FileHash $image).Hash -ne 'e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86') { throw 'Wrong hash of the Linux image.' }
    & wsl.exe --import $distro (Join-Path $root 'linux') $image --version 2
    if ($LASTEXITCODE -ne 0) { throw "WSL2 import failed ($LASTEXITCODE)." }
    $imported = $true
    $null = Invoke-Linux apt-get -o Acquire::Retries=3 -o APT::Update::Error-Mode=any update -qq
    $null = Invoke-Linux /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends ocserv dnsmasq-base iproute2 iptables openssl python3 procps kmod 2>&1'
    Write-Evidence "WSL $(Invoke-Linux uname -r); $((Invoke-Linux dpkg-query -W ocserv) -join '; ')"
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $root 'server')
    foreach ($name in 'ocserv.sh', 'server.py') {
        [IO.File]::WriteAllText((Join-Path $root "server\$name"), [IO.File]::ReadAllText((Join-Path $PSScriptRoot "connect\$name")).Replace("`r`n", "`n"))
    }
    $server = Start-Process wsl.exe -WorkingDirectory (Join-Path $root 'server') -ArgumentList "-d $distro -u root --exec /bin/bash ./ocserv.sh" -PassThru -RedirectStandardOutput (Join-Path $evidence 'server.out') -RedirectStandardError (Join-Path $evidence 'server.err')
    for ($i = 0; ; $i++) {
        Start-Sleep 1
        & wsl.exe -d $distro -u root --exec test -f /tmp/connect/ready
        if ($LASTEXITCODE -eq 0) { break }
        if ($i -eq 60 -or $server.HasExited) { throw "The servers did not start: $(Get-Content -Raw (Join-Path $evidence 'server.err'))" }
    }
    if (((Invoke-Linux ip -4 route get 1.1.1.1) -join ' ') -notmatch '\bsrc ([0-9.]+)') { throw 'No address of WSL.' }
    $address = $Matches[1]
    Add-Content "$system32\drivers\etc\hosts" "`r`n$address vpn.example.com other.example.com"
    $pin = Invoke-Linux cat /tmp/connect/pin

    & (Join-Path $env:ProgramFiles 'OpenVPN\bin\tapctl.exe') create --hwid 'root\tap0901' --name 'PassTunnel TAP' 2>&1 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "tapctl ended with $LASTEXITCODE" }
    $secret = 'Aa1!' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    $alice = [pscustomobject]@{ Name = "ptalice$(Get-Random -Minimum 1000 -Maximum 9999)"; Password = (ConvertTo-SecureString $secret -AsPlainText -Force) }
    $user = New-LocalUser -Name $alice.Name -Password $alice.Password
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $alice.Name

    Step 'sign-in at ocserv as a standard user, before Windows knows the CA' { Test-SignIn 'ocserv-unknown' }
    (Invoke-Linux cat /tmp/connect/ca.pem) -join "`n" | Set-Content -Encoding ascii (Join-Path $root 'ca.crt')
    $null = Import-Certificate (Join-Path $root 'ca.crt') -CertStoreLocation Cert:\LocalMachine\Root
    Step 'sign-in at ocserv as a standard user' { Test-SignIn 'ocserv' }
    Step 'sign-in at the hostile server as a standard user' { Test-SignIn 'signin' }

    $tool = Join-Path $folder 'service'
    & dotnet publish (Join-Path $PSScriptRoot 'privileged-service') -c Release --artifacts-path (Join-Path $root 'build') -o $tool --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
    $dotnet = (Get-Command dotnet).Source
    $arguments = "`"$folder\connect\passtunnel-connect.exe`" $address `"$pin`""
    Step 'the adapter, as SYSTEM' {
        Invoke-Task 'NT AUTHORITY\SYSTEM' $dotnet "`"$tool\PassTunnel.Service.Tests.dll`" connect adapter $arguments `"$evidence\adapter.log`"" "$evidence\adapter.log" 2
    }
    Step 'tunnels to ocserv: set up as SYSTEM, the program as LOCAL SERVICE' {
        Invoke-Task 'NT AUTHORITY\SYSTEM' $dotnet "`"$tool\PassTunnel.Service.Tests.dll`" connect tunnels $arguments `"$evidence\tunnels.log`"" "$evidence\tunnels.log" 20
    }
    # S-1-5-19 is LOCAL SERVICE.
    $hostile = New-Item -ItemType Directory -Force -Path (Join-Path $evidence 'hostile')
    & icacls.exe $hostile /grant '*S-1-5-19:(OI)(CI)M' | Out-Null
    @"
@"$python" -I -X utf8 "$folder\cases.py" tunnel "$folder\connect\passtunnel-connect.exe" $address 10443 $pin "PassTunnel TAP" > "$hostile\tunnel.log" 2>&1
"@ | Set-Content -Encoding ascii "$folder\tunnel.cmd"
    Step 'tunnels to the hostile server, as LOCAL SERVICE' {
        Invoke-Task 'NT AUTHORITY\LOCAL SERVICE' "$system32\cmd.exe" "/c `"$folder\tunnel.cmd`"" "$hostile\tunnel.log" 20
    }
} catch {
    $problems.Add('the tests themselves')
    Write-Evidence "FAIL $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
} finally {
    if ($user) { Remove-LocalUser $user }
    Get-ScheduledTask PassTunnelTest -ErrorAction Ignore | Unregister-ScheduledTask -Confirm:$false
    if ($imported) {
        foreach ($name in 'plain', 'code', 'full', 'groups', 'session', 'idle', 'server') { & wsl.exe -d $distro -u root --exec tail -n 200 "/tmp/connect/$name.log" | Set-Content (Join-Path $evidence "linux-$name.log") }
        & wsl.exe --terminate $distro
        & wsl.exe --unregister $distro
    }
}
if ($problems.Count) { throw "Failed: $($problems -join ', ')" }
