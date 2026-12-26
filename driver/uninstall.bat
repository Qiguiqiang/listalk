@echo off
setlocal EnableExtensions EnableDelayedExpansion
rem ============================================================================
rem  LisTalkCam virtual audio driver - uninstall (also the one that 2.x installed)
rem  MUST be run as Administrator.
rem  Removes the device + driver package. Optionally also removes the test
rem  certificate and turns Test Mode back OFF (you will be asked).
rem ============================================================================
cd /d "%~dp0"

net session >nul 2>&1
if errorlevel 1 (
  echo Requesting Administrator rights ...
  powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
  exit /b
)

set "HWID=ROOT\SimpleAudioSample"

echo === LisTalkCam virtual audio driver uninstall ===
echo.
echo [1/3] Removing device node ...
rem --- device removal uses the bundled devnode.exe helper (build-output),
rem --- not the WDK devcon.exe, which user machines do not have.
set "HELPER=%~dp0build-output\devnode.exe"
if exist "%HELPER%" (
  "%HELPER%" remove "%HWID%"
) else (
  echo devnode.exe not found - remove the device in Device Manager instead:
  echo   Sound, video and game controllers ^> LisTalkCam (AirBridge in 2.x) ^> Uninstall device.
)

echo [2/3] Removing driver package from the driver store ...
powershell -NoProfile -Command "$lines = pnputil /enum-drivers; $oem = $null; foreach ($l in $lines) { if ($l -match 'Published Name:\s*(oem\d+\.inf)') { $oem = $Matches[1] } elseif ($l -match 'Original Name:\s*SimpleAudioSample\.inf' -and $oem) { Write-Host ('Deleting ' + $oem); pnputil /delete-driver $oem /uninstall; $oem = $null } }"
echo.
echo [3/3] Optional cleanup ...
rem --- by thumbprint, the certificate of 2.x: its private key was public, so it
rem --- must not stay trusted. Then the one made on this PC.
echo Removing the test certificates ...
for %%s in (Root TrustedPublisher) do (
  certutil -delstore %%s 42199589f0508b240cf91799d38b2c2b809f7f6b >nul 2>&1
  certutil -delstore %%s "LisTalkCam Test Driver Signing" >nul 2>&1
)
choice /c YN /m "Also turn Test Mode OFF (other test-signed drivers will stop working)"
if not errorlevel 2 (
  bcdedit /set testsigning off
  echo Test Mode will be off after the next REBOOT.
)
echo.
echo Uninstall finished. A reboot is recommended.
pause
exit /b 0
