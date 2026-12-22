# Temporary, for issue 418.
param([Parameter(Mandatory)] [string]$Kind, [int]$Minutes = 5)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = 'C:\measure418'
$log = Join-Path $root 'test.log'
function Say([string]$Text) { "$([DateTime]::UtcNow.ToString('o')) $Text" | Tee-Object -FilePath $log -Append | Out-Host }
Say "$Kind on $((Get-CimInstance Win32_Processor)[0].Name), hypervisor present: $((Get-CimInstance Win32_ComputerSystem).HypervisorPresent)"
Say "WSL and Hyper-V: $((Get-Service vmcompute, hns, WSLService, vmms -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name) $($_.Status)" }) -join ', ')"

function Invoke-Timed([string]$File, [string[]]$Arguments, [int]$Seconds = 120) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $process = [Diagnostics.Process]::Start($info)
    $output = $process.StandardOutput.ReadToEndAsync()
    if (!$process.WaitForExit($Seconds * 1000)) { $process.Kill($true); throw "$File $Arguments did not end." }
    $global:LASTEXITCODE = $process.ExitCode
    if ($output.Wait(5000)) { $output.Result.Trim() }
}

if ($Kind -eq 'cut') {
    Start-Sleep 60
    Say 'cutting the network for good'
    Start-Sleep 35
    Get-NetAdapter | Where-Object Status -eq 'Up' | Disable-NetAdapter -Confirm:$false
    Start-Sleep 7200
}
if ($Kind -eq 'crash') {
    Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CrashControl' AutoReboot 1
    Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CrashControl' CrashDumpEnabled 3
    Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class Stop418 {
    [DllImport("ntdll.dll")] static extern int RtlAdjustPrivilege(int privilege, bool enable, bool thread, out bool before);
    [DllImport("ntdll.dll")] static extern int NtRaiseHardError(uint status, uint count, uint mask, IntPtr parameters, uint option, out uint response);
    public static int Go() { RtlAdjustPrivilege(19, true, false, out _); return NtRaiseHardError(0xC0000420, 0, 0, IntPtr.Zero, 6, out _); }
}
'@
    Start-Sleep 60
    Say 'stopping Windows with a bug check'
    Start-Sleep 35
    [Stop418]::Go()
    Start-Sleep 7200
}
if ($Kind -eq 'wsl') {
    $image = 'ubuntu-base-24.04.5-base-amd64.tar.gz'
    $archive = Join-Path $root $image
    Invoke-WebRequest "https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release/$image" -OutFile $archive -TimeoutSec 180
    if ((Get-FileHash $archive -Algorithm SHA256).Hash -ne 'e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86') { throw 'Ubuntu Base checksum mismatch.' }
    $end = [DateTime]::UtcNow.AddMinutes($Minutes)
    for ($round = 1; $round -eq 1 -or [DateTime]::UtcNow -lt $end; $round++) {
        $distro = "Measure-$round"
        Say "round ${round}: import"
        & wsl.exe --import $distro (Join-Path $root "linux-$round") $archive --version 2
        if ($LASTEXITCODE) { throw "import: $LASTEXITCODE" }
        Say "round ${round}: apt-get"
        & wsl.exe -d $distro -u root --exec apt-get -o Acquire::Retries=3 update -qq
        & wsl.exe -d $distro -u root --exec /bin/bash -c 'DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends openvpn openssl python3 iproute2 tcpdump >/dev/null'
        if ($LASTEXITCODE) { throw "apt-get: $LASTEXITCODE" }
        [IO.File]::WriteAllText((Join-Path $root 'wsl-server.sh'), [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'wsl-server.sh')).Replace("`r`n", "`n"))
        $server = Start-Process wsl.exe -WorkingDirectory $root -ArgumentList "-d $distro -u root --exec /bin/bash ./wsl-server.sh" -PassThru -RedirectStandardOutput (Join-Path $root 'server.out') -RedirectStandardError (Join-Path $root 'server.err')
        Start-Sleep 10
        Say "round ${round}: server runs: $(!$server.HasExited). Changing Windows' network"
        $index = (Get-NetAdapter -IncludeHidden | Where-Object Name -like 'vEthernet (WSL*').ifIndex
        for ($i = 0; $i -lt 12; $i++) {
            $null = New-NetIPAddress -InterfaceIndex $index -IPAddress 10.66.0.1 -PrefixLength 24 -PolicyStore ActiveStore
            Start-Sleep 3
            Remove-NetIPAddress -IPAddress 10.66.0.1 -InterfaceIndex $index -Confirm:$false
            Start-Sleep 2
        }
        Say "round ${round}: links: $(@(& wsl.exe -d $distro -u root --exec cat /tmp/passtunnel-openvpn-proof/links).Count)"
        & wsl.exe --terminate $distro
        & wsl.exe --unregister $distro
        & wsl.exe --shutdown
        Start-Sleep 5
    }
    Say 'done'
}
if ($Kind -eq 'product') {
    # No WSL: the server is an openvpn.exe on this computer without an adapter. It answers the handshake and pushes routes and DNS.
    & "$PSScriptRoot/install-openvpn.ps1" | Out-Null
    & dotnet publish "$PSScriptRoot/privileged-service" -c Release --artifacts-path (Join-Path $root 'build') -o (Join-Path $root 'client') --nologo | Out-Null
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }
    $client = Join-Path $root 'client\PassTunnel.Service.Tests.exe'
    $installer = (Get-ChildItem "$env:RUNNER_TEMP\installers" -Recurse -Filter 'PassTunnel-*-Windows-x64.exe')[0].FullName
    $installDir = Join-Path $env:ProgramFiles 'PassTunnel'
    $openssl = 'C:\Program Files\Git\usr\bin\openssl.exe'
    Set-Location $root
    & $openssl req -x509 -newkey rsa:2048 -nodes -days 2 -keyout ca.key -out ca.crt -subj '/CN=Proof CA' 2>&1 | Out-Null
    foreach ($name in 'server', 'client') {
        & $openssl req -new -newkey rsa:2048 -nodes -keyout "$name.key" -out "$name.csr" -subj "/CN=$name" 2>&1 | Out-Null
        [IO.File]::WriteAllText("$root\$name.ext", "keyUsage=digitalSignature,keyEncipherment`nextendedKeyUsage=${name}Auth`n")
        & $openssl x509 -req -in "$name.csr" -CA ca.crt -CAkey ca.key -CAcreateserial -out "$name.crt" -days 2 -extfile "$name.ext" 2>&1 | Out-Null
    }
    if (!(Test-Path client.crt)) { throw 'no certificates' }
    $own = (Get-NetIPAddress -AddressFamily IPv4 -InterfaceIndex (Get-NetRoute '0.0.0.0/0')[0].ifIndex)[0].IPAddress
    $pushes = @{
        split = 'push "route 10.99.0.0 255.255.255.0"', 'push "dns server 1 address 10.82.0.1"', 'push "dns server 1 resolve-domains corp.example"'
        full = 'push "redirect-gateway def1"', 'push "dhcp-option DNS 10.82.0.1"', 'push "dhcp-option DOMAIN corp.example"'
    }
    $port = 11950
    foreach ($name in 'split', 'full') {
        $port++
        [IO.File]::WriteAllText("$root\$name.conf", (@('dev null', 'mode server', 'tls-server', 'topology subnet', 'ifconfig 10.82.0.1 255.255.255.0', 'ifconfig-pool 10.82.0.2 10.82.0.100 255.255.255.0',
            'push "topology subnet"', 'push "route-gateway 10.82.0.1"', "local $own", "port $port", 'proto udp4', 'ca ca.crt', 'cert server.crt', 'key server.key', 'dh none', 'duplicate-cn', 'keepalive 5 30',
            'data-ciphers AES-256-GCM', "log $name-server.log") + $pushes[$name]) -join "`n")
        $null = Start-Process "$env:ProgramFiles\OpenVPN\bin\openvpn.exe" -ArgumentList "--config $name.conf" -WorkingDirectory $root -PassThru
        [IO.File]::WriteAllText("$root\$name.ovpn", "client`ndev tun`nproto udp4`nremote $own $port`nnobind`nremote-cert-tls server`ndata-ciphers AES-256-GCM`n<ca>`n$([IO.File]::ReadAllText("$root\ca.crt"))</ca>`n<cert>`n$([IO.File]::ReadAllText("$root\client.crt"))</cert>`n<key>`n$([IO.File]::ReadAllText("$root\client.key"))</key>`n")
    }
    $counts = [ordered]@{}
    function Add-Count([string]$What) { $counts[$What] = 1 + $counts[$What] }
    function Ask([string[]]$Arguments) {
        $reply = Invoke-Timed $client $Arguments | ForEach-Object { $_ -split '\r?\n' } | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1 | ConvertFrom-Json
        Add-Count "$($Arguments[0]) $($Arguments[1] | Split-Path -Leaf -ErrorAction SilentlyContinue) $($reply.code) $($reply.reason)".Trim()
        $reply
    }
    $end = [DateTime]::UtcNow.AddMinutes($Minutes)
    for ($round = 1; $round -eq 1 -or [DateTime]::UtcNow -lt $end; $round++) {
        $null = Invoke-Timed $installer @('/S', "/USER=$env:USERNAME") 300
        Add-Count "install $LASTEXITCODE"
        if ($LASTEXITCODE) { Get-Content "$env:SystemRoot\Logs\PassTunnel\setup.log" -Tail 5 | ForEach-Object { Say $_ }; throw "install $LASTEXITCODE" }
        for ($i = 0; $i -lt 3; $i++) {
            foreach ($name in 'split', 'full') {
                $reply = Ask @('connect', "$root\$name.ovpn")
                if ($round -eq 1 -and $i -eq 0) { Say "${name}: $($reply | ConvertTo-Json -Compress -Depth 5)" }
                # Something for the driver to send.
                $null = Invoke-Timed "$env:SystemRoot\System32\ping.exe" @('-n', '2', '-w', '300', '-l', '1200', ($name -eq 'full' ? '198.51.100.7' : '10.99.0.1'))
                if ($i -eq 1) { Get-Process openvpn | Where-Object Path -like "$installDir*" | Stop-Process -Force; Add-Count 'openvpn killed'; Start-Sleep 2 }
                elseif ($i -eq 2) { Stop-Process -Name PassTunnel.Service -Force; Add-Count 'service killed'; Start-Sleep 4 }
                else { $null = Ask @('disconnect') }
            }
        }
        # While connected.
        $null = Ask @('connect', "$root\full.ovpn")
        Copy-Item "$installDir\Uninstall.exe" "$root\Uninstall.exe" -Force
        # The last one without quotes although it has a space: otherwise it goes on as a copy, and nobody waits for that.
        $process = Start-Process "$root\Uninstall.exe" -ArgumentList '/S', "_?=$installDir" -PassThru
        $null = $process.Handle
        if (!$process.WaitForExit(300000)) { throw 'The uninstaller did not end.' }
        Add-Count "uninstall $($process.ExitCode)"
        Say "round ${round}: $(($counts.GetEnumerator() | ForEach-Object { "$($_.Key) x$($_.Value)" }) -join ', ')"
    }
    Get-Process openvpn -ErrorAction SilentlyContinue | Stop-Process -Force
    Say 'done'
}
