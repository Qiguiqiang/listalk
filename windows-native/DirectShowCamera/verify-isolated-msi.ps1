# ONLY on a disposable Windows VM/runner. No real camera is bound or opened.
$ErrorActionPreference='Stop'
Push-Location (Join-Path $PSScriptRoot 'out')
$tmp=[IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N')))).FullName
function Get-OtherDeviceInventory([string]$stage,[int]$ours) {
  $path=Join-Path $tmp "$stage.bin"
  & .\SyntheticSmoke.exe --snapshot-other $path $ours | Out-Host
  if($LASTEXITCODE){throw "Cannot verify camera inventory: $stage"}
  return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash
}
try {
  $baseline=Get-OtherDeviceInventory 'before' 0
  $msi=(Resolve-Path 'LisTalk.DesktopCamera.x64.msi').Path
  $p=Start-Process msiexec -ArgumentList "/i `"$msi`" /qn /norestart /l*v install.log" -PassThru -Wait
  if($p.ExitCode){throw "Install failed: $($p.ExitCode)"}
  try {
    if((Get-OtherDeviceInventory 'installed' 1) -ne $baseline){throw 'Installing LisTalk changed another video device identity.'}
    & .\SyntheticSmoke.exe --present
    if($LASTEXITCODE){throw 'Synthetic COM device graph failed'}
  } finally {
    $p=Start-Process msiexec -ArgumentList "/x `"$msi`" /qn /norestart /l*v uninstall.log" -PassThru -Wait
    if($p.ExitCode){throw "Uninstall failed: $($p.ExitCode)"}
    if((Get-OtherDeviceInventory 'removed' 0) -ne $baseline){throw 'Uninstalling LisTalk changed another video device identity.'}
  }
} finally {
  # The temporary inventory may contain local hardware paths; never upload it.
  foreach($n in 'before','installed','removed') {
    $file=Join-Path $tmp "$n.bin"; if(Test-Path -LiteralPath $file){Remove-Item -LiteralPath $file}
  }
  [IO.Directory]::Delete($tmp); Pop-Location
}
