; Per-user application; the opt-in Windows 11 x64 driver is an independently signed machine-wide package.
Unicode true
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "nsDialogs.nsh"

!define PRODUCT_NAME "听说 LisTalk"
!define PRODUCT_VERSION "2.3.2"
!define PRODUCT_PUBLISHER "Gray"
!ifndef SRC_DIR
    !define SRC_DIR "windows-native\stage-v22"
!endif
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\AirBridge"
!ifndef PROD_DRIVER_SETUP
 !error "Production installer requires signed LisTalkAudioSetup.exe; do not ship a driverless or test-signed substitute."
!endif
!ifndef PUBLISHER_CERT_SHA256
 !error "Missing release publisher certificate SHA-256"
!endif
!system 'powershell.exe -NoProfile -NonInteractive -File "${__FILEDIR__}\driver\production\Test-Payload.ps1" -Mode bundle -Path "${PROD_DRIVER_SETUP}" -PublisherCertificateSha256 "${PUBLISHER_CERT_SHA256}"' = 0

Name "${PRODUCT_NAME}"
OutFile "LisTalk-Setup-v${PRODUCT_VERSION}.exe"
InstallDir "$LOCALAPPDATA\Programs\AirBridge"
InstallDirRegKey HKCU "Software\AirBridge" "InstallDir"
RequestExecutionLevel user
BrandingText "听说 LisTalk ${PRODUCT_VERSION}"

VIProductVersion "${PRODUCT_VERSION}.0"
VIAddVersionKey "ProductName" "${PRODUCT_NAME}"
VIAddVersionKey "ProductVersion" "${PRODUCT_VERSION}"
VIAddVersionKey "CompanyName" "${PRODUCT_PUBLISHER}"
VIAddVersionKey "FileDescription" "听说 LisTalk 安装程序"
VIAddVersionKey "FileVersion" "${PRODUCT_VERSION}"

!define MUI_ICON "${SRC_DIR}\airbridge.ico"
!define MUI_UNICON "${SRC_DIR}\airbridge.ico"
!define MUI_ABORTWARNING

!include "${__FILEDIR__}\driver\production\WaitForDriverSetup.nsh"

Function RunAirBridge
    Exec '"$INSTDIR\AirBridge.exe"'
FunctionEnd

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\AirBridge.exe"
!define MUI_FINISHPAGE_RUN_FUNCTION "RunAirBridge"
!define MUI_FINISHPAGE_RUN_TEXT "立即运行 听说 LisTalk"
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

Section "主程序" SEC_MAIN
    SectionIn RO
    SetOutPath "$INSTDIR"
    File "${SRC_DIR}\AirBridge.exe"
    File "${SRC_DIR}\airbridge.ico"

    WriteUninstaller "$INSTDIR\uninstall.exe"

    CreateDirectory "$SMPROGRAMS\AirBridge"
    CreateShortcut "$SMPROGRAMS\AirBridge\听说 LisTalk.lnk" \
        "$INSTDIR\AirBridge.exe" "" "$INSTDIR\airbridge.ico" 0 SW_SHOWNORMAL "" "听说 LisTalk"
    CreateShortcut "$SMPROGRAMS\AirBridge\卸载 听说 LisTalk.lnk" \
        "$INSTDIR\uninstall.exe" "" "$INSTDIR\airbridge.ico"
    CreateShortcut "$DESKTOP\听说 LisTalk.lnk" \
        "$INSTDIR\AirBridge.exe" "" "$INSTDIR\airbridge.ico" 0 SW_SHOWNORMAL "" "听说 LisTalk"
    ; Rename migration (v2.3.0): remove the previous brand's shortcuts,
    ; or upgraders end up with two desktop/start-menu icons pointing at
    ; the same exe (old names: 声音接力 SoundRelay; the MediaRelay name
    ; was decided but never shipped — deleted defensively anyway).
    Delete "$DESKTOP\声音接力 SoundRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\声音接力 SoundRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\卸载 声音接力 SoundRelay.lnk"
    Delete "$DESKTOP\影音接力 MediaRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\影音接力 MediaRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\卸载 影音接力 MediaRelay.lnk"

    WriteRegStr HKCU "Software\AirBridge" "InstallDir" "$INSTDIR"
    WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${PRODUCT_NAME}"
    WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${PRODUCT_VERSION}"
    WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "${PRODUCT_PUBLISHER}"
    WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\AirBridge.exe"
    WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
    WriteRegStr HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
    WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1

    ; Discovery hardening (F5): inbound firewall rule for the app
    ; (UDP 47731, Private+Domain profiles). Without it, a Public-profile
    ; network or a dismissed Defender prompt leaves the PC able to SEND
    ; beacons but unable to RECEIVE anything — total silent discovery
    ; failure. The rule name carries the current brand (听说 LisTalk,
    ; renamed in v2.3.0) and must stay identical to FirewallGuard.RuleName
    ; in the app, which self-checks this rule at every start. The previous
    ; rule name (影音接力 MediaRelay — decided mid-development, never
    ; shipped) is deleted first as upgrade migration. NOTE: this installer
    ; is per-user (unelevated), so netsh will usually refuse here — that is
    ; expected and NEVER fatal: the result is only logged, and the app
    ; offers a one-click elevated repair when its start-up check finds
    ; the rule missing.
    nsExec::ExecToLog 'netsh advfirewall firewall delete rule name="影音接力 MediaRelay UDP 47731"'
    Pop $0
    nsExec::ExecToLog 'netsh advfirewall firewall delete rule name="听说 LisTalk UDP 47731"'
    Pop $0
    nsExec::ExecToLog 'netsh advfirewall firewall add rule name="听说 LisTalk UDP 47731" dir=in action=allow protocol=UDP localport=47731 program="$INSTDIR\AirBridge.exe" profile=private,domain enable=yes'
    Pop $0
    DetailPrint "防火墙入站规则添加退出码: $0（非 0 多为安装器未提权，属预期；App 启动会自检，缺失时可在诊断里一键修复）"
SectionEnd

Section /o "LisTalk 虚拟声卡（Windows 11 x64）" SEC_DRIVER
    ; Per-user silent auto-updates NEVER install or alter a machine-wide driver.
    IfSilent driver_done
    InitPluginsDir
    SetOutPath "$PLUGINSDIR"
    File /oname=LisTalkAudioSetup.exe "${PROD_DRIVER_SETUP}"
    Call WaitForDriverSetup
    Pop $0
    DetailPrint "LisTalk Audio component result: $0"
    ${If} $0 == "0"
        MessageBox MB_OK|MB_ICONINFORMATION "主程序和声卡组件已安装。设备已启动不代表双向声音已接通，请用手机和录音软件实际测试。"
    ${ElseIf} $0 == "3010"
        MessageBox MB_OK|MB_ICONINFORMATION "主程序已安装。声卡安装需重启后生效；请保存工作后自行重启，再测试声音。"
    ${ElseIf} $0 == "launch:1223"
    ${OrIf} $0 == "1"
    ${OrIf} $0 == "1602"
        MessageBox MB_OK|MB_ICONINFORMATION "已取消声卡安装或管理员授权。主程序已安装；本次未确认安装声卡。"
    ${ElseIf} $0 == "1633"
        MessageBox MB_OK|MB_ICONINFORMATION "主程序已安装。此声卡只支持 Windows 11 x64 客户端，未安装声卡。"
    ${ElseIf} $0 == "1618"
        MessageBox MB_OK|MB_ICONINFORMATION "主程序已安装。旧驱动安装尚未结束；本次未更改旧设备或安装新声卡。"
    ${Else}
        MessageBox MB_OK|MB_ICONEXCLAMATION "主程序已安装，但不能确认声卡已安装并正常启动（结果：$0）。请检查驱动安装详情与设备管理器，不要更改 Windows 安全设置。"
    ${EndIf}
    driver_done:
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
 !insertmacro MUI_DESCRIPTION_TEXT ${SEC_MAIN} "LisTalk 主程序"
 !insertmacro MUI_DESCRIPTION_TEXT ${SEC_DRIVER} "另行确认安装受信任签名的 LisTalk 麦克风和扬声器。无需第三方虚拟声卡；不会关闭安全启动或更改驱动签名策略。"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Section "Uninstall"
    ; A per-user app uninstall never removes the machine-wide audio driver.
    ; Use the separate LisTalk Audio entry in Windows Installed apps.
    ; Firewall rule cleanup (same names as install + FirewallGuard:
    ; the current LisTalk rule and the never-shipped MediaRelay one):
    ; unelevated it will usually fail — logged only, never blocks.
    nsExec::ExecToLog 'netsh advfirewall firewall delete rule name="听说 LisTalk UDP 47731"'
    Pop $0
    nsExec::ExecToLog 'netsh advfirewall firewall delete rule name="影音接力 MediaRelay UDP 47731"'
    Pop $0
    DetailPrint "防火墙规则删除退出码: $0（非 0 不阻断卸载；如需彻底清理请用管理员终端执行同名 delete 命令）"

    Delete "$DESKTOP\听说 LisTalk.lnk"
    Delete "$SMPROGRAMS\AirBridge\听说 LisTalk.lnk"
    Delete "$SMPROGRAMS\AirBridge\卸载 听说 LisTalk.lnk"
    Delete "$DESKTOP\声音接力 SoundRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\声音接力 SoundRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\卸载 声音接力 SoundRelay.lnk"
    Delete "$DESKTOP\影音接力 MediaRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\影音接力 MediaRelay.lnk"
    Delete "$SMPROGRAMS\AirBridge\卸载 影音接力 MediaRelay.lnk"
    RMDir "$SMPROGRAMS\AirBridge"
    DeleteRegKey HKCU "${UNINST_KEY}"
    DeleteRegKey HKCU "Software\AirBridge"

    Delete "$INSTDIR\AirBridge.exe"
    Delete "$INSTDIR\airbridge.ico"
    Delete "$INSTDIR\uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
