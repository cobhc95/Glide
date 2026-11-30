// 5.2.5 (GitHub issue #7): the reporter's Glide ended with an access violation "in no module" (execution in heap memory, typical of a
// call through a freed COM object or into JIT-compiled code such as the WARP rasteriser's) and nothing reached crash.log: the fault
// happened on a thread Glide does not own (a Windows Runtime pool thread, a WARP rasteriser thread, a COM / RPC thread), where no
// handler of Glide's runs.
//
// GlideInstallCrashCapture installs a process-wide unhandled-exception filter, chained to the one installed before it. On the first
// fatal exception on ANY thread it writes one line to %LOCALAPPDATA%\Glide\crash.log (exception code, faulting address, the module
// that contains it or "none", the access that faulted, the thread and whether it is one of Glide's) and a small minidump to
// %LOCALAPPDATA%\Glide\crash-dumps (the managed side keeps at most 3). Then the previous filter runs and Windows Error Reporting ends
// the process as before.
//
// What it does not change:
// - The GlideGuarded handlers (GlideGuard.h) catch survivable faults in decodes first; this filter only sees what nobody handled.
// - Managed exceptions: NativeAOT turns hardware faults in managed code into exceptions with its own vectored handler, and ends the
//   process for an unhandled managed exception with a fail-fast that bypasses unhandled-exception filters (Program.cs logs those).
// - Fail-fast exits (/GS, heap corruption reported by the heap) bypass the filter too; the decode journal (DecodeCrashGuard) covers
//   them.
//
// The work runs on a fresh helper thread (its own stack: the faulting thread may have overflowed its stack), with nothing from the
// heap except what the system calls allocate themselves; dbghelp is loaded when the filter is installed, never while crashing.
#include "GlideGuard.h"
#include <windows.h>
#include <dbghelp.h>
#include <cstdint>
#include <cstring>
#include <cwchar>

namespace
{
using MiniDumpWriteDumpFn = BOOL(WINAPI*)(HANDLE, DWORD, HANDLE, MINIDUMP_TYPE, PMINIDUMP_EXCEPTION_INFORMATION,
                                          PMINIDUMP_USER_STREAM_INFORMATION, PMINIDUMP_CALLBACK_INFORMATION);
using GetThreadDescriptionFn = HRESULT(WINAPI*)(HANDLE, PWSTR*);
using NtQueryInformationThreadFn = LONG(NTAPI*)(HANDLE, int, PVOID, ULONG, PULONG);
constexpr int kThreadQuerySetWin32StartAddress = 9;

wchar_t g_folder[MAX_PATH] = {};      // %LOCALAPPDATA%\Glide
wchar_t g_dumpFolder[MAX_PATH] = {};  // %LOCALAPPDATA%\Glide\crash-dumps
char g_version[48] = {};
LPTOP_LEVEL_EXCEPTION_FILTER g_previous = nullptr;
MiniDumpWriteDumpFn g_writeDump = nullptr;
GetThreadDescriptionFn g_getDescription = nullptr;
NtQueryInformationThreadFn g_queryThread = nullptr;
HMODULE g_exe = nullptr;
HMODULE g_self = nullptr;
volatile LONG g_installed = 0;
volatile LONG g_captured = 0;

struct Capture
{
    EXCEPTION_POINTERS* pointers;
    DWORD threadId;
    int guardDepth;
};

// ---- a fixed-size text buffer (no heap) ---------------------------------------------------------------------------------------
struct Text
{
    char data[2048];
    int length = 0;

    void Add(const char* text)
    {
        while (text && *text && length < static_cast<int>(sizeof(data)) - 1) data[length++] = *text++;
        data[length] = 0;
    }
    void AddWide(const wchar_t* text)
    {
        if (!text || !*text) return;
        const int room = static_cast<int>(sizeof(data)) - 1 - length;
        if (room <= 0) return;
        const int written = WideCharToMultiByte(CP_UTF8, 0, text, -1, data + length, room, nullptr, nullptr);
        if (written > 0) length += written - 1; // without its terminator
        data[length] = 0;
    }
    void AddHex(std::uint64_t value, int minDigits = 1)
    {
        char digits[17];
        int n = 0;
        do { digits[n++] = "0123456789ABCDEF"[value & 0xF]; value >>= 4; } while (value != 0 && n < 16);
        while (n < minDigits && n < 16) digits[n++] = '0';
        Add("0x");
        while (n > 0 && length < static_cast<int>(sizeof(data)) - 1) data[length++] = digits[--n];
        data[length] = 0;
    }
    void AddDecimal(std::uint64_t value, int minDigits = 1)
    {
        char digits[21];
        int n = 0;
        do { digits[n++] = static_cast<char>('0' + value % 10); value /= 10; } while (value != 0 && n < 20);
        while (n < minDigits && n < 20) digits[n++] = '0';
        while (n > 0 && length < static_cast<int>(sizeof(data)) - 1) data[length++] = digits[--n];
        data[length] = 0;
    }
};

const wchar_t* BaseName(const wchar_t* path)
{
    const wchar_t* name = wcsrchr(path, L'\\');
    return name ? name + 1 : path;
}

// The module containing `address` ("Glide.Native.dll+0x1234") or what the memory is ("none (heap, executable)").
void DescribeAddress(Text& text, std::uint64_t address)
{
    HMODULE module = nullptr;
    if (address != 0 && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                           reinterpret_cast<LPCWSTR>(address), &module) && module)
    {
        wchar_t full[MAX_PATH] = {};
        const DWORD length = GetModuleFileNameW(module, full, MAX_PATH);
        text.AddWide(length > 0 && length < MAX_PATH ? BaseName(full) : L"?");
        text.Add("+");
        text.AddHex(address - reinterpret_cast<std::uint64_t>(module));
        return;
    }
    MEMORY_BASIC_INFORMATION memory{};
    if (address == 0 || VirtualQuery(reinterpret_cast<LPCVOID>(address), &memory, sizeof(memory)) == 0 || memory.State != MEM_COMMIT)
    {
        text.Add("none (not mapped)");
        return;
    }
    const DWORD protect = memory.Protect & 0xFF;
    const bool executable = protect == PAGE_EXECUTE || protect == PAGE_EXECUTE_READ || protect == PAGE_EXECUTE_READWRITE ||
                            protect == PAGE_EXECUTE_WRITECOPY;
    text.Add(memory.Type == MEM_PRIVATE ? "none (heap" : memory.Type == MEM_MAPPED ? "none (mapped file" : "none (image, unlisted");
    text.Add(executable ? ", executable)" : ", not executable)");
}

void AddTimestamp(Text& text)
{
    SYSTEMTIME now{};
    GetSystemTime(&now);
    text.Add("[");
    text.AddDecimal(now.wYear, 4); text.Add("-"); text.AddDecimal(now.wMonth, 2); text.Add("-"); text.AddDecimal(now.wDay, 2);
    text.Add("T");
    text.AddDecimal(now.wHour, 2); text.Add(":"); text.AddDecimal(now.wMinute, 2); text.Add(":"); text.AddDecimal(now.wSecond, 2);
    text.Add("."); text.AddDecimal(now.wMilliseconds, 3); text.Add("Z]");
}

// Thread facts: where it started (module) and its name (managed threads carry Thread.Name as their description).
void DescribeThread(Text& text, DWORD threadId, int guardDepth)
{
    wchar_t startModule[MAX_PATH] = L"?";
    bool startsInGlide = false;
    wchar_t name[96] = {};
    const HANDLE thread = OpenThread(THREAD_QUERY_INFORMATION | THREAD_QUERY_LIMITED_INFORMATION, FALSE, threadId);
    if (thread)
    {
        void* start = nullptr;
        if (g_queryThread && g_queryThread(thread, kThreadQuerySetWin32StartAddress, &start, sizeof(start), nullptr) >= 0 && start)
        {
            HMODULE module = nullptr;
            if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                   static_cast<LPCWSTR>(start), &module) && module)
            {
                wchar_t full[MAX_PATH] = {};
                const DWORD length = GetModuleFileNameW(module, full, MAX_PATH);
                if (length > 0 && length < MAX_PATH) wcsncpy_s(startModule, BaseName(full), _TRUNCATE);
                startsInGlide = module == g_exe || module == g_self;
            }
            else wcsncpy_s(startModule, L"none", _TRUNCATE);
        }
        if (g_getDescription)
        {
            PWSTR description = nullptr;
            if (SUCCEEDED(g_getDescription(thread, &description)) && description)
            {
                wcsncpy_s(name, description, _TRUNCATE);
                LocalFree(description);
            }
        }
        CloseHandle(thread);
    }
    const bool named = wcsncmp(name, L"Glide", 5) == 0 || wcsncmp(name, L".NET", 4) == 0;
    text.Add(" thread=");
    text.AddDecimal(threadId);
    text.Add(" ours=");
    text.Add(guardDepth > 0 ? "yes (inside a Glide export)" : startsInGlide ? "yes (started by Glide)" : named ? "yes (named)" : "no");
    text.Add(" start=");
    text.AddWide(startModule);
    text.Add(" name=\"");
    text.AddWide(name);
    text.Add("\"");
}

void AppendToCrashLog(const Text& text)
{
    wchar_t path[MAX_PATH + 16] = {};
    if (swprintf_s(path, L"%s\\crash.log", g_folder) < 0) return;
    const HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS,
                                    FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return;
    DWORD written = 0;
    WriteFile(file, text.data, static_cast<DWORD>(text.length), &written, nullptr);
    FlushFileBuffers(file);
    CloseHandle(file);
}

// Writes the minidump; returns its path in `path` (empty when none was written).
bool WriteDump(const Capture& capture, wchar_t* path, size_t pathChars)
{
    path[0] = 0;
    if (!g_writeDump || !g_dumpFolder[0]) return false;
    SYSTEMTIME now{};
    GetSystemTime(&now);
    if (swprintf_s(path, pathChars, L"%s\\glide-%04u%02u%02u-%02u%02u%02u-%lu.dmp", g_dumpFolder, now.wYear, now.wMonth, now.wDay, now.wHour,
                   now.wMinute, now.wSecond, GetCurrentProcessId()) < 0)
        return false;
    const HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) { path[0] = 0; return false; }
    MINIDUMP_EXCEPTION_INFORMATION exception{};
    exception.ThreadId = capture.threadId;
    exception.ExceptionPointers = capture.pointers;
    exception.ClientPointers = FALSE;
    // Small: thread stacks, the module list (unloaded modules too: a fault "in no module" may be in a DLL that was unloaded).
    const auto type = static_cast<MINIDUMP_TYPE>(MiniDumpNormal | MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules);
    const BOOL ok = g_writeDump(GetCurrentProcess(), GetCurrentProcessId(), file, type, &exception, nullptr, nullptr);
    CloseHandle(file);
    if (!ok)
    {
        DeleteFileW(path);
        path[0] = 0;
    }
    return ok != FALSE;
}

void Report(const Capture& capture, bool withDump)
{
    const EXCEPTION_RECORD* record = capture.pointers ? capture.pointers->ExceptionRecord : nullptr;
    Text text;
    AddTimestamp(text);
    text.Add(" native_unhandled_exception");
    if (g_version[0]) { text.Add(" v"); text.Add(g_version); }
    text.Add("\r\n");
    text.Add("code=");
    text.AddHex(record ? record->ExceptionCode : 0, 8);
    const std::uint64_t address = record ? reinterpret_cast<std::uint64_t>(record->ExceptionAddress) : 0;
    text.Add(" address=");
    text.AddHex(address, 16);
    text.Add(" module=");
    DescribeAddress(text, address);
    if (record && record->ExceptionCode == EXCEPTION_ACCESS_VIOLATION && record->NumberParameters >= 2)
    {
        const ULONG_PTR access = record->ExceptionInformation[0];
        text.Add(access == 8 ? " access=execute" : access == 1 ? " access=write" : " access=read");
        text.Add(" target=");
        text.AddHex(record->ExceptionInformation[1], 16);
    }
    DescribeThread(text, capture.threadId, capture.guardDepth);
    wchar_t dump[MAX_PATH + 64] = {};
    if (withDump && WriteDump(capture, dump, sizeof(dump) / sizeof(dump[0])))
    {
        text.Add(" dump=");
        text.AddWide(BaseName(dump));
    }
    else text.Add(withDump ? " dump=failed" : " dump=none");
    text.Add("\r\n\r\n");
    AppendToCrashLog(text);
}

DWORD WINAPI ReportThread(LPVOID parameter)
{
    __try
    {
        Report(*static_cast<const Capture*>(parameter), true);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
    }
    return 0;
}

LONG WINAPI Filter(EXCEPTION_POINTERS* pointers)
{
    // Once per process: a second fault while reporting the first (or on another thread meanwhile) only goes on to the previous filter.
    if (InterlockedCompareExchange(&g_captured, 1, 0) == 0)
    {
        Capture capture{ pointers, GetCurrentThreadId(), g_glideGuardDepth };
        // A fresh thread with its own stack does the work; if the loader lock is held by this thread the helper cannot start, and the
        // wait ends after a bounded time instead of hanging the dying process.
        const HANDLE helper = CreateThread(nullptr, 256 * 1024, ReportThread, &capture, 0, nullptr);
        if (helper)
        {
            WaitForSingleObject(helper, 20000);
            CloseHandle(helper);
        }
        else
        {
            __try { Report(capture, false); }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
    }
    return g_previous ? g_previous(pointers) : EXCEPTION_CONTINUE_SEARCH;
}
} // namespace

// Installs the filter (once). `folder` is %LOCALAPPDATA%\Glide; `version` goes into the crash.log line. Returns 1 when installed.
extern "C" __declspec(dllexport) int __cdecl GlideInstallCrashCapture(const wchar_t* folder, const wchar_t* version)
{
    if (!folder || !*folder) return 0;
    if (InterlockedCompareExchange(&g_installed, 1, 0) != 0) return 1;
    wcsncpy_s(g_folder, folder, _TRUNCATE);
    if (swprintf_s(g_dumpFolder, L"%s\\crash-dumps", g_folder) < 0) g_dumpFolder[0] = 0;
    if (g_dumpFolder[0]) CreateDirectoryW(g_dumpFolder, nullptr);
    if (version) WideCharToMultiByte(CP_UTF8, 0, version, -1, g_version, static_cast<int>(sizeof(g_version)), nullptr, nullptr);
    g_version[sizeof(g_version) - 1] = 0;
    // Resolved now, not while crashing: loading a DLL in a crashing process can deadlock on the loader lock.
    if (const HMODULE dbghelp = LoadLibraryExW(L"dbghelp.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32))
        g_writeDump = reinterpret_cast<MiniDumpWriteDumpFn>(GetProcAddress(dbghelp, "MiniDumpWriteDump"));
    if (const HMODULE kernel = GetModuleHandleW(L"kernel32.dll"))
        g_getDescription = reinterpret_cast<GetThreadDescriptionFn>(GetProcAddress(kernel, "GetThreadDescription"));
    if (const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll"))
        g_queryThread = reinterpret_cast<NtQueryInformationThreadFn>(GetProcAddress(ntdll, "NtQueryInformationThread"));
    g_exe = GetModuleHandleW(nullptr);
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                       reinterpret_cast<LPCWSTR>(&GlideInstallCrashCapture), &g_self);
    g_previous = SetUnhandledExceptionFilter(Filter);
    return 1;
}

// Tests: what the crash line would say about an address (module + offset, or what kind of memory it is).
extern "C" __declspec(dllexport) int __cdecl GlideDescribeAddress(std::uint64_t address, char* buffer, std::uint32_t bufferBytes)
{
    if (!buffer || bufferBytes == 0) return 0;
    Text text;
    DescribeAddress(text, address);
    const std::uint32_t count = static_cast<std::uint32_t>(text.length) < bufferBytes - 1 ? static_cast<std::uint32_t>(text.length) : bufferBytes - 1;
    memcpy(buffer, text.data, count);
    buffer[count] = 0;
    return static_cast<int>(count);
}
