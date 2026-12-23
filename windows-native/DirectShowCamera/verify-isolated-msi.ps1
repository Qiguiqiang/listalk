# ONLY on a disposable Windows VM/runner; no real device is opened.
$ErrorActionPreference='Stop'
Push-Location (Join-Path $PSScriptRoot 'out')
try {
  & .\SyntheticSmoke.exe --absent; if($LASTEXITCODE){throw 'Refusing to modify an existing camera install'}
  $msi=(Resolve-Path 'LisTalk.DesktopCamera.x64.msi').Path
  $p=Start-Process msiexec -ArgumentList "/i `"$msi`" /qn /norestart /l*v install.log" -PassThru -Wait
  if($p.ExitCode){throw "Install failed: $($p.ExitCode)"}
  try { & .\SyntheticSmoke.exe --present; if($LASTEXITCODE){throw 'Synthetic COM device graph failed'} }
  finally { $p=Start-Process msiexec -ArgumentList "/x `"$msi`" /qn /norestart /l*v uninstall.log" -PassThru -Wait
            if($p.ExitCode){throw "Uninstall failed: $($p.ExitCode)"} }
  & .\SyntheticSmoke.exe --absent; if($LASTEXITCODE){throw 'Device still enumerates after uninstall'}
} finally { Pop-Location }
