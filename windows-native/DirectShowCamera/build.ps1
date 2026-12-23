param([string]$Output=(Join-Path $PSScriptRoot 'out'))
$ErrorActionPreference='Stop'
if (-not (Get-Command cl -ErrorAction SilentlyContinue)) { throw 'Open an x64 VS Developer shell with the Windows SDK.' }
New-Item -ItemType Directory -Force $Output | Out-Null
Push-Location $Output
try {
  & cl /nologo /std:c++17 /EHsc /MT /O2 /DUNICODE /D_UNICODE /LD "$PSScriptRoot/Camera.cpp" /link /MACHINE:X64 "/DEF:$PSScriptRoot/Camera.def" /OUT:LisTalk.DirectShowCamera.dll strmiids.lib ole32.lib uuid.lib advapi32.lib
  if($LASTEXITCODE){throw 'Camera DLL build failed'}
  # COM loads these by their exact undecorated names, not via an import library.
  $exports=(& dumpbin /nologo /exports LisTalk.DirectShowCamera.dll) -join "`n"
  if($LASTEXITCODE){throw 'Cannot inspect camera DLL exports'}
  foreach($name in 'DllCanUnloadNow','DllGetClassObject'){
    if($exports -notmatch "(?m)^\s*\d+\s+[0-9A-Fa-f]+\s+[0-9A-Fa-f]+\s+$name\s*$"){throw "Missing COM export: $name"}
  }
  & cl /nologo /std:c++17 /EHsc /MT /O2 /DUNICODE /D_UNICODE "$PSScriptRoot/SyntheticSmoke.cpp" /link /MACHINE:X64 /OUT:SyntheticSmoke.exe strmiids.lib ole32.lib oleaut32.lib uuid.lib advapi32.lib
  if($LASTEXITCODE){throw 'Synthetic consumer build failed'}
  & cl /nologo /std:c++17 /EHsc /MT /O2 "$PSScriptRoot/InventoryChecks.cpp" /link /MACHINE:X64 /OUT:InventoryChecks.exe
  if($LASTEXITCODE){throw 'Inventory contract test build failed'}
  & .\InventoryChecks.exe; if($LASTEXITCODE){throw 'Inventory contract test failed'}
  & cl /nologo /std:c++17 /EHsc /MT /O2 "$PSScriptRoot/WriteFilterData.cpp" /link /MACHINE:X64 /OUT:WriteFilterData.exe strmiids.lib ole32.lib uuid.lib
  if($LASTEXITCODE){throw 'Filter data helper build failed'}
  $blob=& '.\WriteFilterData.exe'
  if($LASTEXITCODE -or $blob -notmatch '^([A-F0-9]{2})+$'){throw 'Cannot encode filter metadata'}
  $wix=Join-Path $env:WIX bin
  & (Join-Path $wix 'candle.exe') -nologo "-dFilterData=$blob" -out Camera.wixobj "$PSScriptRoot/Camera.wxs"
  if($LASTEXITCODE){throw 'MSI compile failed'}
  & (Join-Path $wix 'light.exe') -nologo -out LisTalk.DesktopCamera.x64.msi Camera.wixobj
  if($LASTEXITCODE){throw 'MSI link/validation failed'}
} finally { Pop-Location }
