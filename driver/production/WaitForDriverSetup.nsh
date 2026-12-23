; NSIS 3.x Unicode x86 installer stub (the signed driver/component is x64).
; The ExecShellWait instruction does not expose the child's process exit code.
; Use ShellExecuteExW on the exact bundled executable, no command shell,
; parameters, script, or registry/file-based approval receipt.
!if "${NSIS_PTR_SIZE}" != 4
 !error "WaitForDriverSetup expects the standard 32-bit Unicode NSIS stub."
!endif
Function WaitForDriverSetup
    ; Private variables; the optional section consumes only the stack result.
    StrCpy $0 "$PLUGINSDIR\LisTalkAudioSetup.exe"
    StrCpy $8 "unknown"
    System::Alloc 60 ; sizeof(SHELLEXECUTEINFOW) on Win32, fixed by build guard
    Pop $3
    System::Call '*(&w6 "runas") p.r4'
    System::Call '*(&w${NSIS_MAX_STRLEN} r0) p.r5'
    ${If} $3 == 0
    ${OrIf} $4 == 0
    ${OrIf} $5 == 0
        StrCpy $8 "launch:8"
        Goto wait_driver_cleanup
    ${EndIf}
    ; SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI
    System::Call '*$3(i 60,i 0x540,p $HWNDPARENT,p r4,p r5,p 0,p 0,i 1,p 0,p 0,p 0,p 0,i 0,p 0,p 0)'
    System::Call 'shell32::ShellExecuteExW(p r3) i.r1 ?e'
    Pop $7 ; Win32 last error for launch failure
    ${If} $1 == 0
        StrCpy $8 "launch:$7"
        Goto wait_driver_cleanup
    ${EndIf}
    ; hProcess is the last field; avoid treating a shell-launch receipt as success.
    System::Call '*$3(i,i,p,p,p,p,p,i,p,p,p,p,i,p,p.r6)'
    ${If} $6 != 0
        System::Call 'kernel32::WaitForSingleObject(p r6,i -1) i.r1'
        ${If} $1 == 0
            System::Call 'kernel32::GetExitCodeProcess(p r6,*i .r7) i.r1'
            ${If} $1 != 0
                StrCpy $8 "$7"
            ${EndIf}
        ${EndIf}
        System::Call 'kernel32::CloseHandle(p r6)'
    ${EndIf}
    wait_driver_cleanup:
    System::Free $5
    System::Free $4
    System::Free $3
    Push $8
FunctionEnd
