// See GlideGuard.h. The filter decides which faults a decode may survive and remembers the last one per thread.
#include "GlideGuard.h"
#include <objbase.h>
#include <malloc.h>
#include <algorithm>
#include <atomic>
#include <cwchar>
#include <new>
#include <thread>

thread_local int g_glideGuardDepth = 0;

namespace
{
using CoIncrementMTAUsageFn = HRESULT(WINAPI*)(CO_MTA_USAGE_COOKIE*);

// 1 = the MTA usage was incremented (kept for the process), 0 = not available (Windows 7, combase without the export).
int KeepMtaAliveOnce()
{
    static const int kept = []
    {
        const HMODULE combase = LoadLibraryExW(L"combase.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!combase) return 0;
        const auto increment = reinterpret_cast<CoIncrementMTAUsageFn>(GetProcAddress(combase, "CoIncrementMTAUsage"));
        if (!increment) return 0;
        CO_MTA_USAGE_COOKIE cookie = nullptr; // never passed to CoDecrementMTAUsage: the MTA lives as long as the process
        return SUCCEEDED(increment(&cookie)) ? 1 : 0;
    }();
    return kept;
}

std::atomic<int> g_helperThreads{ 0 };

int HelperThreadCap()
{
    static const int cap = []
    {
        SYSTEM_INFO si{};
        GetSystemInfo(&si);
        return std::clamp<int>(static_cast<int>(si.dwNumberOfProcessors) * 2, 8, 64);
    }();
    return cap;
}
} // namespace

void GlideKeepMtaAlive() { (void)KeepMtaAliveOnce(); }

HRESULT GlideCoInitializeMta()
{
    GlideKeepMtaAlive();
    return CoInitializeEx(nullptr, COINIT_MULTITHREADED);
}

unsigned GlideAcquireHelperThreads(unsigned wanted)
{
    if (wanted == 0) return 0;
    const int cap = HelperThreadCap();
    int current = g_helperThreads.load();
    for (;;)
    {
        const int room = cap - current;
        if (room <= 0) return 0;
        const int take = std::min<int>(room, static_cast<int>(std::min<unsigned>(wanted, 64u)));
        if (g_helperThreads.compare_exchange_weak(current, current + take)) return static_cast<unsigned>(take);
    }
}

void GlideReleaseHelperThreads(unsigned granted)
{
    if (granted > 0) g_helperThreads.fetch_sub(static_cast<int>(granted));
}

// 5.2.5: called once at start by the app (Program.cs), before any decode, so the MTA exists from the first picture on.
// Returns 1 when the MTA is kept alive for the process.
extern "C" __declspec(dllexport) int __cdecl GlideKeepProcessMtaAlive()
{
    return KeepMtaAliveOnce();
}

// Tests: helper threads in use now, and the budget.
extern "C" __declspec(dllexport) int __cdecl GlideHelperThreadsInUse(int* cap)
{
    if (cap) *cap = HelperThreadCap();
    return g_helperThreads.load();
}

namespace
{
constexpr unsigned long kGlideRethrow = 0xE0474C01UL;  // 5.2.7: GlideRethrowCallerFault (the fault itself is already recorded)

using Fault = GlideFault;

thread_local Fault t_fault;

bool Survivable(unsigned long code)
{
    switch (code)
    {
    case EXCEPTION_ACCESS_VIOLATION:
    case EXCEPTION_IN_PAGE_ERROR: // the file is on a drive that went away while it was mapped
    case EXCEPTION_ARRAY_BOUNDS_EXCEEDED:
    case EXCEPTION_DATATYPE_MISALIGNMENT:
    case EXCEPTION_INT_DIVIDE_BY_ZERO:
    case EXCEPTION_INT_OVERFLOW:
    case EXCEPTION_FLT_DIVIDE_BY_ZERO:
    case EXCEPTION_FLT_INVALID_OPERATION:
    case EXCEPTION_FLT_OVERFLOW:
    case EXCEPTION_FLT_UNDERFLOW:
    case EXCEPTION_FLT_STACK_CHECK:
    case EXCEPTION_FLT_DENORMAL_OPERAND:
    case EXCEPTION_FLT_INEXACT_RESULT:
    case EXCEPTION_ILLEGAL_INSTRUCTION:
    case EXCEPTION_PRIV_INSTRUCTION:
    case EXCEPTION_STACK_OVERFLOW: // input-driven recursion (nested SVG groups, IFD chains)
        return true;
    // 5.2.9: a C++ exception (0xE06D7363) is NOT a fault: the filter lets it pass, and GlideCatchCpp (GlideGuard.h) inside every guard
    // catches it as C++ (destructors run, nothing recorded). Recording it got a file quarantined for a plain std::bad_alloc.
    default:
        return false;
    }
}
} // namespace

bool GlideGuardSurvivable(unsigned long code) { return Survivable(code); }

GlideFault GlideGuardTakeThreadFault()
{
    const GlideFault fault = t_fault;
    t_fault = {};
    return fault;
}

void GlideGuardPutThreadFault(const GlideFault& fault) { t_fault = fault; }

void GlideRethrowCallerFault()
{
    RaiseException(kGlideRethrow, EXCEPTION_NONCONTINUABLE, 0, nullptr);
    __assume(0);
}

namespace
{
// 5.2.7 (GitHub issue #7): the Windows core modules. An access violation or illegal instruction INSIDE one of them while a decode runs
// means its own state is damaged (the heap manager, the loader, the thread pool, COM): a heap block freed twice, a lock held by the
// faulting frame, an object whose vtable is gone. Recovering there kept the process running on that damage until a Windows pool
// thread called through it later, far from the cause (the reporter's 5.2.5 crash: a pool thread calling address 0xD). Such a fault
// is not recovered any more: the process ends at the fault, with the faulting frame in the dump and crash.log's line from the capture.
bool IsWindowsCoreModule(const wchar_t* name)
{
    static const wchar_t* const kCore[] = { L"ntdll.dll", L"kernelbase.dll", L"kernel32.dll", L"combase.dll", L"rpcrt4.dll" };
    for (const wchar_t* core : kCore) if (_wcsicmp(name, core) == 0) return true;
    return false;
}


std::atomic<int> g_notRecovered{ 0 };

// True when a guard must let `code` go on as a crash (see IsWindowsCoreModule). 5.2.7 (review): execution at an address that is not
// executable code (unmapped, freed, data: a call through a dangling or garbage pointer, issue #7's pattern) is never recovered, whoever
// made the call: calling a freed COM object of another DLL from our own code damages state that is not ours either. A fault INSIDE
// executable private memory (code a renderer generated, such as WARP's rasteriser, still mapped) stays recoverable as in 5.2.6 (the PDF
// engine is then switched off for the session).
bool MustNotRecover(unsigned long code, const wchar_t* module, bool inModule, const void* address)
{
    if (code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION && code != EXCEPTION_PRIV_INSTRUCTION) return false;
    if (inModule) return IsWindowsCoreModule(module);
    MEMORY_BASIC_INFORMATION region{};
    constexpr DWORD kExecutable = PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    if (address && VirtualQuery(address, &region, sizeof(region)) == sizeof(region) && region.State == MEM_COMMIT &&
        (region.Protect & kExecutable) != 0 && (region.Protect & PAGE_GUARD) == 0)
        return false; // generated code faulting on its data: recoverable
    return true;
}

// The module a code address belongs to: its file name into `name`, false when it is in none.
bool ModuleOf(const void* address, wchar_t* name, size_t nameChars, std::uint64_t* offset)
{
    HMODULE module = nullptr;
    if (!address || !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                        static_cast<LPCWSTR>(address), &module) || !module)
        return false;
    if (offset) *offset = reinterpret_cast<std::uint64_t>(address) - reinterpret_cast<std::uint64_t>(module);
    wchar_t full[MAX_PATH] = {};
    const DWORD length = GetModuleFileNameW(module, full, MAX_PATH);
    if (length > 0 && length < MAX_PATH)
    {
        const wchar_t* file = wcsrchr(full, L'\\');
        file = file ? file + 1 : full;
        wcsncpy_s(name, nameChars, file, _TRUNCATE);
    }
    return true;
}
} // namespace

// Tests (5.2.7 review): the guard's decision for a synthetic fault `code` at `address`: 1 = it would NOT be recovered (the process goes
// on to crash), 0 = recovered. The module is looked up exactly as the filter does.
extern "C" __declspec(dllexport) int __cdecl GlideGuardDecisionForTests(std::uint32_t code, std::uint64_t address)
{
    wchar_t module[64] = {};
    const void* at = reinterpret_cast<const void*>(static_cast<std::uintptr_t>(address));
    const bool inModule = ModuleOf(at, module, sizeof(module) / sizeof(module[0]), nullptr);
    if (!GlideGuardSurvivable(code)) return 1;
    return MustNotRecover(code, module, inModule, at) ? 1 : 0;
}

// Tests: how often a guard declined to recover a fault (MustNotRecover) in this process.
extern "C" __declspec(dllexport) int __cdecl GlideGuardNotRecoveredCount() { return g_notRecovered.load(); }

int GlideGuardFilter(unsigned long code, EXCEPTION_POINTERS* pointers)
{
    if (code == kGlideRethrow) return EXCEPTION_EXECUTE_HANDLER; // the caller's share faulted; t_fault already holds that fault
    if (!Survivable(code)) return EXCEPTION_CONTINUE_SEARCH;
    t_fault = {};
    t_fault.code = static_cast<std::uint32_t>(code);
    const void* address = pointers && pointers->ExceptionRecord ? pointers->ExceptionRecord->ExceptionAddress : nullptr;
    t_fault.address = reinterpret_cast<std::uint64_t>(address);
    // After a stack overflow the guard page is gone: do as little as possible on this stack.
    if (code != EXCEPTION_STACK_OVERFLOW && address)
    {
        const bool inModule = ModuleOf(address, t_fault.module, sizeof(t_fault.module) / sizeof(t_fault.module[0]), &t_fault.offset);
        if (MustNotRecover(code, t_fault.module, inModule, address))
        {
            t_fault = {};
            g_notRecovered.fetch_add(1);
            return EXCEPTION_CONTINUE_SEARCH; // 5.2.7: a crash at the fault (crash.log + dump) instead of a later one on a pool thread
        }
    }
    return EXCEPTION_EXECUTE_HANDLER;
}

void GlideGuardRecovered(unsigned long code)
{
    // The stack is unwound to the export: put the guard page back so a second overflow is caught too.
    if (code == EXCEPTION_STACK_OVERFLOW) _resetstkoflw();
}

// Returns 1 and clears it when a decode on this thread was stopped by a fault since the last call, else 0.
extern "C" __declspec(dllexport) int __cdecl GlideTakeNativeFault(std::uint32_t* code, std::uint64_t* offset, wchar_t* module,
                                                                  std::uint32_t moduleChars)
{
    if (t_fault.code == 0) return 0;
    if (code) *code = t_fault.code;
    if (offset) *offset = t_fault.offset != 0 ? t_fault.offset : t_fault.address;
    if (module && moduleChars > 0) wcsncpy_s(module, moduleChars, t_fault.module, _TRUNCATE);
    t_fault = {};
    return 1;
}

namespace
{
#pragma optimize("", off)
#pragma warning(disable : 4717) // the self-test overflows the stack on purpose
int RecurseForever(volatile int depth)
{
    volatile char pad[4096];
    pad[0] = static_cast<char>(depth);
    return RecurseForever(depth + 1) + pad[0];
}
#pragma optimize("", on)

int SelfTestBody(int kind)
{
    switch (kind)
    {
    case 1: { volatile int* nowhere = nullptr; *nowhere = 1; return 1; }       // access violation
    case 2: { volatile int zero = 0; return 10 / zero; }                         // integer divide by zero
    case 3: throw 42;                                                            // a C++ exception: a plain failure (0), no fault recorded
    case 4: return RecurseForever(0);                                            // stack overflow
    default: return 1;                                                           // no fault
    }
}
} // namespace

// Proves the guard (tests and the diagnostics self-test): runs a deliberate fault of the given kind under GLIDE_GUARDED.
// Returns 1 for kind 0 (no fault) and 0 after a caught fault; the fault is then readable through GlideTakeNativeFault.
extern "C" __declspec(dllexport) int __cdecl GlideGuardSelfTest(int kind)
{
    return GLIDE_GUARDED(0, SelfTestBody(kind));
}

// ---- 5.2.7 (GitHub issue #7): a crash after the clean exit was recorded --------------------------------------------------------
// The reporter's Glide also crashed right after it was closed. Since 5.2.7 Glide records the clean exit in its decode journal, stops
// handing out native work and ends its own process at once (TerminateProcess, ProcessShutdown.cs): no DLL is unloaded and no COM /
// WinRT / Direct3D / Media Foundation object is torn down while Windows pool threads may still use them. A crash in the short window
// between the record and the end would otherwise look like a clean close; this filter (installed on top when the record is written,
// chained to the previous one, i.e. Glide's crash capture) adds one distinct line to crash.log first: crash_during_shutdown.
namespace
{
LPTOP_LEVEL_EXCEPTION_FILTER g_shutdownPrevious = nullptr;
wchar_t g_shutdownLog[MAX_PATH + 32] = {};
char g_shutdownVersion[64] = {};
volatile LONG g_shutdownReported = 0;

void AppendHex(char*& out, const char* end, unsigned long long value, int digits)
{
    static const char kHex[] = "0123456789ABCDEF";
    for (int i = digits - 1; i >= 0 && out < end; --i) *out++ = kHex[(value >> (i * 4)) & 0xF];
}

void AppendText(char*& out, const char* end, const char* text)
{
    while (*text && out < end) *out++ = *text++;
}

LONG WINAPI ShutdownFilter(EXCEPTION_POINTERS* pointers)
{
    if (InterlockedExchange(&g_shutdownReported, 1) == 0 && g_shutdownLog[0])
    {
        // No allocation, no module lookups: a fixed buffer, CreateFileW / WriteFile only.
        char line[512];
        char* out = line;
        const char* end = line + sizeof(line) - 4;
        SYSTEMTIME now{};
        GetSystemTime(&now);
        AppendText(out, end, "[");
        const unsigned parts[] = { now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond };
        const char* separators[] = { "-", "-", "T", ":", ":", "Z] " };
        const int widths[] = { 4, 2, 2, 2, 2, 2 };
        for (int i = 0; i < 6; ++i)
        {
            char digits[8];
            int n = 0;
            unsigned value = parts[i];
            for (int d = 0; d < widths[i]; ++d) { digits[widths[i] - 1 - d] = static_cast<char>('0' + value % 10); value /= 10; ++n; }
            for (int d = 0; d < n && out < end; ++d) *out++ = digits[d];
            AppendText(out, end, separators[i]);
        }
        AppendText(out, end, "crash_during_shutdown v");
        AppendText(out, end, g_shutdownVersion);
        AppendText(out, end, GlideCrashIdentityText());
        AppendText(out, end, "\r\nGlide crashed after it had recorded a clean exit (while it was closing). code=0x");
        const EXCEPTION_RECORD* record = pointers ? pointers->ExceptionRecord : nullptr;
        AppendHex(out, end, record ? record->ExceptionCode : 0, 8);
        AppendText(out, end, " address=0x");
        AppendHex(out, end, record ? reinterpret_cast<unsigned long long>(record->ExceptionAddress) : 0, 16);
        AppendText(out, end, " thread=0x");
        AppendHex(out, end, GetCurrentThreadId(), 8);
        AppendText(out, end, " (the next lines from the crash capture name the module)\r\n\r\n");
        const HANDLE file = CreateFileW(g_shutdownLog, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                        OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file != INVALID_HANDLE_VALUE)
        {
            DWORD written = 0;
            WriteFile(file, line, static_cast<DWORD>(out - line), &written, nullptr);
            CloseHandle(file);
        }
    }
    return g_shutdownPrevious ? g_shutdownPrevious(pointers) : EXCEPTION_CONTINUE_SEARCH;
}
} // namespace

// Called by the managed shutdown (ProcessShutdown.EndProcess) right after the decode journal recorded the clean exit. `folder` is
// %LOCALAPPDATA%\Glide (crash.log is written there). Returns 1 when the filter is in place.
extern "C" __declspec(dllexport) int __cdecl GlideNoteCleanExitRecorded(const wchar_t* folder, const wchar_t* version)
{
    if (!folder || !*folder) return 0;
    // 5.2.9: truncating form; a folder too long for the buffer means no shutdown line (swprintf_s would end the process instead).
    if (_snwprintf_s(g_shutdownLog, _TRUNCATE, L"%s\\crash.log", folder) < 0) { g_shutdownLog[0] = 0; return 0; }
    if (version) WideCharToMultiByte(CP_UTF8, 0, version, -1, g_shutdownVersion, static_cast<int>(sizeof(g_shutdownVersion)), nullptr, nullptr);
    g_shutdownVersion[sizeof(g_shutdownVersion) - 1] = 0;
    const LPTOP_LEVEL_EXCEPTION_FILTER previous = SetUnhandledExceptionFilter(ShutdownFilter);
    if (previous != ShutdownFilter) g_shutdownPrevious = previous;
    return 1;
}

// Tests (in a child process only): runs the shutdown filter as if a crash happened now, without crashing. Returns what it returned.
extern "C" __declspec(dllexport) int __cdecl GlideShutdownFilterSelfTest()
{
    EXCEPTION_RECORD record{};
    record.ExceptionCode = EXCEPTION_ACCESS_VIOLATION;
    record.ExceptionAddress = reinterpret_cast<void*>(static_cast<std::uintptr_t>(0xD));
    CONTEXT context{};
    EXCEPTION_POINTERS pointers{ &record, &context };
    const LPTOP_LEVEL_EXCEPTION_FILTER previous = g_shutdownPrevious;
    g_shutdownPrevious = nullptr; // never run the real crash capture from a test
    const LONG result = ShutdownFilter(&pointers);
    g_shutdownPrevious = previous;
    InterlockedExchange(&g_shutdownReported, 0);
    return static_cast<int>(result);
}

// ---- 5.2.7 (review): the caller's share self-test --------------------------------------------------------------------------------
namespace
{
int CallerShareSelfTestBody(int kind, int* joined)
{
    std::atomic<int> helperDone{ 0 };
    GlideHelperThreads helpers(1);
    std::thread helper([&helperDone] { Sleep(100); helperDone.store(1); });
    auto mine = [](int k)
    {
        if (k == 1) throw std::bad_alloc();
        if (k == 2) { volatile int* nowhere = nullptr; *nowhere = 1; }
    };
    GlideCallerShare share;
    share.Run(mine, kind);
    helper.join();
    *joined = helperDone.load();
    share.Finish(&helpers);
    return 1;
}

int CallerShareSelfTestCatching(int kind, int* joined)
{
    try { return CallerShareSelfTestBody(kind, joined); }
    catch (...) { return 0; } // an export's own catch: a C++ exception is an ordinary failed decode
}
} // namespace

// Tests: the calling thread's share of a two-thread job throws std::bad_alloc (kind 1) or faults (kind 2), or neither (0). Returns the
// export's result (1 = decoded); *joined = 1 when the helper thread had finished before the call returned. The fault (if any) is then
// readable through GlideTakeNativeFault: kind 2 records one, kind 1 must not.
extern "C" __declspec(dllexport) int __cdecl GlideCallerShareSelfTest(int kind, int* joined)
{
    if (!joined) return -1;
    *joined = 0;
    return GLIDE_GUARDED(0, CallerShareSelfTestCatching(kind, joined));
}

// ---- 5.2.7 (review): the native clock and the activity table (GlideGuard.h) ----------------------------------------------------
namespace
{
std::atomic<unsigned long long> g_testClock{ 0 }; // 0 = the real clock

constexpr int kActivitySlots = 128;
struct ActivitySlot
{
    volatile LONG thread;   // 0 = free
    volatile LONG stage;
    volatile LONG route;
    volatile LONG64 since;
};
ActivitySlot g_activity[kActivitySlots] = {};
thread_local int t_activitySlot = -1;
} // namespace

unsigned long long GlideTickNow()
{
    const unsigned long long injected = g_testClock.load();
    return injected != 0 ? injected : GetTickCount64();
}

// Tests: makes GlideTickNow() return `ticks` (0 = the real clock again).
extern "C" __declspec(dllexport) void __cdecl GlideSetTestClock(std::uint64_t ticks) { g_testClock.store(ticks); }

GlideActivity GlideActivitySet(int stage, int route)
{
    GlideActivity previous{};
    int slot = t_activitySlot;
    const LONG self = static_cast<LONG>(GetCurrentThreadId());
    if (slot < 0)
    {
        if (stage == GlideStageNone) return previous;
        for (int i = 0; i < kActivitySlots; ++i)
            if (InterlockedCompareExchange(&g_activity[i].thread, self, 0) == 0) { slot = i; break; }
        if (slot < 0) return previous; // the table is full: this thread is not described (the crash line says "none")
        t_activitySlot = slot;
    }
    ActivitySlot& s = g_activity[slot];
    previous.stage = static_cast<int>(s.stage);
    previous.route = static_cast<int>(s.route);
    previous.since = static_cast<unsigned long long>(s.since);
    InterlockedExchange64(&s.since, static_cast<LONG64>(GlideTickNow()));
    InterlockedExchange(&s.route, route);
    InterlockedExchange(&s.stage, stage);
    return previous;
}

void GlideActivityRestore(const GlideActivity& previous)
{
    const int slot = t_activitySlot;
    if (slot < 0) return;
    ActivitySlot& s = g_activity[slot];
    if (previous.stage == GlideStageNone)
    {
        InterlockedExchange(&s.stage, GlideStageNone);
        InterlockedExchange(&s.route, GlideRouteNone);
        InterlockedExchange(&s.thread, 0); // free for another thread
        t_activitySlot = -1;
        return;
    }
    InterlockedExchange64(&s.since, static_cast<LONG64>(previous.since));
    InterlockedExchange(&s.route, previous.route);
    InterlockedExchange(&s.stage, previous.stage);
}

bool GlideActivityOf(unsigned long threadId, GlideActivity* activity)
{
    for (int i = 0; i < kActivitySlots; ++i)
    {
        const ActivitySlot& s = g_activity[i];
        if (static_cast<unsigned long>(s.thread) != threadId) continue;
        const int stage = static_cast<int>(s.stage);
        if (stage == GlideStageNone) return false;
        if (activity) *activity = GlideActivity{ stage, static_cast<int>(s.route), static_cast<unsigned long long>(s.since) };
        return true;
    }
    return false;
}

int GlideActivityBusy(int stage)
{
    int busy = 0;
    for (int i = 0; i < kActivitySlots; ++i)
        if (g_activity[i].thread != 0 && g_activity[i].stage == stage) ++busy;
    return busy;
}

const char* GlideStageName(int stage)
{
    switch (stage)
    {
    case GlideStageDecode: return "decode";
    case GlideStageLoad: return "load";
    case GlideStageRender: return "render";
    case GlideStageShell: return "shell";
    default: return "none";
    }
}

const char* GlideRouteName(int route)
{
    switch (route)
    {
    case GlideRouteShared: return "shared";
    case GlideRoutePerRender: return "perrender";
    case GlideRouteStream: return "stream";
    case GlideRouteFallback: return "fallback";
    default: return "none";
    }
}

GlideActivity GlideActivityMarkDecode(bool* marked)
{
    *marked = false;
    if (GlideActivityOf(GetCurrentThreadId(), nullptr)) return GlideActivity{}; // the caller already said what it does
    *marked = true;
    return GlideActivitySet(GlideStageDecode, GlideRouteNone);
}
