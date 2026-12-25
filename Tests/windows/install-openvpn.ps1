[CmdletBinding()]
param(
    # 2.6.19 brings the driver ovpn-dco 1.3.3, and 2.6.12 brings 1.2.1. 2.6.4 brings tap-windows6 9.26, and the others 9.27.
    [ValidateSet('2.7.10', '2.6.19', '2.6.12', '2.6.4')] [string]$Release = '2.7.10',
    # Of its installer, instead of what it chooses itself.
    [string]$Features
)

$ErrorActionPreference = 'Stop'
# From the winget-pkgs manifest, whose folder is named here.
$known = @{
    '2.7.10' = @{ Manifest = '2.7.1001'; Sha256 = '77B20C83628280422CA04D8979FF61E5871592283231B258EEC63AFD1E8F3BC3' }
    '2.6.19' = @{ Manifest = '2.6.1901'; Sha256 = 'FE9BDE20BB03EC5B6E150C89DCD90E2D484CD5BB00266FFEAF47E2D3131473B2' }
    '2.6.4' = @{ Manifest = '2.6.401'; Sha256 = '4539689A6571C98A190BCEEE43F67D92895A409213FC0A0CA6AA8A6E292AD4C6' }
    '2.6.12' = @{ Manifest = '2.6.1201'; Sha256 = '525759FE9E52A77A7D2CAD99F5AF1923D7D3027CAB775CCFB7469CE0FD2B1758' }
}[$Release]
$proofRoot = Join-Path $env:RUNNER_TEMP 'passtunnel-openvpn-proof'
$null = New-Item -ItemType Directory -Force -Path $proofRoot
$msi = Join-Path $proofRoot "OpenVPN-$Release-I001-amd64.msi"
$url = "https://swupdate.openvpn.org/community/releases/OpenVPN-$Release-I001-amd64.msi"
$expectedSha256 = $known.Sha256

Write-Host "Downloading pinned OpenVPN $Release MSI from $url"
Invoke-WebRequest -Uri $url -OutFile $msi -TimeoutSec 120
$actualSha256 = (Get-FileHash -Algorithm SHA256 -Path $msi).Hash
Write-Host "SHA-256: $actualSha256"
if ($actualSha256 -ne $expectedSha256) {
    throw "OpenVPN MSI SHA-256 mismatch. Expected $expectedSha256 from the winget-pkgs manifest, got $actualSha256."
}

$signature = Get-AuthenticodeSignature -FilePath $msi
Write-Host "MSI Authenticode status: $($signature.Status); signer: $($signature.SignerCertificate.Subject)"
if ($signature.Status -ne 'Valid') {
    throw 'The OpenVPN MSI did not have a valid Authenticode signature.'
}

$arguments = "/i `"$msi`" /qn /norestart$(if ($Features) { " ADDLOCAL=$Features" })"
$installer = Start-Process -FilePath msiexec.exe -ArgumentList $arguments -Wait -PassThru
if ($installer.ExitCode -ne 0) {
    throw "msiexec failed with exit code $($installer.ExitCode)."
}

$openvpn = Join-Path ${env:ProgramFiles} 'OpenVPN\bin\openvpn.exe'
if (-not (Test-Path $openvpn)) {
    throw "Installed openvpn.exe was not found at $openvpn."
}
$version = & $openvpn --version 2>&1
$version | Tee-Object -FilePath (Join-Path $proofRoot 'openvpn-version.txt')

if (($version -join "`n") -notmatch "^OpenVPN $([regex]::Escape($Release))\b") {
    throw 'Unexpected installed OpenVPN version.'
}

@{
    version = "$Release-I001"
    url = $url
    sha256 = $actualSha256
    sha256Source = "microsoft/winget-pkgs/manifests/o/OpenVPNTechnologies/OpenVPN/$($known.Manifest)/OpenVPNTechnologies.OpenVPN.installer.yaml"
    msiSignature = $signature.Status.ToString()
    openvpn = $openvpn
    msiSigner = $signature.SignerCertificate.Subject
} | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 (Join-Path $proofRoot 'install.json')
