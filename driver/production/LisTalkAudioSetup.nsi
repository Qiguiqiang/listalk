; Build on the Windows signing workstation after the Hardware Dev Center returns
; the production catalog. Build inputs are never accepted from a user machine.
Unicode true
RequestExecutionLevel admin
!include "LogicLib.nsh"
!include "x64.nsh"
!include "MUI2.nsh"
!ifndef PROD_DRIVER_DIR
 !error "Missing production signed driver directory"
!endif
!ifndef PUBLISHER_CERT_SHA256
 !error "Missing trusted product signer pin"
!endif
!ifndef DRIVER_BUILD
 !define DRIVER_BUILD "3.0.0.0"
!endif
!system 'powershell.exe -NoProfile -NonInteractive -File "${__FILEDIR__}\Test-Payload.ps1" -Mode driver -Path "${PROD_DRIVER_DIR}" -PublisherCertificateSha256 "${PUBLISHER_CERT_SHA256}"' = 0
!define HWID "ROOT\LisTalkAudio"
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\LisTalkAudio"
!define BASE "$PROGRAMFILES64\LisTalk Audio"
!define DIR "${BASE}\${DRIVER_BUILD}"
Name "LisTalk Audio"
OutFile "LisTalkAudioSetup.exe"
ShowInstDetails show
ShowUninstDetails show
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"
Function .onInit
 SetRegView 64
 ${IfNot} ${IsNativeAMD64}
   MessageBox MB_ICONSTOP|MB_OK "Requires Windows 11 on an x64 PC."
   SetErrorLevel 1633
   Abort
 ${EndIf}
 ReadRegStr $0 HKLM "Software\Microsoft\Windows NT\CurrentVersion" "InstallationType"
 ${If} $0 != "Client"
   MessageBox MB_ICONSTOP|MB_OK "Requires a supported Windows 11 client installation."
   SetErrorLevel 1633
   Abort
 ${EndIf}
 ReadRegStr $0 HKLM "Software\Microsoft\Windows NT\CurrentVersion" "CurrentBuildNumber"
 ${If} $0 < 22000
   MessageBox MB_ICONSTOP|MB_OK "Requires Windows 11, build 22000 or later."
   SetErrorLevel 1633
   Abort
 ${EndIf}
 ReadRegStr $0 HKLM "Software\Microsoft\Windows\CurrentVersion\RunOnce" "AirBridgeDriverSetup"
 ${If} $0 == ""
   SetRegView 32
   ReadRegStr $0 HKLM "Software\Microsoft\Windows\CurrentVersion\RunOnce" "AirBridgeDriverSetup"
   SetRegView 64
 ${EndIf}
 ${If} $0 != ""
   MessageBox MB_ICONSTOP|MB_OK "A previous AirBridge driver installation is pending. Cancel this installation and ask your administrator to review it. No old device or security setting has been changed."
   SetErrorLevel 1618
   Abort
 ${EndIf}
FunctionEnd
Var InstallResult
Section
 StrCpy $InstallResult 0
 SetOutPath "${DIR}"
 File "${PROD_DRIVER_DIR}\SimpleAudioSample.inf"
 File "${PROD_DRIVER_DIR}\SimpleAudioSample.cat"
 File "${PROD_DRIVER_DIR}\simpleaudiosample.sys"
 File "${PROD_DRIVER_DIR}\devnode.exe"
 File "${__FILEDIR__}\MS-PL.txt"
 ; Install helper and all privileged payload are inside a fixed Program Files
 ; path, not a caller-controlled install directory or per-user scripts.
 nsExec::ExecToLog '"${DIR}\devnode.exe" install "${DIR}\SimpleAudioSample.inf" "${HWID}"'
 Pop $0
 ${If} $0 == 3010
   StrCpy $InstallResult 3010
 ${ElseIf} $0 == 0
   nsExec::ExecToLog '"${DIR}\devnode.exe" status "${HWID}"'
   Pop $0
   ${If} $0 != 0
     MessageBox MB_ICONSTOP|MB_OK "The new device is not running. See Device Manager and the Windows SetupAPI device log."
     SetErrorLevel 1603
     Abort
   ${EndIf}
 ${Else}
   MessageBox MB_ICONSTOP|MB_OK "Windows did not install LisTalk Audio (code $0). See the installation details and Windows SetupAPI device log. Do not change Windows security settings."
   SetErrorLevel 1603
   Abort
 ${EndIf}
 ClearErrors
 WriteUninstaller "${DIR}\Uninstall.exe"
 WriteRegStr HKLM "${KEY}" "DisplayName" "LisTalk Audio"
 WriteRegStr HKLM "${KEY}" "DisplayVersion" "${DRIVER_BUILD}"
 WriteRegStr HKLM "${KEY}" "UninstallString" '"${DIR}\Uninstall.exe"'
 WriteRegStr HKLM "${KEY}" "InstallLocation" "${DIR}"
 IfErrors 0 registered
   MessageBox MB_OK|MB_ICONEXCLAMATION "Device setup ran but registration of the uninstaller could not be confirmed. Check the installation details."
   SetErrorLevel 1603
   Abort
 registered:
 SetErrorLevel $InstallResult
SectionEnd
Section "Uninstall"
 SetRegView 64
 ; An old uninstaller must not remove the active version after an upgrade.
 ReadRegStr $0 HKLM "${KEY}" "InstallLocation"
 ${If} $0 == "${DIR}"
   nsExec::ExecToLog '"${DIR}\devnode.exe" uninstall "${DIR}\SimpleAudioSample.inf" "${HWID}"'
   Pop $0
   ${If} $0 == 3010
      SetRebootFlag true
   ${ElseIf} $0 != 0
      SetErrorLevel 4
      Abort
   ${EndIf}
   DeleteRegKey HKLM "${KEY}"
 ${EndIf}
 Delete "${DIR}\SimpleAudioSample.inf"
 Delete "${DIR}\SimpleAudioSample.cat"
 Delete "${DIR}\simpleaudiosample.sys"
 Delete "${DIR}\devnode.exe"
 Delete "${DIR}\MS-PL.txt"
 Delete "${DIR}\Uninstall.exe"
 RMDir "${DIR}"
 RMDir "${BASE}"
SectionEnd
