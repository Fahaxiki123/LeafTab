#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <sddl.h>
#include <bcrypt.h>
#include <objbase.h>
#include <cstdio>
#include <new>
#include <string>
#include <vector>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "bcrypt.lib")

namespace {

// {1f849cce-2546-4b9f-b03e-4004781bdc40} CLSID_ExplorerLauncher (explorerframe.dll)
static const GUID CLSID_ExplorerLauncher_Win =
    { 0x1f849cce, 0x2546, 0x4b9f, { 0xb0, 0x3e, 0x40, 0x04, 0x78, 0x1b, 0xdc, 0x40 } };

// {9b25c299-03b6-4a14-827d-095485d0c022} IID_IExplorerLauncher (explorer.exe -> explorerframe.dll)
static const GUID IID_IExplorerLauncher_Win =
    { 0x9b25c299, 0x03b6, 0x4a14, { 0x82, 0x7d, 0x09, 0x54, 0x85, 0xd0, 0xc0, 0x22 } };

// Flags parsed by explorer.exe ParseCmdLine (verified on Win10/Win11):
//   0x01 = /N, 0x04 = /SELECT, 0x08 = /E, 0x10 = /EXPAND
static constexpr DWORD kExplorerFlagSelect = 0x04;

static volatile LONG g_moduleRefCount = 0;
static SRWLOCK g_realFrameLock = SRWLOCK_INIT;
static HMODULE g_realExplorerFrame = nullptr;

using DllGetClassObjectFn = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, LPVOID*);
using DllCanUnloadNowFn = HRESULT(STDAPICALLTYPE*)();

static HMODULE GetRealExplorerFrame() {
    AcquireSRWLockShared(&g_realFrameLock);
    HMODULE mod = g_realExplorerFrame;
    ReleaseSRWLockShared(&g_realFrameLock);
    if (mod) return mod;

    AcquireSRWLockExclusive(&g_realFrameLock);
    if (!g_realExplorerFrame) {
        wchar_t sysDir[MAX_PATH] = {};
        UINT len = GetSystemDirectoryW(sysDir, MAX_PATH);
        if (len > 0 && len < MAX_PATH - 32) {
            std::wstring fullPath(sysDir, len);
            if (fullPath.back() != L'\\') fullPath.push_back(L'\\');
            fullPath += L"explorerframe.dll";
            g_realExplorerFrame = LoadLibraryExW(fullPath.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        }
    }
    mod = g_realExplorerFrame;
    ReleaseSRWLockExclusive(&g_realFrameLock);
    return mod;
}

static HRESULT CallRealDllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    HMODULE mod = GetRealExplorerFrame();
    if (!mod) return CLASS_E_CLASSNOTAVAILABLE;
    auto fn = reinterpret_cast<DllGetClassObjectFn>(GetProcAddress(mod, "DllGetClassObject"));
    if (!fn) return CLASS_E_CLASSNOTAVAILABLE;
    return fn(rclsid, riid, ppv);
}

static bool EqualsOrdinalIgnoreCase(const std::wstring& a, const wchar_t* b) {
    return CompareStringOrdinal(a.c_str(), static_cast<int>(a.size()), b, -1, TRUE) == CSTR_EQUAL;
}

static bool ContainsOrdinalIgnoreCase(const std::wstring& haystack, const wchar_t* needle) {
    if (!needle || !*needle) return false;
    size_t nlen = wcslen(needle);
    if (haystack.size() < nlen) return false;
    for (size_t i = 0; i + nlen <= haystack.size(); ++i) {
        if (CompareStringOrdinal(haystack.c_str() + i, static_cast<int>(nlen), needle, static_cast<int>(nlen), TRUE) == CSTR_EQUAL) {
            return true;
        }
    }
    return false;
}

static bool StartsWithOrdinalIgnoreCase(const std::wstring& s, const wchar_t* prefix) {
    size_t plen = wcslen(prefix);
    if (s.size() < plen) return false;
    return CompareStringOrdinal(s.c_str(), static_cast<int>(plen), prefix, static_cast<int>(plen), TRUE) == CSTR_EQUAL;
}

static bool EndsWithOrdinalIgnoreCase(const std::wstring& s, const wchar_t* suffix) {
    size_t slen = wcslen(suffix);
    if (s.size() < slen) return false;
    return CompareStringOrdinal(s.c_str() + (s.size() - slen), static_cast<int>(slen), suffix, static_cast<int>(slen), TRUE) == CSTR_EQUAL;
}

static std::wstring GetProcessImagePathByPid(DWORD pid) {
    std::wstring result;
    HANDLE hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!hProc) return result;
    DWORD cap = 512;
    for (int attempt = 0; attempt < 4; ++attempt) {
        std::vector<wchar_t> buf(cap);
        DWORD size = cap;
        if (QueryFullProcessImageNameW(hProc, 0, buf.data(), &size)) {
            result.assign(buf.data(), size);
            break;
        }
        if (GetLastError() != ERROR_INSUFFICIENT_BUFFER) break;
        cap *= 2;
    }
    CloseHandle(hProc);
    return result;
}

static std::wstring GetCurrentProcessImagePath() {
    std::vector<wchar_t> buf(512);
    for (int attempt = 0; attempt < 4; ++attempt) {
        DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
        if (len == 0) return {};
        if (len < buf.size() - 1) return std::wstring(buf.data(), len);
        buf.resize(buf.size() * 2);
    }
    return {};
}

static std::wstring NormalizePathForCompare(const std::wstring& path) {
    if (path.empty()) return {};
    DWORD needed = GetFullPathNameW(path.c_str(), 0, nullptr, nullptr);
    std::wstring full = path;
    if (needed > 0 && needed < 32768) {
        std::vector<wchar_t> buf(needed + 1);
        DWORD len = GetFullPathNameW(path.c_str(), needed + 1, buf.data(), nullptr);
        if (len > 0 && len <= needed) full.assign(buf.data(), len);
    }
    while (full.size() > 3 && (full.back() == L'\\' || full.back() == L'/')) {
        full.pop_back();
    }
    return full;
}

static bool PathsEqual(const std::wstring& a, const std::wstring& b) {
    if (a.empty() || b.empty()) return false;
    std::wstring na = NormalizePathForCompare(a);
    std::wstring nb = NormalizePathForCompare(b);
    return CompareStringOrdinal(na.c_str(), static_cast<int>(na.size()), nb.c_str(), static_cast<int>(nb.size()), TRUE) == CSTR_EQUAL;
}

static void WriteDiagnosticEvent(const char* eventName) {
    wchar_t localAppData[MAX_PATH] = {};
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH) == 0) return;

    std::wstring logDir(localAppData);
    if (!logDir.empty() && logDir.back() != L'\\') logDir.push_back(L'\\');
    logDir += L"LeafTab\\logs";
    CreateDirectoryW((std::wstring(localAppData) + L"\\LeafTab").c_str(), nullptr);
    CreateDirectoryW(logDir.c_str(), nullptr);

    std::wstring logPath = logDir + L"\\diagnostic.log";
    HANDLE hFile = CreateFileW(logPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (hFile == INVALID_HANDLE_VALUE) return;

    SYSTEMTIME st = {};
    GetSystemTime(&st);
    char line[256] = {};
    int n = std::snprintf(line, sizeof(line), "%04u-%02u-%02uT%02u:%02u:%02u.%03u0000Z %s  \r\n",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, eventName);
    if (n > 0) {
        DWORD written = 0;
        WriteFile(hFile, line, static_cast<DWORD>(n), &written, nullptr);
    }
    CloseHandle(hFile);
}

static bool ReadRegistryString(HKEY root, const wchar_t* subKey, const wchar_t* valueName, std::wstring& out) {
    out.clear();
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(root, subKey, 0, KEY_READ, &hKey) != ERROR_SUCCESS) return false;
    DWORD type = 0;
    DWORD bytes = 0;
    LONG rc = RegQueryValueExW(hKey, valueName, nullptr, &type, nullptr, &bytes);
    if (rc == ERROR_SUCCESS && (type == REG_SZ || type == REG_EXPAND_SZ) && bytes >= sizeof(wchar_t)) {
        std::vector<wchar_t> buf((bytes / sizeof(wchar_t)) + 2, 0);
        if (RegQueryValueExW(hKey, valueName, nullptr, &type, reinterpret_cast<LPBYTE>(buf.data()), &bytes) == ERROR_SUCCESS) {
            out.assign(buf.data());
            RegCloseKey(hKey);
            return true;
        }
    }
    RegCloseKey(hKey);
    return false;
}

static bool ExtractLeadingQuotedPath(const std::wstring& cmd, std::wstring& outPath) {
    outPath.clear();
    size_t start = 0;
    while (start < cmd.size() && (cmd[start] == L' ' || cmd[start] == L'\t')) ++start;
    if (start >= cmd.size() || cmd[start] != L'"') return false;
    size_t end = cmd.find(L'"', start + 1);
    if (end == std::wstring::npos || end <= start + 1) return false;
    outPath = cmd.substr(start + 1, end - start - 1);
    return !outPath.empty();
}

static bool TryResolveEnabledLeafTabExe(std::wstring& outExePath) {
    outExePath.clear();
    std::wstring defVerb;
    if (!ReadRegistryString(HKEY_CURRENT_USER, L"Software\\Classes\\Directory\\shell", nullptr, defVerb)) return false;
    if (!EqualsOrdinalIgnoreCase(defVerb, L"LeafTabOpen")) return false;

    std::wstring managed;
    if (!ReadRegistryString(HKEY_CURRENT_USER, L"Software\\Classes\\Directory\\shell\\LeafTabOpen", L"LeafTabManaged", managed)) return false;
    if (managed != L"1") return false;

    std::wstring cmd;
    if (!ReadRegistryString(HKEY_CURRENT_USER, L"Software\\Classes\\Directory\\shell\\LeafTabOpen\\command", nullptr, cmd)) return false;

    std::wstring delegateClsid;
    if (!ReadRegistryString(HKEY_CURRENT_USER, L"Software\\Classes\\Directory\\shell\\LeafTabOpen\\command", L"DelegateExecute", delegateClsid)) return false;
    if (!EqualsOrdinalIgnoreCase(delegateClsid, L"{8E4C7A29-3D51-4F82-9B14-6A5E20C91D73}")) return false;

    if (!ExtractLeadingQuotedPath(cmd, outExePath)) return false;
    DWORD attrs = GetFileAttributesW(outExePath.c_str());
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

static bool IsCurrentProcessLeafTab(const std::wstring& leafTabExe) {
    std::wstring self = GetCurrentProcessImagePath();
    if (self.empty()) return false;
    if (PathsEqual(self, leafTabExe)) return true;
    const wchar_t* name = PathFindFileNameW(self.c_str());
    return name && CompareStringOrdinal(name, -1, L"LeafTab.exe", -1, TRUE) == CSTR_EQUAL;
}

static bool IsSystemAppletParsingName(const std::wstring& parsing) {
    if (parsing.empty()) return false;
    if (StartsWithOrdinalIgnoreCase(parsing, L"ms-settings:") ||
        StartsWithOrdinalIgnoreCase(parsing, L"http:") ||
        StartsWithOrdinalIgnoreCase(parsing, L"https:") ||
        StartsWithOrdinalIgnoreCase(parsing, L"shell:AppsFolder") ||
        EndsWithOrdinalIgnoreCase(parsing, L".cpl")) {
        return true;
    }
    static const wchar_t* const kSystemGuids[] = {
        L"26EE0668-A00A-44D7-9371-BEB064C98683", // Control Panel Category
        L"21EC2020-3AEA-1069-A2DD-08002B30309D", // Control Panel All Items
        L"5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0", // Control Panel
        L"7007ACC7-3202-11D1-AAD2-00805FC1270E", // Network Connections
        L"992CFFA0-F557-101A-88EC-00DD010CCC48", // Network Connections
        L"A8A91A66-3A7D-4424-8D24-04E180695C7A", // Devices and Printers
        L"2227A280-3AEA-1069-A2DE-08002B30309D", // Printers
        L"D20EA4E1-3957-11D2-A40B-0C5020524153", // Administrative Tools
        L"ED7BA470-8E54-465E-825C-99712043E01C", // All Tasks (GodMode)
        L"BD84B380-8CA2-1069-AB1D-08000948F534", // Fonts
        L"0DF44EAA-FF21-4412-828E-260A8728E7F1", // Taskbar Settings
        L"4234d49b-0245-4df3-b780-3893943456e1", // Applications Folder
    };
    for (const wchar_t* guid : kSystemGuids) {
        if (ContainsOrdinalIgnoreCase(parsing, guid)) return true;
    }
    return false;
}

static bool GetPidlDisplayName(PCIDLIST_ABSOLUTE pidl, SIGDN sigdn, std::wstring& out) {
    out.clear();
    if (!pidl) return false;
    PWSTR raw = nullptr;
    if (FAILED(SHGetNameFromIDList(pidl, sigdn, &raw)) || !raw) return false;
    out.assign(raw);
    CoTaskMemFree(raw);
    return !out.empty();
}

static bool IsDriveRootPath(const std::wstring& path) {
    return path.size() == 3 &&
        ((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) &&
        path[1] == L':' &&
        (path[2] == L'\\' || path[2] == L'/');
}

static bool IsOrdinaryFileSystemPath(const std::wstring& path) {
    if (path.size() >= 3 &&
        ((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) &&
        path[1] == L':' && path[2] == L'\\') {
        return true;
    }
    if (path.size() >= 3 && path[0] == L'\\' && path[1] == L'\\' && path[2] != L'?' && path[2] != L'.') {
        return true;
    }
    return false;
}

static void SplitParentAndLeaf(const std::wstring& itemPath, std::wstring& outFolder, std::wstring& outLeaf) {
    outFolder.clear();
    outLeaf.clear();
    std::wstring trimmed = itemPath;
    if (!IsDriveRootPath(trimmed)) {
        while (!trimmed.empty() && (trimmed.back() == L'\\' || trimmed.back() == L'/')) {
            trimmed.pop_back();
        }
    }
    if (IsDriveRootPath(trimmed)) {
        outFolder = trimmed;
        return;
    }
    size_t slash = trimmed.find_last_of(L"\\/");
    if (slash == std::wstring::npos || slash == 0) {
        outFolder = trimmed;
        return;
    }
    // Avoid splitting UNC share root \\server\share into invalid parent \\server
    if (trimmed.size() > 2 && trimmed[0] == L'\\' && trimmed[1] == L'\\') {
        size_t serverEnd = trimmed.find(L'\\', 2);
        if (serverEnd == std::wstring::npos || slash <= serverEnd) {
            outFolder = trimmed;
            return;
        }
    }
    outFolder = trimmed.substr(0, slash);
    outLeaf = trimmed.substr(slash + 1);
    if (outFolder.size() == 2 &&
        ((outFolder[0] >= L'A' && outFolder[0] <= L'Z') || (outFolder[0] >= L'a' && outFolder[0] <= L'z')) &&
        outFolder[1] == L':') {
        outFolder.push_back(L'\\');
    }
}

static std::string WideToUtf8(const std::wstring& s) {
    if (s.empty()) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), needed, nullptr, nullptr);
    return out;
}

static std::string Base64Encode(const std::string& input) {
    static const char kTable[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    std::string out;
    out.reserve(((input.size() + 2) / 3) * 4);
    for (size_t pos = 0; pos < input.size(); pos += 3) {
        size_t chunk = input.size() - pos;
        unsigned int b0 = static_cast<unsigned char>(input[pos]);
        unsigned int b1 = (chunk > 1) ? static_cast<unsigned char>(input[pos + 1]) : 0;
        unsigned int b2 = (chunk > 2) ? static_cast<unsigned char>(input[pos + 2]) : 0;
        unsigned int triple = (b0 << 16) | (b1 << 8) | b2;
        out.push_back(kTable[(triple >> 18) & 0x3F]);
        out.push_back(kTable[(triple >> 12) & 0x3F]);
        out.push_back((chunk > 1) ? kTable[(triple >> 6) & 0x3F] : '=');
        out.push_back((chunk > 2) ? kTable[triple & 0x3F] : '=');
    }
    return out;
}

static bool ComputePipeName(std::wstring& outPipeName) {
    outPipeName.clear();
    HANDLE hToken = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &hToken)) return false;

    DWORD len = 0;
    GetTokenInformation(hToken, TokenUser, nullptr, 0, &len);
    if (len == 0) {
        CloseHandle(hToken);
        return false;
    }
    std::vector<BYTE> buf(len);
    if (!GetTokenInformation(hToken, TokenUser, buf.data(), len, &len)) {
        CloseHandle(hToken);
        return false;
    }
    CloseHandle(hToken);

    auto* user = reinterpret_cast<TOKEN_USER*>(buf.data());
    LPWSTR sidStr = nullptr;
    if (!ConvertSidToStringSidW(user->User.Sid, &sidStr) || !sidStr) return false;

    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);

    std::wstring userKey(sidStr);
    LocalFree(sidStr);
    userKey.push_back(L':');
    userKey += std::to_wstring(sessionId);

    // Match SingleInstanceService.ComputeShortSha256Hex: ToUpperInvariant -> UTF-8 -> SHA-256 -> first 8 bytes lower hex
    for (wchar_t& ch : userKey) {
        if (ch >= L'a' && ch <= L'z') ch = static_cast<wchar_t>(ch - L'a' + L'A');
    }
    std::string utf8 = WideToUtf8(userKey);

    BCRYPT_ALG_HANDLE hAlg = nullptr;
    BCRYPT_HASH_HANDLE hHash = nullptr;
    BYTE hash[32] = {};
    if (BCryptOpenAlgorithmProvider(&hAlg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) != 0) return false;
    NTSTATUS st = BCryptCreateHash(hAlg, &hHash, nullptr, 0, nullptr, 0, 0);
    if (st == 0) {
        st = BCryptHashData(hHash, reinterpret_cast<PUCHAR>(utf8.data()), static_cast<ULONG>(utf8.size()), 0);
    }
    if (st == 0) {
        st = BCryptFinishHash(hHash, hash, sizeof(hash), 0);
    }
    if (hHash) BCryptDestroyHash(hHash);
    BCryptCloseAlgorithmProvider(hAlg, 0);
    if (st != 0) return false;

    static const wchar_t kHex[] = L"0123456789abcdef";
    std::wstring hex(16, L'0');
    for (int i = 0; i < 8; ++i) {
        hex[i * 2] = kHex[(hash[i] >> 4) & 0xF];
        hex[i * 2 + 1] = kHex[hash[i] & 0xF];
    }

    outPipeName = L"\\\\.\\pipe\\LeafTab.SingleInstance.Pipe." + hex;
    return true;
}

static bool TryDeliverViaNamedPipe(const std::wstring& leafTabExe, const std::wstring& folderPath, const std::wstring& selectName) {
    std::wstring pipePath;
    if (!ComputePipeName(pipePath)) return false;

    HANDLE hPipe = INVALID_HANDLE_VALUE;
    for (int attempt = 0; attempt < 4; ++attempt) {
        hPipe = CreateFileW(pipePath.c_str(), GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
        if (hPipe != INVALID_HANDLE_VALUE) break;
        DWORD err = GetLastError();
        if (err == ERROR_PIPE_BUSY) {
            WaitNamedPipeW(pipePath.c_str(), 120);
            continue;
        }
        return false;
    }
    if (hPipe == INVALID_HANDLE_VALUE) return false;

    ULONG serverPid = 0;
    bool pidOk = GetNamedPipeServerProcessId(hPipe, &serverPid) != FALSE && serverPid != 0;
    if (!pidOk) {
        CloseHandle(hPipe);
        return false;
    }

    std::wstring serverExe = GetProcessImagePathByPid(serverPid);
    if (!PathsEqual(serverExe, leafTabExe)) {
        CloseHandle(hPipe);
        return false;
    }

    // Transfer foreground activation permission from explorer.exe directly to LeafTab.exe.
    AllowSetForegroundWindow(serverPid);

    std::string payload = "LEAFTAB_IPC_V1\nTARGET|";
    payload += Base64Encode(WideToUtf8(folderPath));
    payload += "|";
    payload += Base64Encode(WideToUtf8(selectName));
    payload += "|\n";

    DWORD totalWritten = 0;
    bool writeOk = true;
    while (totalWritten < payload.size()) {
        DWORD chunk = 0;
        if (!WriteFile(hPipe, payload.data() + totalWritten,
            static_cast<DWORD>(payload.size() - totalWritten), &chunk, nullptr) || chunk == 0) {
            writeOk = false;
            break;
        }
        totalWritten += chunk;
    }
    if (writeOk) {
        FlushFileBuffers(hPipe);
    }
    CloseHandle(hPipe);
    return writeOk;
}

static std::wstring EscapeCommandLineArg(const std::wstring& arg) {
    // Standard Windows CommandLineToArgvW quoting (handles trailing backslashes like D:\)
    std::wstring out;
    out.push_back(L'"');
    size_t backslashes = 0;
    for (wchar_t ch : arg) {
        if (ch == L'\\') {
            ++backslashes;
        } else if (ch == L'"') {
            out.append(backslashes * 2 + 1, L'\\');
            out.push_back(L'"');
            backslashes = 0;
        } else {
            if (backslashes > 0) {
                out.append(backslashes, L'\\');
                backslashes = 0;
            }
            out.push_back(ch);
        }
    }
    if (backslashes > 0) {
        out.append(backslashes * 2, L'\\');
    }
    out.push_back(L'"');
    return out;
}

static bool TryLaunchLeafTabProcess(const std::wstring& leafTabExe, const std::wstring& folderPath, const std::wstring& selectName) {
    std::wstring cmdLine = EscapeCommandLineArg(leafTabExe);
    cmdLine.push_back(L' ');
    if (!selectName.empty()) {
        std::wstring fullItem = folderPath;
        if (!fullItem.empty() && fullItem.back() != L'\\') fullItem.push_back(L'\\');
        fullItem += selectName;
        cmdLine += L"/select,";
        cmdLine += EscapeCommandLineArg(fullItem);
    } else {
        cmdLine += EscapeCommandLineArg(folderPath);
    }

    std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
    mutableCmd.push_back(L'\0');

    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = {};
    if (!CreateProcessW(leafTabExe.c_str(), mutableCmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
        return false;
    }
    AllowSetForegroundWindow(pi.dwProcessId);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return true;
}

static bool DirectoryExists(const std::wstring& path) {
    if (path.empty()) return false;
    DWORD attrs = GetFileAttributesW(path.c_str());
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

static bool TryBuildInterceptTarget(PCIDLIST_ABSOLUTE pidlTarget, DWORD dwFlags, int nCmdShow,
    std::wstring& outFolder, std::wstring& outSelect) {
    outFolder.clear();
    outSelect.clear();

    if (nCmdShow == SW_HIDE) return false;
    if (GetSystemMetrics(SM_CLEANBOOT) != 0) return false;

    wchar_t bypassEnv[16] = {};
    if (GetEnvironmentVariableW(L"LEAFTAB_BYPASS_EXPLORER_BRIDGE", bypassEnv, 16) > 0 && bypassEnv[0] == L'1') {
        return false;
    }

    // Bare explorer.exe launch (no target PIDL): only intercept when desktop shell is alive and not /LOADSAVEDWINDOWS.
    if (!pidlTarget) {
        if (!FindWindowW(L"Shell_TrayWnd", nullptr)) return false;
        const wchar_t* rawCmd = GetCommandLineW();
        if (rawCmd) {
            std::wstring cmd(rawCmd);
            if (ContainsOrdinalIgnoreCase(cmd, L"/LOADSAVEDWINDOWS") ||
                ContainsOrdinalIgnoreCase(cmd, L"/FACTORY") ||
                ContainsOrdinalIgnoreCase(cmd, L"-Embedding")) {
                return false;
            }
        }
        outFolder = L"\x6B64\x7535\x8111"; // This PC (zh-CN alias)
        return true;
    }

    // Fast path: check SIGDN_FILESYSPATH first so ordinary local/UNC paths skip a second SHGetNameFromIDList call.
    std::wstring fsPath;
    bool hasFsPath = GetPidlDisplayName(pidlTarget, SIGDN_FILESYSPATH, fsPath) && IsOrdinaryFileSystemPath(fsPath);
    bool isSelect = (dwFlags & kExplorerFlagSelect) != 0;

    if (hasFsPath) {
        if (EndsWithOrdinalIgnoreCase(fsPath, L".cpl")) return false;
        if (isSelect) {
            SplitParentAndLeaf(fsPath, outFolder, outSelect);
            return DirectoryExists(outFolder);
        }
        if (DirectoryExists(fsPath)) {
            outFolder = fsPath;
            return true;
        }
        // Regular files (e.g., explorer.exe "foo.exe" or "doc.pdf") without /select must pass through natively.
        return false;
    }

    if (isSelect) return false;

    std::wstring parsing;
    GetPidlDisplayName(pidlTarget, SIGDN_DESKTOPABSOLUTEPARSING, parsing);
    if (IsSystemAppletParsingName(parsing)) return false;

    // Known browsable root namespaces supported directly by LeafTab
    if (ContainsOrdinalIgnoreCase(parsing, L"52205fd8-5dfb-447d-801a-d0b52f2e83e1") || // File Explorer Launcher
        ContainsOrdinalIgnoreCase(parsing, L"20D04FE0-3AEA-1069-A2D8-08002B30309D")) { // This PC
        outFolder = L"\x6B64\x7535\x8111"; // This PC (zh-CN alias)
        return true;
    }
    if (ContainsOrdinalIgnoreCase(parsing, L"645FF040-5081-101B-9F08-00AA002F954E")) { // Recycle Bin
        outFolder = parsing;
        return true;
    }

    return false;
}

struct IExplorerLauncherInternal : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE ShowWindow(
        REFCLSID clsidHost,
        PCIDLIST_ABSOLUTE pidlTarget,
        DWORD dwFlags,
        void* pUnk4,
        int nCmdShow,
        void* pUnk6,
        void* pUnk7,
        void* pUnk8) = 0;

    virtual HRESULT STDMETHODCALLTYPE ShowWindowEx(
        void* pArg1,
        DWORD dwArg2,
        void* pArg3,
        DWORD dwArg4) = 0;
};

class BridgeExplorerLauncher final : public IExplorerLauncherInternal {
public:
    explicit BridgeExplorerLauncher(IUnknown* innerUnk)
        : m_refCount(1), m_innerUnk(innerUnk), m_innerLauncher(nullptr) {
        InterlockedIncrement(&g_moduleRefCount);
        if (m_innerUnk) {
            m_innerUnk->AddRef();
            m_innerUnk->QueryInterface(IID_IExplorerLauncher_Win, reinterpret_cast<void**>(&m_innerLauncher));
        }
    }

    ~BridgeExplorerLauncher() {
        if (m_innerLauncher) {
            m_innerLauncher->Release();
            m_innerLauncher = nullptr;
        }
        if (m_innerUnk) {
            m_innerUnk->Release();
            m_innerUnk = nullptr;
        }
        InterlockedDecrement(&g_moduleRefCount);
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IExplorerLauncher_Win)) {
            *ppv = static_cast<IExplorerLauncherInternal*>(this);
            AddRef();
            return S_OK;
        }
        if (m_innerUnk) {
            return m_innerUnk->QueryInterface(riid, ppv);
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        ULONG c = static_cast<ULONG>(InterlockedDecrement(&m_refCount));
        if (c == 0) delete this;
        return c;
    }

    HRESULT STDMETHODCALLTYPE ShowWindow(
        REFCLSID clsidHost,
        PCIDLIST_ABSOLUTE pidlTarget,
        DWORD dwFlags,
        void* pUnk4,
        int nCmdShow,
        void* pUnk6,
        void* pUnk7,
        void* pUnk8) override {
        std::wstring leafTabExe;
        if (TryResolveEnabledLeafTabExe(leafTabExe) && !IsCurrentProcessLeafTab(leafTabExe)) {
            std::wstring folderPath;
            std::wstring selectName;
            if (TryBuildInterceptTarget(pidlTarget, dwFlags, nCmdShow, folderPath, selectName)) {
                if (TryDeliverViaNamedPipe(leafTabExe, folderPath, selectName)) {
                    WriteDiagnosticEvent("explorer-bridge-intercepted-pipe");
                    return S_OK;
                }
                if (TryLaunchLeafTabProcess(leafTabExe, folderPath, selectName)) {
                    WriteDiagnosticEvent("explorer-bridge-intercepted-launch");
                    return S_OK;
                }
                WriteDiagnosticEvent("explorer-bridge-delivery-failed-passthrough");
            }
        }

        if (m_innerLauncher) {
            return m_innerLauncher->ShowWindow(clsidHost, pidlTarget, dwFlags, pUnk4, nCmdShow, pUnk6, pUnk7, pUnk8);
        }
        return E_FAIL;
    }

    HRESULT STDMETHODCALLTYPE ShowWindowEx(
        void* pArg1,
        DWORD dwArg2,
        void* pArg3,
        DWORD dwArg4) override {
        if (m_innerLauncher) {
            return m_innerLauncher->ShowWindowEx(pArg1, dwArg2, pArg3, dwArg4);
        }
        return E_NOTIMPL;
    }

private:
    volatile LONG m_refCount;
    IUnknown* m_innerUnk;
    IExplorerLauncherInternal* m_innerLauncher;
};

class BridgeClassFactory final : public IClassFactory {
public:
    explicit BridgeClassFactory(IClassFactory* innerFactory)
        : m_refCount(1), m_innerFactory(innerFactory) {
        InterlockedIncrement(&g_moduleRefCount);
        if (m_innerFactory) m_innerFactory->AddRef();
    }

    ~BridgeClassFactory() {
        if (m_innerFactory) {
            m_innerFactory->Release();
            m_innerFactory = nullptr;
        }
        InterlockedDecrement(&g_moduleRefCount);
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory)) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        if (m_innerFactory) {
            return m_innerFactory->QueryInterface(riid, ppv);
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        ULONG c = static_cast<ULONG>(InterlockedDecrement(&m_refCount));
        if (c == 0) delete this;
        return c;
    }

    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (pUnkOuter != nullptr) return CLASS_E_NOAGGREGATION;
        if (!m_innerFactory) return CLASS_E_CLASSNOTAVAILABLE;

        IUnknown* innerUnk = nullptr;
        HRESULT hr = m_innerFactory->CreateInstance(nullptr, IID_IUnknown, reinterpret_cast<void**>(&innerUnk));
        if (FAILED(hr) || !innerUnk) return hr;

        auto* wrapper = new (std::nothrow) BridgeExplorerLauncher(innerUnk);
        innerUnk->Release();
        if (!wrapper) return E_OUTOFMEMORY;

        hr = wrapper->QueryInterface(riid, ppv);
        wrapper->Release();
        return hr;
    }

    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override {
        if (fLock) InterlockedIncrement(&g_moduleRefCount);
        else InterlockedDecrement(&g_moduleRefCount);
        return m_innerFactory ? m_innerFactory->LockServer(fLock) : S_OK;
    }

private:
    volatile LONG m_refCount;
    IClassFactory* m_innerFactory;
};

} // namespace

extern "C" HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;

    if (!IsEqualCLSID(rclsid, CLSID_ExplorerLauncher_Win)) {
        return CallRealDllGetClassObject(rclsid, riid, ppv);
    }

    IClassFactory* innerFactory = nullptr;
    HRESULT hr = CallRealDllGetClassObject(rclsid, IID_IClassFactory, reinterpret_cast<void**>(&innerFactory));
    if (FAILED(hr) || !innerFactory) return hr;

    auto* factory = new (std::nothrow) BridgeClassFactory(innerFactory);
    innerFactory->Release();
    if (!factory) return E_OUTOFMEMORY;

    hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

extern "C" HRESULT STDAPICALLTYPE DllCanUnloadNow() {
    if (g_moduleRefCount > 0) return S_FALSE;
    HMODULE mod = GetRealExplorerFrame();
    if (mod) {
        auto fn = reinterpret_cast<DllCanUnloadNowFn>(GetProcAddress(mod, "DllCanUnloadNow"));
        if (fn && fn() != S_OK) return S_FALSE;
    }
    return S_OK;
}

BOOL WINAPI DllMain(HINSTANCE hInstance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hInstance);
    }
    return TRUE;
}
