# Makes the certificate that this PC signs its own test build of the driver with. The private key
# is made here and stays here: driver\cert is ignored by git.
$ErrorActionPreference = 'Stop'
$x509 = 'Security.Cryptography.X509Certificates'
$dir = Join-Path $PSScriptRoot 'cert'
New-Item -ItemType Directory -Force $dir | Out-Null

$name = New-Object "$x509.X500DistinguishedName" 'CN=LisTalkCam Test Driver Signing'
$request = New-Object "$x509.CertificateRequest" $name, (New-Object Security.Cryptography.RSACng 3072),
    ([Security.Cryptography.HashAlgorithmName]::SHA256), ([Security.Cryptography.RSASignaturePadding]::Pkcs1)
$codeSigning = New-Object Security.Cryptography.OidCollection
[void] $codeSigning.Add((New-Object Security.Cryptography.Oid '1.3.6.1.5.5.7.3.3'))
$request.CertificateExtensions.Add((New-Object "$x509.X509BasicConstraintsExtension" $false, $false, 0, $true))
$request.CertificateExtensions.Add((New-Object "$x509.X509KeyUsageExtension" 'DigitalSignature', $true))
$request.CertificateExtensions.Add((New-Object "$x509.X509EnhancedKeyUsageExtension" $codeSigning, $true))
$cert = $request.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1), [DateTimeOffset]::Now.AddYears(3))

[IO.File]::WriteAllBytes((Join-Path $dir 'driver-test-cert.pfx'), $cert.Export('Pfx', 'local-test-only'))
[IO.File]::WriteAllBytes((Join-Path $dir 'driver-test-cert.cer'), $cert.Export('Cert'))
Write-Host "Test certificate for this PC only: $($cert.Thumbprint)"
