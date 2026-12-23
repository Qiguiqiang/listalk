// devnode.exe - tiny SetupAPI helper that replaces the WDK devcon.exe calls
// used by the LisTalk/SoundRelay driver installer.
//
// Why this exists: devcon.exe ships only with the WDK, so on a normal user
// machine the installer's device-node step silently never ran and the
// virtual audio device was never created. This helper reimplements exactly
// the three devcon verbs the installer uses (install / remove / status)
// against the public SetupAPI / NewDev / CfgMgr32 APIs, so it can ship
// inside the driver package itself with no WDK on the target machine.
//
// Exit codes (mirrored in README.md):
//   0  success (install may still print "reboot required")
//   1  usage error, or (status) no matching device found
//   2  install: device-node creation failed / status: device not running
//   3  install: driver bind (UpdateDriverForPlugAndPlayDevices) failed
//   4  remove: a DIF_REMOVE call failed

#include <windows.h>
#include <setupapi.h>
#include <newdev.h>
#include <cfgmgr32.h>

#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

// The libraries are pulled in here so the build stays a single cl command
// line with no project file; the pragma is MSVC-specific, hence the guard
// (other compilers must name the libraries on their command line instead).
#if defined(_MSC_VER)
#pragma comment(lib, "setupapi.lib")
#pragma comment(lib, "newdev.lib")
#pragma comment(lib, "cfgmgr32.lib")
#pragma comment(lib, "advapi32.lib")
#endif

namespace {

// Owns an HDEVINFO so every exit path destroys the device info list; a
// leaked list is harmless in a short-lived process, but a leaked list in
// the remove loop would also keep removed devices' data alive confusingly.
struct DevInfoList {
    HDEVINFO handle = INVALID_HANDLE_VALUE;
    ~DevInfoList() {
        if (handle != INVALID_HANDLE_VALUE) {
            SetupDiDestroyDeviceInfoList(handle);
        }
    }
    DevInfoList() = default;
    DevInfoList(const DevInfoList&) = delete;
    DevInfoList& operator=(const DevInfoList&) = delete;
};

void PrintLastError(const wchar_t* step) {
    wprintf(L"%s failed (GetLastError=%lu)\n", step,
            static_cast<unsigned long>(GetLastError()));
}

// Builds a REG_MULTI_SZ buffer for one hardware id: "<id>\0\0". The double
// null matters: SPDRP_HARDWAREID is a multi-string, and a single trailing
// null makes the property malformed, which can silently break matching in
// later remove/status enumerations.
std::vector<WCHAR> MakeMultiSz(const wchar_t* value) {
    const size_t len = wcslen(value);
    std::vector<WCHAR> buf(len + 2, L'\0');
    memcpy(buf.data(), value, len * sizeof(WCHAR));
    return buf;
}

// True when any entry of the device's SPDRP_HARDWAREID multi-string equals
// the wanted id. Comparison is case-insensitive because the case stored in
// the registry is whatever the INF / creator used, not necessarily the
// case the caller typed (devcon matches the same way).
bool HardwareIdMatches(HDEVINFO set, PSP_DEVINFO_DATA data,
                       const wchar_t* wanted) {
    DWORD required = 0;
    SetupDiGetDeviceRegistryPropertyW(set, data, SPDRP_HARDWAREID, nullptr,
                                      nullptr, 0, &required);
    if (required == 0) {
        return false;
    }
    std::vector<WCHAR> buf((required + sizeof(WCHAR) - 1) / sizeof(WCHAR) + 2, L'\0');
    DWORD type = 0;
    if (!SetupDiGetDeviceRegistryPropertyW(
            set, data, SPDRP_HARDWAREID, &type,
            reinterpret_cast<BYTE*>(buf.data()), required, nullptr)) {
        return false;
    }
    if (type != REG_MULTI_SZ) {
        return false;
    }
    const WCHAR* p = reinterpret_cast<const WCHAR*>(buf.data());
    const WCHAR* end = p + required / sizeof(WCHAR);
    while (p < end && *p != L'\0') {
        if (_wcsicmp(p, wanted) == 0) {
            return true;
        }
        p += wcslen(p) + 1;
    }
    return false;
}

// Enumerates devices with the given SetupDi flags and collects copies of
// the SP_DEVINFO_DATA of every device whose hardware id matches. Matches
// are collected before any removal: calling DIF_REMOVE while walking the
// enumeration by index would shift the remaining entries and skip some.
bool CollectMatches(DWORD flags, const wchar_t* hwid,
                    DevInfoList& outSet,
                    std::vector<SP_DEVINFO_DATA>& outMatches) {
    outSet.handle = SetupDiGetClassDevsW(nullptr, nullptr, nullptr, flags);
    if (outSet.handle == INVALID_HANDLE_VALUE) {
        PrintLastError(L"SetupDiGetClassDevs");
        return false;
    }
    for (DWORD i = 0;; ++i) {
        SP_DEVINFO_DATA data = {};
        data.cbSize = sizeof(data);
        if (!SetupDiEnumDeviceInfo(outSet.handle, i, &data)) {
            if (GetLastError() != ERROR_NO_MORE_ITEMS) { PrintLastError(L"Device enumeration"); return false; }
            break;
        }
        if (HardwareIdMatches(outSet.handle, &data, hwid)) {
            outMatches.push_back(data);
        }
    }
    return true;
}

// ---------------------------------------------------------------------------
// install <InfPath> <HardwareId>
// devcon semantics: create a root-enumerated device node carrying the
// hardware id, register it, then let PnP bind the driver from the INF.
// ---------------------------------------------------------------------------
int DoInstall(const wchar_t* infPath, const wchar_t* hwid) {
    // The class GUID must come from the INF itself: creating the node under
    // a guessed class would register the device in the wrong device class.
    GUID classGuid = {};
    WCHAR className[MAX_CLASS_NAME_LEN] = {};
    if (!SetupDiGetINFClassW(infPath, &classGuid, className,
                             ARRAYSIZE(className), nullptr)) {
        PrintLastError(L"SetupDiGetINFClass");
        return 2;
    }
    wprintf(L"INF class: %s\n", className);

    DevInfoList matchesSet;
    std::vector<SP_DEVINFO_DATA> matches;
    if (!CollectMatches(DIGCF_ALLCLASSES, hwid, matchesSet, matches) || matches.size() > 1) {
        fwprintf(stderr, L"Device enumeration failed or multiple LisTalk adapters exist.\n");
        return 2;
    }
    WCHAR published[MAX_PATH] = {};
    PWSTR leaf = nullptr;
    if (!SetupCopyOEMInfW(infPath, nullptr, SPOST_PATH, 0, published, ARRAYSIZE(published), nullptr, &leaf))
    { PrintLastError(L"Stage signed driver"); return 2; }

    auto bind = [&]() {
        BOOL reboot = FALSE;
        if (UpdateDriverForPlugAndPlayDevicesW(nullptr, hwid, infPath, 0, &reboot))
            return reboot ? 3010 : 0;
        DWORD e = GetLastError(); PrintLastError(L"Bind driver");
        // When PnP already selected this exact staged package, no change is needed.
        if (e == ERROR_NO_MORE_ITEMS && matches.size() == 1 && leaf) {
            HKEY key = SetupDiOpenDevRegKey(matchesSet.handle,&matches[0],DICS_FLAG_GLOBAL,0,DIREG_DRV,KEY_QUERY_VALUE);
            if (key != INVALID_HANDLE_VALUE) {
                WCHAR value[MAX_PATH] = {}; DWORD size = sizeof(value), type=0;
                LONG r=RegQueryValueExW(key,L"InfPath",nullptr,&type,reinterpret_cast<BYTE*>(value),&size);
                RegCloseKey(key);
                if (r == ERROR_SUCCESS && type == REG_SZ && size <= sizeof(value) && size >= sizeof(WCHAR) &&
                    value[(size / sizeof(WCHAR)) - 1] == L'\0' && _wcsicmp(value,leaf) == 0) return 0;
            }
        }
        return 3;
    };
    if (!matches.empty()) return bind();
    DevInfoList set;
    set.handle = SetupDiCreateDeviceInfoList(&classGuid, nullptr);
    if (set.handle == INVALID_HANDLE_VALUE) { PrintLastError(L"Create device list"); return 2; }

    SP_DEVINFO_DATA data = {};
    data.cbSize = sizeof(data);
    // A plain root device name (not a hardware ID containing a backslash) lets
    // DICD_GENERATE_ID mint a unique instance id (ROOT\<...>\<n>) for it.
    if (!SetupDiCreateDeviceInfoW(set.handle, L"LisTalkAudio", &classGuid, nullptr,
                                  nullptr, DICD_GENERATE_ID, &data)) {
        PrintLastError(L"SetupDiCreateDeviceInfo");
        return 2;
    }
    wprintf(L"Device info created.\n");

    // Without the hardware id on the node, PnP has nothing to match the
    // INF's Models section against and the driver will never bind.
    const std::vector<WCHAR> multiSz = MakeMultiSz(hwid);
    if (!SetupDiSetDeviceRegistryPropertyW(
            set.handle, &data, SPDRP_HARDWAREID,
            reinterpret_cast<const BYTE*>(multiSz.data()),
            static_cast<DWORD>(multiSz.size() * sizeof(WCHAR)))) {
        PrintLastError(L"SetupDiSetDeviceRegistryProperty(SPDRP_HARDWAREID)");
        return 2;
    }
    wprintf(L"Hardware id set: %s\n", hwid);

    if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set.handle, &data)) {
        PrintLastError(L"SetupDiCallClassInstaller(DIF_REGISTERDEVICE)");
        return 2;
    }
    wprintf(L"Device node registered.\n");

    int result = bind();
    if (result != 0 && result != 3010) {
        // Roll back only the node we created here. Never remove a legacy/sample device.
        if (!SetupDiCallClassInstaller(DIF_REMOVE, set.handle, &data))
            PrintLastError(L"Rollback new LisTalk device");
    }
    return result;
}

// ---------------------------------------------------------------------------
// remove <HardwareId>
// Enumerates ALL classes (including non-present devices): a leftover
// phantom node would make the next install bind to the stale node, which
// is exactly why the installer removes before it installs.
// ---------------------------------------------------------------------------
int DoRemove(const wchar_t* hwid) {
    DevInfoList set;
    std::vector<SP_DEVINFO_DATA> matches;
    if (!CollectMatches(DIGCF_ALLCLASSES, hwid, set, matches)) {
        return 4;
    }
    if (matches.empty()) {
        wprintf(L"No matching devices found\n");
        return 0;
    }
    int removed = 0;
    bool failed = false, restart = false;
    for (SP_DEVINFO_DATA& data : matches) {
        if (SetupDiCallClassInstaller(DIF_REMOVE, set.handle, &data)) {
            ++removed;
            SP_DEVINSTALL_PARAMS_W flags = {}; flags.cbSize = sizeof(flags);
            if (SetupDiGetDeviceInstallParamsW(set.handle, &data, &flags) && (flags.Flags & (DI_NEEDRESTART | DI_NEEDREBOOT))) restart = true;
        } else {
            PrintLastError(L"SetupDiCallClassInstaller(DIF_REMOVE)");
            failed = true;
        }
    }
    wprintf(L"Removed %d device(s).\n", removed);
    return failed ? 4 : (restart ? 3010 : 0);
}

// ---------------------------------------------------------------------------
// status <HardwareId>
// Only PRESENT devices count here: a phantom node is not a working device.
// The success line intentionally contains "Driver is running" verbatim -
// the installer's .bat greps the output for that exact phrase (inherited
// from devcon's status output).
// ---------------------------------------------------------------------------
int DoStatus(const wchar_t* hwid) {
    DevInfoList set;
    std::vector<SP_DEVINFO_DATA> matches;
    if (!CollectMatches(DIGCF_ALLCLASSES | DIGCF_PRESENT, hwid, set,
                        matches)) {
        return 1;
    }
    if (matches.size() != 1) {
        wprintf(L"No unique LisTalk adapter found\n");
        return 1;
    }
    ULONG status = 0;
    ULONG problem = 0;
    const CONFIGRET cr = CM_Get_DevNode_Status(&status, &problem,
                                               matches[0].DevInst, 0);
    if (cr != CR_SUCCESS) {
        wprintf(L"CM_Get_DevNode_Status failed (CONFIGRET=%lu)\n",
                static_cast<unsigned long>(cr));
        return 2;
    }
    if ((status & DN_STARTED) != 0 && problem == 0) {
        wprintf(L"Driver is running\n");
        return 0;
    }
    wprintf(L"Device is not running (CM_PROB problem code=%lu, status=0x%08lX)\n",
            static_cast<unsigned long>(problem),
            static_cast<unsigned long>(status));
    return 2;
}

void PrintUsage() {
    wprintf(L"Usage:\n");
    wprintf(L"  devnode install <InfPath> <HardwareId>\n");
    wprintf(L"  devnode remove  <HardwareId>\n");
    wprintf(L"  devnode status  <HardwareId>\n");
}

}  // namespace

int wmain(int argc, wchar_t* argv[]) {
    // This production helper is dedicated to this exact product family.
    if (argc >= 3 && _wcsicmp(argv[argc-1], L"ROOT\\LisTalkAudio") == 0) {
        if (_wcsicmp(argv[1], L"install") == 0 && argc == 4) {
            return DoInstall(argv[2], argv[3]);
        }
        if (_wcsicmp(argv[1], L"uninstall") == 0 && argc == 4) {
            int r = DoRemove(argv[3]);
            if (r != 0 && r != 3010) return r;
            BOOL reboot = FALSE;
            // DiUninstallDriver is present across the supported Windows 11 builds.
            using UninstallFn = BOOL (WINAPI *)(HWND, LPCWSTR, DWORD, PBOOL);
            HMODULE nd = LoadLibraryExW(L"newdev.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
            if (!nd) return 4;
            auto raw = GetProcAddress(nd, "DiUninstallDriverW");
            UninstallFn uninstall = nullptr;
            static_assert(sizeof(raw) == sizeof(uninstall), "function pointer size");
            memcpy(&uninstall, &raw, sizeof(uninstall));
            if (!uninstall || !uninstall(nullptr, argv[2], 0, &reboot)) { PrintLastError(L"Remove signed package"); return 4; }
            return (r == 3010 || reboot) ? 3010 : 0;
        }
        if (_wcsicmp(argv[1], L"remove") == 0 && argc == 3) {
            return DoRemove(argv[2]);
        }
        if (_wcsicmp(argv[1], L"status") == 0 && argc == 3) {
            return DoStatus(argv[2]);
        }
    }
    PrintUsage();
    return 1;
}
