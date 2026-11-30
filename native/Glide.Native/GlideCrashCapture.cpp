// 5.2.5 (GitHub issue #7): the reporter's Glide ended with an access violation "in no module" (execution in heap memory, typical of a
// call through a freed COM object or into JIT-compiled code such as the WARP rasteriser's) and nothing reached crash.log: the fault
// happened on a thread Glide does not own (a Windows Runtime pool thread, a WARP rasteriser thread, a COM / RPC thread), where no
// handler of Glide's runs.
//
// GlideInstallCrashCapture installs, once per process:
// - a process-wide unhandled-exception filter, chained to the one installed before it. On the first fatal exception on ANY thread
//   the crashing thread writes one short line to %LOCALAPPDATA%\Glide\crash.log itself ("native_unhandled_exception": code, address,
//   what memory the address is in, the access and target, the thread, PDF engine state), then the reporter thread writes a detailed
//   line ("native_crash_details": the module of the address and of the target, the thread's start module and name) and a minidump
//   to %LOCALAPPDATA%\Glide\crash-dumps (the managed side keeps at most 3). Then the previous filter runs and Windows Error Reporting
//   ends the process as before.
// - 5.2.6: a first-chance vectored exception handler (first in the chain). It never handles anything (always CONTINUE_SEARCH). For
//   an access violation, an illegal / privileged instruction or 0xC0000409 whose instruction pointer is in no loaded image, or an
//   execute (DEP) access violation, it writes a "first_chance_fault" line and a dump once per process: such a fault is what the
//   reporter's Windows log showed, and a runtime that ends the process with a fail-fast (NativeAOT's handling of an unhandled
//   managed exception, a damaged stack) never reaches the unhandled-exception filter. A fault a Glide guard is about to recover
//   from (inside a guarded export, a survivable code) is only noted once as "first_chance_fault_guarded" (no dump): the guard
//   reports it itself. Only execution in no module and DEP faults get a dump; a 0xC0000409 inside a module gets the line only. Faults in Glide.exe's own (managed) code are ignored: NativeAOT turns them into managed exceptions.
// - 5.2.6: the reporter thread is started here and waits for work; it is never created while crashing (a crash during DLL load or
//   unload holds the loader lock, and a thread created then never starts, so nothing was written).
//
// What it does not change:
// - The GlideGuarded handlers (GlideGuard.h) catch survivable faults in decodes first; a PDF engine fault they recover from is
//   reported through GlideReportRecoveredFault (a line only, never a dump or a wait: the process lives on).
// - Fail-fast exits (/GS, CFG, heap corruption reported by the heap, __fastfail) bypass every handler; WER LocalDumps (written by
//   Setup, 5.2.6) and the decode journal (DecodeCrashGuard) cover those.
//
// The crashing thread only formats into a fixed buffer on its stack, classifies addresses with VirtualQuery (a system call, no lock)
// and appends to crash.log through NtCreateFile with a path converted at install time (no heap allocation, no loader lock).
#include "GlideGuard.h"
#include <windows.h>
#include <winternl.h>
#include <dbghelp.h>
#include <werapi.h>
#include <cstdint>
#include <cstring>
#include <cwchar>

namespace
{
using MiniDumpWriteDumpFn = BOOL(WINAPI*)(HANDLE, DWORD, HANDLE, MINIDUMP_TYPE, PMINIDUMP_EXCEPTION_INFORMATION,
                                          PMINIDUMP_USER_STREAM_INFORMATION, PMINIDUMP_CALLBACK_INFORMATION);
using GetThreadDescriptionFn = HRESULT(WINAPI*)(HANDLE, PWSTR*);
using SetThreadDescriptionFn = HRESULT(WINAPI*)(HANDLE, PCWSTR);
using NtQueryInformationThreadFn = LONG(NTAPI*)(HANDLE, int, PVOID, ULONG, PULONG);
using NtCreateFileFn = LONG(NTAPI*)(PHANDLE, ACCESS_MASK, POBJECT_ATTRIBUTES, PIO_STATUS_BLOCK, PLARGE_INTEGER, ULONG, ULONG, ULONG, ULONG, PVOID, ULONG);
using WerSetFlagsFn = HRESULT(WINAPI*)(DWORD);
constexpr int kThreadQuerySetWin32StartAddress = 9;
constexpr DWORD kStackBufferOverrun = 0xC0000409;
constexpr DWORD kReportWaitMs = 20000;

wchar_t g_folder[MAX_PATH] = {};      // %LOCALAPPDATA%\Glide
wchar_t g_dumpFolder[MAX_PATH] = {};  // %LOCALAPPDATA%\Glide\crash-dumps
wchar_t g_logPath[MAX_PATH + 16] = {};  // ...\crash.log
wchar_t g_logNtPath[MAX_PATH + 32] = {}; // \??\...\crash.log (NtCreateFile: no conversion, no allocation while crashing)
char g_version[48] = {};
LPTOP_LEVEL_EXCEPTION_FILTER g_previous = nullptr;    // the filter installed before Glide's (chained to last)
LPTOP_LEVEL_EXCEPTION_FILTER g_replacement = nullptr; // 5.2.6: the newest filter that had replaced Glide's (chained to first)
volatile LONG g_testExitAfterReport = 0;               // tests only (the crash child): end the process once the report is written
MiniDumpWriteDumpFn g_writeDump = nullptr;
GetThreadDescriptionFn g_getDescription = nullptr;
NtQueryInformationThreadFn g_queryThread = nullptr;
NtCreateFileFn g_ntCreateFile = nullptr;
HMODULE g_exe = nullptr;
HMODULE g_self = nullptr;
volatile LONG g_installed = 0;
volatile LONG g_captured = 0;          // the unhandled-exception filter reported (once)
volatile LONG g_firstChance = 0;       // the vectored handler reported a fault (once)
volatile LONG g_firstChanceGuarded = 0; // the vectored handler noted a guarded fault (once)
volatile LONG g_recovered = 0;         // a recovered engine fault was reported (once)
volatile LONG g_filterReplacedLogged = 0;
volatile DWORD g_firstChanceThread = 0;
void* volatile g_firstChanceAddress = nullptr;
PVOID g_vectoredHandler = nullptr;

thread_local bool t_inFilter = false;
thread_local bool t_inVectored = false;

// ---- a fixed-size text buffer (no heap) ---------------------------------------------------------------------------------------
template <int Size>
struct TextBuffer
{
    char data[Size];
    int length = 0;

    void Add(const char* text)
    {
        while (text && *text && length < Size - 1) data[length++] = *text++;
        data[length] = 0;
    }
    void AddWide(const wchar_t* text)
    {
        if (!text || !*text) return;
        const int room = Size - 1 - length;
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
        while (n > 0 && length < Size - 1) data[length++] = digits[--n];
        data[length] = 0;
    }
    void AddDecimal(std::uint64_t value, int minDigits = 1)
    {
        char digits[21];
        int n = 0;
        do { digits[n++] = static_cast<char>('0' + value % 10); value /= 10; } while (value != 0 && n < 20);
        while (n < minDigits && n < 20) digits[n++] = '0';
        while (n > 0 && length < Size - 1) data[length++] = digits[--n];
        data[length] = 0;
    }
};
using Text = TextBuffer<2048>;
using ShortText = TextBuffer<640>;

const wchar_t* BaseName(const wchar_t* path)
{
    const wchar_t* name = wcsrchr(path, L'\\');
    return name ? name + 1 : path;
}

// ---- address classification (lock-free) ---------------------------------------------------------------------------------------
enum class Region
{
    Unmapped,
    Image,  // part of a loaded module (an executable image mapping)
    Mapped, // a mapped file view that is not an image
    Private // heap, VirtualAlloc, JIT-compiled code
};

Region RegionOf(const void* address, bool* executable)
{
    if (executable) *executable = false;
    MEMORY_BASIC_INFORMATION memory{};
    if (!address || VirtualQuery(address, &memory, sizeof(memory)) == 0 || memory.State != MEM_COMMIT) return Region::Unmapped;
    const DWORD protect = memory.Protect & 0xFF;
    if (executable)
        *executable = protect == PAGE_EXECUTE || protect == PAGE_EXECUTE_READ || protect == PAGE_EXECUTE_READWRITE || protect == PAGE_EXECUTE_WRITECOPY;
    return memory.Type == MEM_IMAGE ? Region::Image : memory.Type == MEM_MAPPED ? Region::Mapped : Region::Private;
}

template <int Size>
void AddRegion(TextBuffer<Size>& text, const void* address)
{
    bool executable = false;
    switch (RegionOf(address, &executable))
    {
    case Region::Image: text.Add("module"); return;
    case Region::Unmapped: text.Add("none (not mapped)"); return;
    case Region::Mapped: text.Add("none (mapped file"); break;
    case Region::Private: text.Add("none (heap"); break;
    }
    text.Add(executable ? ", executable)" : ", not executable)");
}

// The module containing `address` ("Glide.Native.dll+0x1234") or what the memory is ("none (heap, executable)"). Reporter thread or
// a normal thread only (GetModuleHandleExW can take the loader lock).
template <int Size>
void DescribeAddress(TextBuffer<Size>& text, std::uint64_t address)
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
    bool executable = false;
    const Region region = address == 0 ? Region::Unmapped : RegionOf(reinterpret_cast<const void*>(address), &executable);
    if (region == Region::Unmapped) { text.Add("none (not mapped)"); return; }
    text.Add(region == Region::Private ? "none (heap" : region == Region::Mapped ? "none (mapped file" : "none (image, unlisted");
    text.Add(executable ? ", executable)" : ", not executable)");
}

template <int Size>
void AddTimestamp(TextBuffer<Size>& text)
{
    SYSTEMTIME now{};
    GetSystemTime(&now);
    text.Add("[");
    text.AddDecimal(now.wYear, 4); text.Add("-"); text.AddDecimal(now.wMonth, 2); text.Add("-"); text.AddDecimal(now.wDay, 2);
    text.Add("T");
    text.AddDecimal(now.wHour, 2); text.Add(":"); text.AddDecimal(now.wMinute, 2); text.Add(":"); text.AddDecimal(now.wSecond, 2);
    text.Add("."); text.AddDecimal(now.wMilliseconds, 3); text.Add("Z]");
}

// 5.2.6: the PDF engine's state and the stuck-load count, on every crash line.
template <int Size>
void AddPdfState(TextBuffer<Size>& text)
{
    GlidePdfCrashState state{};
    GlidePdfReadCrashState(&state);
    static const char* const kModes[] = { "shared", "perrender", "stream", "off" };
    text.Add(" pdf_mode=");
    text.Add(state.mode >= 0 && state.mode <= 3 ? kModes[state.mode] : "?");
    text.Add(" pdf_engine=");
    text.Add(state.faulted ? "faulted" : state.stuck ? "stuck" : state.engineReady ? "ready" : "not-created");
    text.Add(" pdf_stuck_loads=");
    text.AddDecimal(static_cast<std::uint64_t>(state.stuckLoads < 0 ? 0 : state.stuckLoads));
    text.Add(" pdf_drawing=");
    if (state.drawing) { text.AddDecimal(state.drawingMs); text.Add("ms"); }
    else text.Add("no");
    text.Add(" pdf_queued=");
    text.AddDecimal(static_cast<std::uint64_t>(state.queued < 0 ? 0 : state.queued));
}

template <int Size>
void AddAccess(TextBuffer<Size>& text, const EXCEPTION_RECORD* record, bool describeTarget)
{
    if (!record || record->ExceptionCode != EXCEPTION_ACCESS_VIOLATION || record->NumberParameters < 2) return;
    const ULONG_PTR access = record->ExceptionInformation[0];
    text.Add(access == 8 ? " access=execute" : access == 1 ? " access=write" : " access=read");
    text.Add(" target=");
    text.AddHex(record->ExceptionInformation[1], 16);
    if (describeTarget)
    {
        text.Add(" target_module=");
        DescribeAddress(text, record->ExceptionInformation[1]);
    }
}

// Appends to crash.log. While crashing: NtCreateFile with the path prepared at install time (no allocation); CreateFileW otherwise.
void AppendRaw(const char* data, int length)
{
    if (length <= 0) return;
    HANDLE file = INVALID_HANDLE_VALUE;
    if (g_ntCreateFile && g_logNtPath[0])
    {
        UNICODE_STRING name{};
        name.Buffer = g_logNtPath;
        name.Length = static_cast<USHORT>(wcslen(g_logNtPath) * sizeof(wchar_t));
        name.MaximumLength = name.Length;
        OBJECT_ATTRIBUTES attributes{};
        InitializeObjectAttributes(&attributes, &name, OBJ_CASE_INSENSITIVE, nullptr, nullptr);
        IO_STATUS_BLOCK io{};
        HANDLE handle = nullptr;
        const LONG status = g_ntCreateFile(&handle, FILE_APPEND_DATA | SYNCHRONIZE, &attributes, &io, nullptr, FILE_ATTRIBUTE_NORMAL,
                                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, FILE_OPEN_IF,
                                           FILE_SYNCHRONOUS_IO_NONALERT | FILE_NON_DIRECTORY_FILE, nullptr, 0);
        if (status >= 0 && handle) file = handle;
    }
    if (file == INVALID_HANDLE_VALUE && g_logPath[0])
        file = CreateFileW(g_logPath, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE || !file) return;
    DWORD written = 0;
    WriteFile(file, data, static_cast<DWORD>(length), &written, nullptr);
    FlushFileBuffers(file);
    CloseHandle(file);
}

// The line the faulting thread writes itself: fixed buffer, no module lookups, no allocation.
void WriteShortLine(const char* kind, const EXCEPTION_RECORD* record, DWORD threadId, int guardDepth, const GlideFault* fault)
{
    ShortText text;
    AddTimestamp(text);
    text.Add(" ");
    text.Add(kind);
    if (g_version[0]) { text.Add(" v"); text.Add(g_version); }
    text.Add("\r\ncode=");
    text.AddHex(record ? record->ExceptionCode : 0, 8);
    const void* address = record ? record->ExceptionAddress : nullptr;
    text.Add(" address=");
    text.AddHex(reinterpret_cast<std::uint64_t>(address), 16);
    if (fault && fault->module[0])
    {
        // A guard already named the module (GlideGuardFilter, on this thread).
        text.Add(" module=");
        text.AddWide(fault->module);
        text.Add("+");
        text.AddHex(fault->offset);
    }
    else
    {
        text.Add(" region=");
        AddRegion(text, address);
    }
    AddAccess(text, record, false);
    text.Add(" thread=");
    text.AddDecimal(threadId);
    text.Add(" guarded=");
    text.Add(guardDepth > 0 ? "yes" : "no");
    AddPdfState(text);
    text.Add("\r\n\r\n");
    AppendRaw(text.data, text.length);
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

void AppendToCrashLog(const Text& text) { AppendRaw(text.data, text.length); }

// Writes the minidump; returns its path in `path` (empty when none was written).
bool WriteDump(EXCEPTION_POINTERS* pointers, DWORD threadId, wchar_t* path, size_t pathChars)
{
    path[0] = 0;
    if (!g_writeDump || !g_dumpFolder[0]) return false;
    SYSTEMTIME now{};
    GetSystemTime(&now);
    if (swprintf_s(path, pathChars, L"%s\\glide-%04u%02u%02u-%02u%02u%02u%03u-%lu.dmp", g_dumpFolder, now.wYear, now.wMonth, now.wDay, now.wHour,
                   now.wMinute, now.wSecond, now.wMilliseconds, GetCurrentProcessId()) < 0)
        return false;
    const HANDLE file = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) { path[0] = 0; return false; }
    MINIDUMP_EXCEPTION_INFORMATION exception{};
    exception.ThreadId = threadId;
    exception.ExceptionPointers = pointers;
    exception.ClientPointers = FALSE;
    // 5.2.6: thread stacks and the memory they point to (a freed COM object or a vtable reached from a stack), the whole address-space
    // map (which region the faulting address is in: heap, a JIT code page, a released view) and the module list including unloaded
    // modules (a fault "in no module" may be in a DLL that was unloaded). No full heap: a few MB, not hundreds.
    const auto type = static_cast<MINIDUMP_TYPE>(MiniDumpNormal | MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules |
                                                 MiniDumpWithFullMemoryInfo | MiniDumpWithIndirectlyReferencedMemory);
    const BOOL ok = g_writeDump(GetCurrentProcess(), GetCurrentProcessId(), file, type, pointers ? &exception : nullptr, nullptr, nullptr);
    CloseHandle(file);
    if (!ok)
    {
        DeleteFileW(path);
        path[0] = 0;
    }
    return ok != FALSE;
}

// ---- the reporter thread (started at install) ---------------------------------------------------------------------------------
struct ReportJob
{
    const char* kind;
    EXCEPTION_POINTERS* pointers;
    DWORD threadId;
    int guardDepth;
    bool dump;
};

HANDLE g_reportRequest = nullptr; // auto-reset: a job is ready
HANDLE g_reportDone = nullptr;    // auto-reset: the job is written
HANDLE g_reporterThread = nullptr;
volatile LONG g_reporterBusy = 0; // 1 while a job is handed over (one at a time; a reporter that never answered stays busy)
ReportJob g_job{};

void RunJob(const ReportJob& job)
{
    const EXCEPTION_RECORD* record = job.pointers ? job.pointers->ExceptionRecord : nullptr;
    Text text;
    AddTimestamp(text);
    text.Add(" native_crash_details kind=");
    text.Add(job.kind);
    if (g_version[0]) { text.Add(" v"); text.Add(g_version); }
    text.Add("\r\ncode=");
    text.AddHex(record ? record->ExceptionCode : 0, 8);
    const std::uint64_t address = record ? reinterpret_cast<std::uint64_t>(record->ExceptionAddress) : 0;
    text.Add(" address=");
    text.AddHex(address, 16);
    text.Add(" module=");
    DescribeAddress(text, address);
    AddAccess(text, record, true);
    DescribeThread(text, job.threadId, job.guardDepth);
    AddPdfState(text);
    wchar_t dump[MAX_PATH + 64] = {};
    if (job.dump && WriteDump(job.pointers, job.threadId, dump, sizeof(dump) / sizeof(dump[0])))
    {
        text.Add(" dump=");
        text.AddWide(BaseName(dump));
    }
    else text.Add(job.dump ? " dump=failed" : " dump=see-first-chance");
    text.Add("\r\n\r\n");
    AppendToCrashLog(text);
}

DWORD WINAPI ReporterThread(LPVOID)
{
    for (;;)
    {
        if (WaitForSingleObject(g_reportRequest, INFINITE) != WAIT_OBJECT_0) return 0;
        __try
        {
            RunJob(g_job);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
        }
        SetEvent(g_reportDone);
    }
}

// Hands a job to the reporter and waits for it (bounded). False when there is no reporter, another job is in progress, or it did
// not answer in time (then it is never used again: it may still read the job).
bool RequestReport(const ReportJob& job)
{
    if (!g_reporterThread || !g_reportRequest || !g_reportDone) return false;
    if (InterlockedCompareExchange(&g_reporterBusy, 1, 0) != 0) return false;
    g_job = job;
    ResetEvent(g_reportDone);
    SetEvent(g_reportRequest);
    if (WaitForSingleObject(g_reportDone, kReportWaitMs) != WAIT_OBJECT_0) return false;
    InterlockedExchange(&g_reporterBusy, 0);
    return true;
}

// Without a reporter thread (it could not be started): the details on the faulting thread, as in 5.2.5.
void ReportInline(const ReportJob& job)
{
    __try { RunJob(job); }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}

void Report(const ReportJob& job)
{
    if (!RequestReport(job) && !g_reporterThread) ReportInline(job);
}

// ---- the unhandled-exception filter -------------------------------------------------------------------------------------------
LONG WINAPI Filter(EXCEPTION_POINTERS* pointers)
{
    if (t_inFilter) return EXCEPTION_CONTINUE_SEARCH; // a filter we chain to called back into this one
    t_inFilter = true;
    // Once per process: a second fault while reporting the first (or on another thread meanwhile) only goes on to the previous filter.
    if (pointers && InterlockedCompareExchange(&g_captured, 1, 0) == 0)
    {
        const EXCEPTION_RECORD* record = pointers->ExceptionRecord;
        const DWORD threadId = GetCurrentThreadId();
        WriteShortLine("native_unhandled_exception", record, threadId, g_glideGuardDepth, nullptr);
        // The vectored handler already dumped this very fault: no second dump.
        const bool dumped = g_firstChance != 0 && g_firstChanceThread == threadId && record &&
                            g_firstChanceAddress == record->ExceptionAddress;
        Report(ReportJob{ "native_unhandled_exception", pointers, threadId, g_glideGuardDepth, !dumped });
        if (g_testExitAfterReport) TerminateProcess(GetCurrentProcess(), static_cast<UINT>(g_testExitAfterReport));
    }
    // 5.2.6: the chain. A filter that replaced Glide's (put back on top by GlideReassertCrashCapture) runs first; it normally chains to
    // the filter it replaced, i.e. this one, which then returns at once (t_inFilter). Then the filter that was there before Glide's.
    LONG result = EXCEPTION_CONTINUE_SEARCH;
    const LPTOP_LEVEL_EXCEPTION_FILTER replacement = g_replacement;
    if (replacement && replacement != Filter) result = replacement(pointers);
    if (result == EXCEPTION_CONTINUE_SEARCH && g_previous && g_previous != Filter && g_previous != replacement) result = g_previous(pointers);
    t_inFilter = false;
    return result;
}

// ---- the first-chance vectored handler (5.2.6) --------------------------------------------------------------------------------
LONG CALLBACK FirstChance(EXCEPTION_POINTERS* pointers)
{
    if (!pointers || !pointers->ExceptionRecord || t_inVectored) return EXCEPTION_CONTINUE_SEARCH;
    const EXCEPTION_RECORD* record = pointers->ExceptionRecord;
    const DWORD code = record->ExceptionCode;
    if (code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION && code != EXCEPTION_PRIV_INSTRUCTION &&
        code != kStackBufferOverrun)
        return EXCEPTION_CONTINUE_SEARCH;
    t_inVectored = true;
    const bool execute = code == EXCEPTION_ACCESS_VIOLATION && record->NumberParameters >= 2 && record->ExceptionInformation[0] == 8;
    const bool inImage = RegionOf(record->ExceptionAddress, nullptr) == Region::Image;
    if (code == kStackBufferOverrun || !inImage || execute)
    {
        const DWORD threadId = GetCurrentThreadId();
        if (g_glideGuardDepth > 0 && GlideGuardSurvivable(code))
        {
            // A Glide guard on this thread recovers from it (and reports it itself): a softer note, once.
            if (InterlockedCompareExchange(&g_firstChanceGuarded, 1, 0) == 0)
                WriteShortLine("first_chance_fault_guarded", record, threadId, g_glideGuardDepth, nullptr);
        }
        else if (InterlockedCompareExchange(&g_firstChance, 1, 0) == 0)
        {
            WriteShortLine("first_chance_fault", record, threadId, g_glideGuardDepth, nullptr);
            // A dump only for execution in no module / a DEP fault (almost always fatal); anything else gets the line only, so a fault
            // its owner handles never waits for a dump.
            if (!inImage || execute)
            {
                g_firstChanceThread = threadId;
                g_firstChanceAddress = record->ExceptionAddress;
                Report(ReportJob{ "first_chance_fault", pointers, threadId, g_glideGuardDepth, true });
                if (g_testExitAfterReport) TerminateProcess(GetCurrentProcess(), static_cast<UINT>(g_testExitAfterReport));
            }
        }
    }
    t_inVectored = false;
    return EXCEPTION_CONTINUE_SEARCH; // never handles anything
}

// The NT form of a DOS path for NtCreateFile: C:\x -> \??\C:\x, \\server\share\x -> \??\UNC\server\share\x.
void ToNtPath(const wchar_t* dos, wchar_t* nt, size_t ntChars)
{
    nt[0] = 0;
    if (!dos || !*dos) return;
    if (wcsncmp(dos, L"\\\\?\\", 4) == 0) swprintf_s(nt, ntChars, L"\\??\\%s", dos + 4);
    else if (wcsncmp(dos, L"\\\\", 2) == 0) swprintf_s(nt, ntChars, L"\\??\\UNC\\%s", dos + 2);
    else swprintf_s(nt, ntChars, L"\\??\\%s", dos);
}
} // namespace

// 5.2.6: a fault a guard inside the PDF engine is about to recover from (called from its __except filter): one line naming the faulting
// module (or the kind of memory and the address), once per process. No dump and no waiting for the reporter: the process lives on,
// and an in-process minidump written while this thread may hold the loader or heap lock could deadlock it. The line is formatted on
// the stack and appended with NtCreateFile / WriteFile (bounded file I/O). The engine is switched off by the caller.
void GlideReportRecoveredFault(const char* kind, EXCEPTION_POINTERS* pointers)
{
    if (g_installed == 0 || !pointers || InterlockedCompareExchange(&g_recovered, 1, 0) != 0) return;
    // The guard's filter (GlideGuardFilter) already looked up the module on this thread (not after a stack overflow: then the line
    // names the kind of memory instead).
    const GlideFault fault = GlideGuardTakeThreadFault();
    GlideGuardPutThreadFault(fault);
    WriteShortLine(kind, pointers->ExceptionRecord, GetCurrentThreadId(), g_glideGuardDepth, &fault);
}

// Installs the capture (once). `folder` is %LOCALAPPDATA%\Glide; `version` goes into the crash.log lines. Returns 1 when installed.
extern "C" __declspec(dllexport) int __cdecl GlideInstallCrashCapture(const wchar_t* folder, const wchar_t* version)
{
    if (!folder || !*folder) return 0;
    if (InterlockedCompareExchange(&g_installed, 1, 0) != 0) return 1;
    wcsncpy_s(g_folder, folder, _TRUNCATE);
    if (swprintf_s(g_dumpFolder, L"%s\\crash-dumps", g_folder) < 0) g_dumpFolder[0] = 0;
    if (g_dumpFolder[0]) CreateDirectoryW(g_dumpFolder, nullptr);
    if (swprintf_s(g_logPath, L"%s\\crash.log", g_folder) < 0) g_logPath[0] = 0;
    ToNtPath(g_logPath, g_logNtPath, sizeof(g_logNtPath) / sizeof(g_logNtPath[0]));
    if (version) WideCharToMultiByte(CP_UTF8, 0, version, -1, g_version, static_cast<int>(sizeof(g_version)), nullptr, nullptr);
    g_version[sizeof(g_version) - 1] = 0;
    // Resolved now, not while crashing: loading a DLL in a crashing process can deadlock on the loader lock.
    if (const HMODULE dbghelp = LoadLibraryExW(L"dbghelp.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32))
        g_writeDump = reinterpret_cast<MiniDumpWriteDumpFn>(GetProcAddress(dbghelp, "MiniDumpWriteDump"));
    const HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
    if (kernel) g_getDescription = reinterpret_cast<GetThreadDescriptionFn>(GetProcAddress(kernel, "GetThreadDescription"));
    if (const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll"))
    {
        g_queryThread = reinterpret_cast<NtQueryInformationThreadFn>(GetProcAddress(ntdll, "NtQueryInformationThread"));
        g_ntCreateFile = reinterpret_cast<NtCreateFileFn>(GetProcAddress(ntdll, "NtCreateFile"));
    }
    g_exe = GetModuleHandleW(nullptr);
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                       reinterpret_cast<LPCWSTR>(&GlideInstallCrashCapture), &g_self);
    // 5.2.6: the reporter waits from now on; it is never created while crashing.
    g_reportRequest = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_reportDone = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (g_reportRequest && g_reportDone)
    {
        g_reporterThread = CreateThread(nullptr, 256 * 1024, ReporterThread, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr);
        if (g_reporterThread && kernel)
            if (const auto describe = reinterpret_cast<SetThreadDescriptionFn>(GetProcAddress(kernel, "SetThreadDescription")))
                describe(g_reporterThread, L"Glide crash reporter");
    }
    g_previous = SetUnhandledExceptionFilter(Filter);
    g_vectoredHandler = AddVectoredExceptionHandler(1, FirstChance);
    return 1;
}

// 5.2.6: puts the unhandled-exception filter back on top if something replaced it (a component that installs its own filter would
// otherwise hide a crash from crash.log); the replacement is chained to. Logs once when it had been replaced. Returns 1 when it was
// still in place, 0 when it was put back, -1 when the capture is not installed. Cheap: called when an Explorer tab starts making
// thumbnails.
extern "C" __declspec(dllexport) int __cdecl GlideReassertCrashCapture()
{
    if (g_installed == 0) return -1;
    const LPTOP_LEVEL_EXCEPTION_FILTER current = SetUnhandledExceptionFilter(Filter);
    if (current == Filter) return 1;
    // The filter that replaced Glide's is chained to first (it normally chains on to Glide's, which returns at once); the filter that
    // was installed before Glide's stays in g_previous and runs last. Nothing in the chain is dropped, and nothing loops.
    if (current != g_previous) g_replacement = current;
    if (InterlockedCompareExchange(&g_filterReplacedLogged, 1, 0) == 0)
    {
        Text text;
        AddTimestamp(text);
        text.Add(" unhandled_filter_replaced");
        if (g_version[0]) { text.Add(" v"); text.Add(g_version); }
        text.Add("\r\nGlide's crash capture had been replaced by a filter in ");
        DescribeAddress(text, reinterpret_cast<std::uint64_t>(current));
        text.Add("; it was put back on top and chains to it.\r\n\r\n");
        AppendToCrashLog(text);
    }
    return 0;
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

// ---- crash-capture self-test (tests only: run in a CHILD process, never in Glide.exe) ---------------------------------------
namespace
{
DWORD WINAPI FaultingThread(LPVOID)
{
    volatile int* nowhere = nullptr;
    *nowhere = 1; // an access violation on a thread Glide.Native started, outside every guard
    return 0;
}

using Entry = void(__cdecl*)();

// Calls into memory that is not code. Not instrumented by Control Flow Guard: the point is the access violation a stray call causes
// (CFG would end the process with a fail-fast that no handler sees, which is a different test).
__declspec(guard(nocf)) __declspec(noinline) void CallInto(void* address)
{
    reinterpret_cast<Entry>(address)();
}
} // namespace

// kind 1: an access violation on a CreateThread thread (the unhandled-exception filter). kind 2: from the caller's (managed) thread,
// a call into a page that was released (execution in no module: the vectored handler). kind 3: from the caller's thread, a jump into
// a VirtualAlloc page that is not executable (a DEP fault: the vectored handler). Windows Error Reporting's dialog is suppressed for
// this process. Never returns.
extern "C" __declspec(dllexport) int __cdecl GlideCrashCaptureSelfTestFault(int kind)
{
    // 5.2.6: once the capture wrote its line and dump, the child ends itself (exit code 0x7E57), so Windows Error Reporting never
    // sees an unhandled crash (no report, no Application Error event per test run).
    InterlockedExchange(&g_testExitAfterReport, 0x7E57);
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    if (const HMODULE kernel = GetModuleHandleW(L"kernel32.dll"))
        if (const auto setFlags = reinterpret_cast<WerSetFlagsFn>(GetProcAddress(kernel, "WerSetFlags")))
            setFlags(WER_FAULT_REPORTING_NO_UI);
    switch (kind)
    {
    case 1:
    {
        const HANDLE thread = CreateThread(nullptr, 0, FaultingThread, nullptr, 0, nullptr);
        if (thread) WaitForSingleObject(thread, INFINITE);
        break;
    }
    case 2:
    {
        void* page = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
        if (!page) break;
        VirtualFree(page, 0, MEM_RELEASE); // a "freed object": its code is gone
        CallInto(page);
        break;
    }
    case 3:
    {
        auto* page = static_cast<unsigned char*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        if (!page) break;
        page[0] = 0xC3; // ret: harmless if it ever ran, but the page is not executable
        CallInto(page);
        break;
    }
    default:
        return 0;
    }
    return 0;
}
