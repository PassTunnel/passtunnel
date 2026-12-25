# For a trial, not for dev: who may open the device of a tap-windows6 adapter, and what lasts.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Join-Path $env:RUNNER_TEMP 'tap-trial'
$null = New-Item -ItemType Directory -Force -Path $root
$log = Join-Path $root 'evidence.log'
$system32 = [Environment]::SystemDirectory
$pnputil = "$system32\pnputil.exe"
$classes = 'HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}'
$networks = 'HKLM:\SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}'
function Say([string]$Text) { "[$([DateTime]::UtcNow.ToString('HH:mm:ss'))] $Text" | Tee-Object -FilePath $log -Append | Out-Host }
function Try-It([string]$What, [scriptblock]$Body) { try { Say "${What}: $((& $Body) -join '; ')" } catch { Say "${What}: FAILED $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))" } }

# A folder that everybody can run from.
$tools = Join-Path $env:ProgramFiles 'TapTrial'
$null = New-Item -ItemType Directory -Force -Path $tools
@'
using System; using System.IO; using System.Runtime.InteropServices; using System.Security.AccessControl; using System.Text;
static class Opener {
  [DllImport("kernel32", CharSet=CharSet.Unicode, SetLastError=true)] static extern IntPtr CreateFileW(string n, uint a, uint s, IntPtr p, uint c, uint f, IntPtr t);
  [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
  [DllImport("advapi32", SetLastError=true)] static extern bool GetKernelObjectSecurity(IntPtr h, uint parts, byte[] d, int size, out int needed);
  [StructLayout(LayoutKind.Sequential)] struct Info { public int Size; public Guid Class; public uint Device; public IntPtr Reserved; }
  [DllImport("setupapi", SetLastError=true)] static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr c, IntPtr w);
  [DllImport("setupapi", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiOpenDeviceInfoW(IntPtr d, string i, IntPtr w, uint f, ref Info n);
  [DllImport("setupapi", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr d, ref Info n, uint what, byte[] v, int size);
  static int Main(string[] a) {
    string said;
    if (a[0] == "list") {
      IntPtr h = CreateFileW(a[1], 0x20000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
      if (h == new IntPtr(-1)) said = "error " + Marshal.GetLastWin32Error();
      else { var b = new byte[8192]; int n; said = GetKernelObjectSecurity(h, 7, b, b.Length, out n) ? new RawSecurityDescriptor(b, 0).GetSddlForm(AccessControlSections.All & ~AccessControlSections.Audit) : "error " + Marshal.GetLastWin32Error(); CloseHandle(h); }
    } else if (a[0] == "property") {
      IntPtr d = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero); var n = new Info(); n.Size = Marshal.SizeOf(typeof(Info));
      bool ok = SetupDiOpenDeviceInfoW(d, a[1], IntPtr.Zero, 0, ref n); byte[] t = Encoding.Unicode.GetBytes(a[2] + "\0");
      ok = ok && SetupDiSetDeviceRegistryPropertyW(d, ref n, 0x1B, BitConverter.GetBytes(0x100), 4) && SetupDiSetDeviceRegistryPropertyW(d, ref n, 0x18, t, t.Length);
      said = ok ? "set" : "error " + Marshal.GetLastWin32Error();
    } else if (a[0] == "hold") {
      IntPtr h = CreateFileW(a[1], 0xC0000000, 0, IntPtr.Zero, 3, 0x40000004, IntPtr.Zero);
      File.WriteAllText(a[2], h == new IntPtr(-1) ? "error " + Marshal.GetLastWin32Error() : "held"); System.Threading.Thread.Sleep(120000); return 0;
    } else {
      IntPtr h = CreateFileW(a[1], 0xC0000000, 0, IntPtr.Zero, 3, 0x40000004, IntPtr.Zero);
      said = h == new IntPtr(-1) ? "error " + Marshal.GetLastWin32Error() : "opens"; if (h != new IntPtr(-1)) CloseHandle(h);
    }
    if (a.Length > 2 && a[0] == "open") File.WriteAllText(a[2], said); else Console.WriteLine(said);
    return 0;
  }
}
'@ | Set-Content (Join-Path $root 'opener.cs')
& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo "/out:$tools\opener.exe" (Join-Path $root 'opener.cs')
$opener = "$tools\opener.exe"
$share = Join-Path $env:PUBLIC 'taptrial'
$null = New-Item -ItemType Directory -Force -Path $share
& icacls.exe $share /grant '*S-1-1-0:(OI)(CI)F' | Out-Null

$plain = 'Aa1!' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$secret = ConvertTo-SecureString $plain -AsPlainText -Force
$null = New-LocalUser -Name taptrial -Password $secret
Add-LocalGroupMember -SID 'S-1-5-32-545' -Member taptrial
$credential = [pscredential]::new('taptrial', $secret)
function Open-As([string]$Who, [string]$Path) {
    $file = Join-Path $share "$([guid]::NewGuid()).txt"
    if ($Who -eq 'user') { Start-Process $opener -ArgumentList 'open', $Path, $file -Credential $credential -WorkingDirectory $tools -Wait -WindowStyle Hidden }
    else {
        $action = New-ScheduledTaskAction -Execute $opener -Argument "open $Path $file"
        $null = Register-ScheduledTask -TaskName TapTrial -Action $action -User $Who -Force
        Start-ScheduledTask TapTrial
        for ($i = 0; $i -lt 50 -and !(Test-Path $file); $i++) { Start-Sleep -Milliseconds 200 }
        Start-Sleep -Milliseconds 200
        Unregister-ScheduledTask TapTrial -Confirm:$false
    }
    (Get-Content $file -ErrorAction Ignore) ?? 'no answer'
}
function Get-Taps {
    foreach ($entry in Get-ChildItem -LiteralPath $classes -ErrorAction Ignore) {
        if ($entry.PSChildName -notmatch '^\d{4}$' -or "$($entry.GetValue('ComponentId'))" -notmatch '(^|\\)tap0901$') { continue }
        $id = $entry.GetValue('NetCfgInstanceId')
        $connection = Get-ItemProperty -LiteralPath "$networks\$id\Connection" -ErrorAction Ignore
        [pscustomobject]@{ Name = $connection.Name; Id = $id; Instance = $connection.PnPInstanceId; Key = $entry.PSPath; Inf = $entry.GetValue('InfPath'); Version = $entry.GetValue('DriverVersion'); Component = $entry.GetValue('ComponentId') }
    }
}
function Get-Mine { Get-Taps | Where-Object Name -eq 'PassTunnel TAP' }
function Show([string]$When) {
    $mine = Get-Mine
    $path = "\\.\Global\$($mine.Id).tap"
    $key = Get-Item -LiteralPath $mine.Key
    $value = if ('AllowNonAdmin' -in $key.GetValueNames()) { "$($key.GetValueKind('AllowNonAdmin')) '$($key.GetValue('AllowNonAdmin') -join '|')'" } else { 'not there' }
    Say "${When}: version $($mine.Version) $($mine.Inf), AllowNonAdmin $value, list $(& $opener list $path), administrator $(& $opener open $path), user $(Open-As 'user' $path), LOCAL SERVICE $(Open-As 'NT AUTHORITY\LOCAL SERVICE' $path), driver $((Get-CimInstance Win32_SystemDriver -Filter "Name='tap0901'").State)"
}
function Restart-Mine { & $pnputil /restart-device (Get-Mine).Instance | Out-Null; $code = $LASTEXITCODE; Start-Sleep 3; "restarted ($code)" }
function Unload {
    $devices = @((Get-Taps).Instance)
    foreach ($device in $devices) { Disable-PnpDevice -InstanceId $device -Confirm:$false }
    for ($i = 0; $i -lt 20 -and ($state = (Get-CimInstance Win32_SystemDriver -Filter "Name='tap0901'").State) -ne 'Stopped'; $i++) { Start-Sleep 1 }
    foreach ($device in $devices) { Enable-PnpDevice -InstanceId $device -Confirm:$false }
    Start-Sleep 4
    "with every adapter off, the driver was $state"
}
function Get-Packages { Get-ChildItem "$env:SystemRoot\INF" -Filter 'oem*.inf' | Where-Object { (Get-Content -Raw $_.FullName) -match 'tap0901' } | ForEach-Object { "$($_.Name) $(((Get-Content $_.FullName) -match 'DriverVer') -join '')" } }
function Show-Rest([string]$When) {
    Say "${When}: packages $((Get-Packages) -join ', '); store $((Get-ChildItem "$system32\DriverStore\FileRepository" -Directory -Filter 'oemvista*').Name -join ', '); file $(Test-Path "$system32\drivers\tap0901.sys"); service $(Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\tap0901'); key $(Test-Path 'HKLM:\SOFTWARE\tap0901'); adapters $((Get-Taps | ForEach-Object { "$($_.Name) $($_.Id) $($_.Instance) $($_.Component) $($_.Inf) $($_.Version)" }) -join ', ')"
}
function Set-Variant([string]$Variant) {
    $mine = Get-Mine
    Remove-ItemProperty -LiteralPath $mine.Key -Name AllowNonAdmin -ErrorAction Ignore
    switch ($Variant) {
        'zero' { $null = New-ItemProperty -LiteralPath $mine.Key -Name AllowNonAdmin -Value '0' -PropertyType String }
        'one' { $null = New-ItemProperty -LiteralPath $mine.Key -Name AllowNonAdmin -Value '1' -PropertyType String }
        'binary' { $null = New-ItemProperty -LiteralPath $mine.Key -Name AllowNonAdmin -Value ([byte[]](0)) -PropertyType Binary }
        'multi' { $null = New-ItemProperty -LiteralPath $mine.Key -Name AllowNonAdmin -Value @('0') -PropertyType MultiString }
    }
}

$downloads = @{
    'dist.win10.zip' = @('https://github.com/OpenVPN/tap-windows6/releases/download/9.27.0/dist.win10.zip', '36e2609b7ceefedcb978ce5c48caf9e0e5af83423717c4e2e3c1d7ebca8f62a5')
    'OpenVPN-2.7.10-I001-amd64.msi' = @('https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.10-I001-amd64.msi', '77b20c83628280422ca04d8979ff61e5871592283231b258eec63afd1e8f3bc3')
    'OpenVPN-2.6.4-I001-amd64.msi' = @('https://swupdate.openvpn.org/community/releases/OpenVPN-2.6.4-I001-amd64.msi', '4539689A6571C98A190BCEEE43F67D92895A409213FC0A0CA6AA8A6E292AD4C6')
}
foreach ($name in $downloads.Keys) {
    Invoke-WebRequest $downloads[$name][0] -OutFile (Join-Path $root $name) -UserAgent 'curl/8' -MaximumRetryCount 3 -RetryIntervalSec 5
    if ((Get-FileHash (Join-Path $root $name)).Hash -ne $downloads[$name][1]) { throw "$name has another hash" }
}
Expand-Archive (Join-Path $root 'dist.win10.zip') (Join-Path $root 'tap')
$tap = Join-Path $root 'tap\dist.win10\amd64'
$null = Start-Process msiexec.exe -ArgumentList "/a `"$root\OpenVPN-2.7.10-I001-amd64.msi`" /qn TARGETDIR=`"$root\openvpn`"" -Wait
Say "the unpacked package has: $((Get-ChildItem "$root\openvpn" -Recurse -File | Where-Object Name -match 'tap|vista').FullName -join ', ')"
$tapctl = "$root\openvpn\OpenVPN\bin\tapctl.exe"
foreach ($file in Get-ChildItem $tap -File) { $s = Get-AuthenticodeSignature $file.FullName; Say "$($file.Name) $($s.Status) $($s.SignerCertificate.Subject) $((Get-FileHash $file.FullName).Hash)" }

function Msi([string]$How, [string]$Release) { $p = Start-Process msiexec.exe -ArgumentList "/$How `"$root\OpenVPN-$Release-I001-amd64.msi`" /qn /norestart /l*v `"$root\msi-$How-$Release.log`"" -Wait -PassThru; Start-Sleep 5; "ended with $($p.ExitCode)" }

# ---- a clean computer
Show-Rest 'clean'
$before = @(Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services').PSChildName
Try-It 'pnputil adds the package' { & $pnputil /add-driver "$tap\OemVista.inf"; "code $LASTEXITCODE" }
Try-It 'pnputil again' { & $pnputil /add-driver "$tap\OemVista.inf"; "code $LASTEXITCODE" }
Show-Rest 'package alone'
Try-It 'tapctl makes it' { $c = [Diagnostics.Stopwatch]::StartNew(); & $tapctl create --hwid 'root\tap0901' --name 'PassTunnel TAP' 2>&1; "code $LASTEXITCODE in $($c.Elapsed.TotalSeconds)" }
Show-Rest 'made'
Try-It 'the values of its key' { $key = Get-Item -LiteralPath (Get-Mine).Key; $key.GetValueNames() | ForEach-Object { "$_ $($key.GetValueKind($_)) $($key.GetValue($_) -join '|')" }; "Enum: $((Get-Item "HKLM:\SYSTEM\CurrentControlSet\Enum\$((Get-Mine).Instance)").GetValue('HardwareID'))" }
Show 'as made'
Try-It 'a list on the device itself' { & $opener property (Get-Mine).Instance 'D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;LS)'; Restart-Mine }
Show 'with a list on the device and a restart'
foreach ($variant in 'zero', 'gone', 'binary', 'multi') {
    Try-It "variant $variant" { Set-Variant $variant; Restart-Mine }
    Show "$variant, after a restart of the device"
    Try-It 'unload' { Unload }
    Show "$variant, after the driver was unloaded"
    Try-It 'the same package once more with /install' { & $pnputil /add-driver "$tap\OemVista.inf" /install; "code $LASTEXITCODE" }
    Show "$variant, after pnputil /install"
}
Try-It 'tapctl deletes it' { & $tapctl delete (Get-Mine).Id 2>&1; "code $LASTEXITCODE" }
Show-Rest 'deleted'
Try-It 'pnputil removes the package' { & $pnputil /delete-driver ((Get-Packages)[0].Split(' ')[0]); "code $LASTEXITCODE" }
Show-Rest 'package removed'
Say "new services: $((Compare-Object $before @(Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services').PSChildName | ForEach-Object { "$($_.SideIndicator)$($_.InputObject)" }) -join ', ')"

# ---- an older driver, then a newer one by another program's installer
foreach ($variant in 'gone', 'multi') {
    Try-It 'OpenVPN 2.6.4 is installed' { Msi i 2.6.4 }
    Show-Rest 'OpenVPN 2.6.4'
    Try-It 'tapctl makes ours on it' { & $tapctl create --hwid 'root\tap0901' --name 'PassTunnel TAP' 2>&1 }
    Set-Variant $variant
    Try-It 'restart' { Restart-Mine }
    Show "$variant on 9.26"
    Try-It 'OpenVPN 2.7.10 is installed over it' { Msi i 2.7.10 }
    Show-Rest 'OpenVPN 2.7.10'
    Show "$variant after the update of the driver"
    Try-It 'restart' { Restart-Mine }
    Show "$variant after that and a restart"
    # Our package is the same as theirs?
    Try-It 'pnputil adds ours beside theirs' { & $pnputil /add-driver "$tap\OemVista.inf"; "code $LASTEXITCODE" }
    Show-Rest 'ours beside theirs'
    Try-It 'their package can be deleted while in use?' { & $pnputil /delete-driver ((Get-Packages)[0].Split(' ')[0]); "code $LASTEXITCODE" }
    Try-It 'OpenVPN 2.7.10 is uninstalled' { Msi x 2.7.10 }
    Show-Rest 'OpenVPN 2.7.10 uninstalled'
    if (Get-Mine) { Try-It 'tapctl deletes it' { & $tapctl delete (Get-Mine).Id 2>&1; "code $LASTEXITCODE" } }
    foreach ($package in Get-Packages) { Try-It 'clean' { & $pnputil /delete-driver $package.Split(' ')[0] /uninstall /force } }
}

# ---- ours first, then an older OpenVPN
Try-It 'ours' { & $pnputil /add-driver "$tap\OemVista.inf"; & $tapctl create --hwid 'root\tap0901' --name 'PassTunnel TAP' 2>&1 }
Set-Variant 'gone'
Try-It 'restart' { Restart-Mine }
Try-It 'OpenVPN 2.6.4 after ours' { Msi i 2.6.4 }
Show-Rest 'OpenVPN 2.6.4 after ours'
Show 'after an older driver of others'
$mine = Get-Mine
if ($mine) {
    Try-It 'an update of the driver while it is held' {
        $file = Join-Path $share 'held.txt'
        $holder = Start-Process $opener -ArgumentList 'hold', "\\.\Global\$($mine.Id).tap", $file -PassThru -WindowStyle Hidden
        Start-Sleep 2
        "holder: $(Get-Content $file)"
        & $pnputil /add-driver "$tap\OemVista.inf" /install; "code $LASTEXITCODE"
        $holder.Kill()
    }
    Show-Rest 'after /install of the newer one'
}
Remove-LocalUser taptrial
