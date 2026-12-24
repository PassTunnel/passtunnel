param([Parameter(Mandatory)] [string]$ProfilePath)
$ErrorActionPreference = 'Stop'
$tools = Join-Path $env:ProgramFiles 'SeveralProbe'
& dotnet publish "$PSScriptRoot/privileged-service" -c Release --artifacts-path (Join-Path $proofRoot 'build') -o $tools --nologo | Out-Host
if ($LASTEXITCODE) { throw 'It cannot be built.' }
# Always the client that PassTunnel brings, whatever the driver.
$msi = Join-Path $proofRoot 'OpenVPN-2.7.10-I001-amd64.msi'
if (!(Test-Path -LiteralPath $msi)) { Invoke-WebRequest 'https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.10-I001-amd64.msi' -OutFile $msi -TimeoutSec 120 }
if ((Get-FileHash $msi).Hash -ne '77B20C83628280422CA04D8979FF61E5871592283231B258EEC63AFD1E8F3BC3') { throw 'Another file.' }
$out = Join-Path $env:ProgramFiles 'SeveralProbeOpenVPN'
$null = Start-Process msiexec.exe -ArgumentList '/a', "`"$msi`"", '/qn', "TARGETDIR=`"$out`"" -Wait -PassThru
$openvpn = (Get-ChildItem -LiteralPath $out -Recurse -Filter openvpn.exe | Select-Object -First 1).FullName
if (!$openvpn) { throw 'No openvpn.exe.' }
Write-Evidence "client $openvpn"
$text = Get-Content -LiteralPath $ProfilePath -Raw
$names = 'Proof', 'Proof 2', 'Proof 3', 'Proof 4'
$ports = 11940, 11943, 11944, 11947
# What the page of each server is bound to.
$pages = '10.77.0.1', '10.99.0.1', '198.51.100.7', '10.85.0.1'
$arguments = @("several", "`"$openvpn`"")
for ($i = 0; $i -lt 4; $i++) {
    & "$env:ProgramFiles\OpenVPN\bin\tapctl.exe" create --name $names[$i] --hwid ovpn-dco | Out-Host
    $file = Join-Path $proofRoot "several-$i.ovpn"
    # The fourth server is at an address of its own, behind the Linux machine.
    $own = $text -replace ' 11940', " $($ports[$i])"
    if ($i -eq 3) {
        $gateway = [regex]::Match($text, 'remote ([0-9.]+) ').Groups[1].Value
        & route.exe add 10.90.0.1 mask 255.255.255.255 $gateway | Out-Host
        $own = $own -replace 'remote [0-9.]+ ', 'remote 10.90.0.1 '
    }
    Set-Content -LiteralPath $file -Value $own -Encoding ascii
    $arguments += "`"$($names[$i])`"", "`"$file`"", $pages[$i]
}
Start-Sleep 5
Get-NetAdapter -IncludeHidden | Where-Object InterfaceDescription -like '*Data Channel*' | Format-Table Name, InterfaceDescription, Status, DriverVersionString | Out-String | Write-Evidence
$said = Join-Path $proofRoot 'several.txt'
$batch = Join-Path $proofRoot 'several.cmd'
Set-Content -LiteralPath $batch -Encoding ascii -Value "`"$tools\PassTunnel.Service.Tests.exe`" $($arguments -join ' ') > `"$said`" 2>&1"
$null = Register-ScheduledTask -TaskName SeveralProbe -Action (New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\cmd.exe" -Argument "/d /c `"$batch`"") -Principal (New-ScheduledTaskPrincipal -UserId SYSTEM -LogonType ServiceAccount)
Start-ScheduledTask -TaskName SeveralProbe
Start-Sleep 3
for ($i = 0; $i -lt 800 -and (Get-ScheduledTask -TaskName SeveralProbe).State -eq 'Running'; $i++) { Start-Sleep 1 }
Unregister-ScheduledTask -TaskName SeveralProbe -Confirm:$false
Get-Content -LiteralPath $said | ForEach-Object { Write-Evidence $_ }
Remove-Item -Path (Join-Path $proofRoot 'several-*.ovpn')
