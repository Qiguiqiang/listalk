# Build-time gate. This never signs a file, changes trust, or installs anything.
[CmdletBinding()]
param(
 [Parameter(Mandatory)][ValidateSet('driver','bundle','product')][string]$Mode,
 [Parameter(Mandatory)][string]$Path,
 [Parameter(Mandatory)][ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$PublisherCertificateSha256,
 [string]$SignTool
)
$ErrorActionPreference = 'Stop'
function CheckPublisher([string]$f) {
 $s = Get-AuthenticodeSignature -LiteralPath $f
 if ($s.Status -ne 'Valid' -or $s.SignatureType -ne 'Authenticode' -or !$s.TimeStamperCertificate) {throw "Missing trusted timestamped embedded signature: $f"}
 $digest = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($s.SignerCertificate.RawData)).Replace('-','')
 if ($digest -ne $PublisherCertificateSha256) {throw "Unexpected product signer: $f"}
}
if ($Mode -ne 'driver') { CheckPublisher (Resolve-Path -LiteralPath $Path).Path; return }
$dir = (Resolve-Path -LiteralPath $Path).Path
$expected = @('SimpleAudioSample.inf','SimpleAudioSample.cat','simpleaudiosample.sys','devnode.exe')
$actual = @(Get-ChildItem -Force -LiteralPath $dir | ForEach-Object {$_.Name})
if (@(Compare-Object ($expected | Sort-Object) ($actual | Sort-Object)).Count) {throw 'Stage only the exact four approved files; never signing material, scripts or extra binaries.'}
foreach ($name in $expected) {
 $p = Get-Item -LiteralPath (Join-Path $dir $name)
 if ($p.PSIsContainer -or ($p.Attributes -band [IO.FileAttributes]::ReparsePoint)) {throw "Not a regular file: $name"}
}
if (!$SignTool) {$SignTool = (Get-Command signtool.exe -ErrorAction Stop).Source}
$inf=Join-Path $dir 'SimpleAudioSample.inf'
$sys=Join-Path $dir 'simpleaudiosample.sys'
$cat=Join-Path $dir 'SimpleAudioSample.cat'
if ((Get-Content -Raw -LiteralPath $inf) -notmatch '(?im)^\s*%[^%]+%\s*=\s*\w+,\s*ROOT\\LisTalkAudio\s*$') {throw 'Wrong device family'}
$cs=Get-AuthenticodeSignature -LiteralPath $cat
if ($cs.Status -ne 'Valid' -or !$cs.SignerCertificate -or $cs.SignerCertificate.Subject -notmatch '(?:^|, )CN=Microsoft Windows Hardware Compatibility Publisher(?:,|$)') {throw 'Microsoft-signed hardware catalog required; do not use a test or third-party catalog.'}
foreach ($member in @($inf,$sys)) {
 & $SignTool verify /v /kp /c $cat $member
 if ($LASTEXITCODE -ne 0) {throw "Kernel policy/catalog membership failed: $member"}
}
CheckPublisher (Join-Path $dir 'devnode.exe')
