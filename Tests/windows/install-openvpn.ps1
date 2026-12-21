[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$proofRoot = Join-Path $env:RUNNER_TEMP 'passtunnel-openvpn-proof'
$null = New-Item -ItemType Directory -Force -Path $proofRoot
$msi = Join-Path $proofRoot 'OpenVPN-2.7.10-I001-amd64.msi'
$url = 'https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.10-I001-amd64.msi'
$expectedSha256 = '77B20C83628280422CA04D8979FF61E5871592283231B258EEC63AFD1E8F3BC3'

Write-Host "Downloading pinned OpenVPN 2.7.10 MSI from $url"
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

$arguments = "/i `"$msi`" /qn /norestart"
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

if (($version -join "`n") -notmatch '^OpenVPN 2[.]7[.]10\b') {
    throw 'Unexpected installed OpenVPN version.'
}

@{
    version = '2.7.10-I001'
    url = $url
    sha256 = $actualSha256
    sha256Source = 'microsoft/winget-pkgs/manifests/o/OpenVPNTechnologies/OpenVPN/2.7.1001/OpenVPNTechnologies.OpenVPN.installer.yaml'
    msiSignature = $signature.Status.ToString()
    openvpn = $openvpn
    msiSigner = $signature.SignerCertificate.Subject
} | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 (Join-Path $proofRoot 'install.json')
