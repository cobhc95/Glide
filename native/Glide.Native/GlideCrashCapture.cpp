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
//
// 5.2.7 (issue #7: the reporter cannot share the dumps): every entry the crashing thread writes ends with a "stack=" line: the
// faulting thread's frames unwound from the exception's CONTEXT, a short scan of the stack for code addresses, and the identity
// (PE timestamp and size) of every module named, so the offsets map to the archived PDBs of that exact build (symbols\<version>).
// It is built in a static buffer under a busy flag, names modules with VirtualQuery + the mapped file name (system calls, no loader
// lock, no allocation) and reads only the thread's own stack between its TEB limits.
#include "GlideGuard.h"
#include <windows.h>
#include <winternl.h>
#include <dbghelp.h>
#include <werapi.h>
#include <cstdint>
#include <cstring>
#include <cstdio>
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
using GetMappedFileNameFn = DWORD(WINAPI*)(HANDLE, LPVOID, LPWSTR, DWORD);
constexpr int kThreadQuerySetWin32StartAddress = 9;
constexpr DWORD kStackBufferOverrun = 0xC0000409;
constexpr DWORD kReportWaitMs = 20000;
constexpr DWORD kStatusNotImplemented = 0xC0000002; // 5.2.7 (review): raised on a pool thread 17 s before the reporter's fatal 0xD fault
constexpr LONG kMaxNotImplementedLines = 3;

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
GetMappedFileNameFn g_mappedFileName = nullptr; // 5.2.7: K32GetMappedFileNameW (NtQueryVirtualMemory: no loader lock)
HMODULE g_exe = nullptr;
HMODULE g_self = nullptr;
volatile LONG g_installed = 0;
volatile LONG g_captured = 0;          // reports the unhandled-exception filter wrote (5.2.7: up to kMaxUnhandledReports)
constexpr LONG kMaxUnhandledReports = 3; // 5.2.7 (review): an earlier exception a component swallowed must not use up the only report
volatile LONG g_firstChance = 0;       // the vectored handler reported a fault (once)
volatile LONG g_firstChanceGuarded = 0; // the vectored handler noted a guarded fault (once)
volatile LONG g_recovered = 0;         // a recovered engine fault was reported (once)
volatile LONG g_filterReplacedLogged = 0;
volatile LONG g_notImplementedLines = 0;   // 5.2.7 (review): first-chance lines for 0xC0000002 (bounded)
DWORD g_reportWaitMs = kReportWaitMs;      // tests shorten it
volatile LONG g_testReporterDelayMs = 0;   // tests: the reporter starts its job this much later (a slow reporter)
// 5.2.7 (review): who wrote an entry, path-free: " pid=<id> started=<process start, UTC> role=ui|helper" (built at install, and again by
// GlideSetCrashRole; read while crashing, never allocated then).
char g_identity[96] = {};
char g_started[24] = "?";
int g_role = 0;                            // 0 = the UI process, 1 = the decode helper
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
        Add("0x");
        AddHexDigits(value, minDigits);
    }
    void AddHexDigits(std::uint64_t value, int minDigits = 1)
    {
        char digits[17];
        int n = 0;
        do { digits[n++] = "0123456789ABCDEF"[value & 0xF]; value >>= 4; } while (value != 0 && n < 16);
        while (n < minDigits && n < 16) digits[n++] = '0';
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
    // 5.2.7 (review): WARP devices per route, and the apartments (0 STA, 1 MTA, 2 NA, 3 main STA, -1 unknown).
    text.Add(" pdf_devices=shared:");
    text.AddDecimal(static_cast<std::uint64_t>(state.sharedDevices < 0 ? 0 : state.sharedDevices));
    text.Add(",perrender:");
    text.AddDecimal(static_cast<std::uint64_t>(state.perRenderDevices < 0 ? 0 : state.perRenderDevices));
    text.Add(",fallback:");
    text.AddDecimal(static_cast<std::uint64_t>(state.fallbackDevices < 0 ? 0 : state.fallbackDevices));
    text.Add(",stream:");
    text.AddDecimal(static_cast<std::uint64_t>(state.streamRenders < 0 ? 0 : state.streamRenders));
    text.Add(" pdf_apartment=engine:");
    if (state.engineApartment < 0) text.Add("?"); else text.AddDecimal(static_cast<std::uint64_t>(state.engineApartment));
    text.Add(",render:");
    if (state.renderApartment < 0) text.Add("?"); else text.AddDecimal(static_cast<std::uint64_t>(state.renderApartment));
    text.Add(",refused:");
    text.AddDecimal(static_cast<std::uint64_t>(state.apartmentRefused < 0 ? 0 : state.apartmentRefused));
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

// ---- the faulting thread's call stack (5.2.7, issue #7) -----------------------------------------------------------------------
// One line under every entry the crashing thread writes:
//   stack=0xD,Glide.Native.dll+0x1A2B,kernel32.dll+0x17374 scan=Glide.exe+0x51C3D0,... modules=Glide.Native.dll@6B0C90DA:5A000,...
// - stack: frames unwound from the exception's CONTEXT (RtlLookupFunctionEntry + RtlVirtualUnwind on a copy). An instruction pointer
//   with no unwind info (a leaf, or a call through a garbage pointer such as 0xD) takes its return address from [Rsp].
// - scan: values in the first 4 KB above Rsp that point into executable pages of loaded modules (helps when the unwind breaks).
// - modules: once per module named in the line, its PE timestamp and SizeOfImage (hex), which identify the exact build, so the
//   offsets map to the PDBs archived for it (symbols\<version>\modules.txt).
// PRIVACY: the line must stay free of user file names, so people can paste it publicly. It holds only module FILE names (never a
// directory) of executable images, offsets and raw addresses; no other memory contents. A file mapped only as data or as an image
// resource (a thumbnail of someone's .exe) is not executable and is never named.
constexpr int kMaxFrames = 32;
constexpr int kMaxScan = 16;
constexpr std::uint64_t kScanBytes = 4096;
constexpr int kMaxModules = 24;

struct StackModule
{
    std::uint64_t base;
    DWORD timestamp;
    DWORD size;
    bool used; // named in the line: listed under modules=
    char name[64];
};

struct StackCapture
{
    CONTEXT context; // the unwind's working copy (CONTEXT is 16-byte aligned, so is this struct)
    std::uint64_t stackLow;
    std::uint64_t stackHigh;
    std::uint64_t frames[kMaxFrames];
    int frameCount;
    std::uint64_t scan[kMaxScan];
    int scanCount;
    StackModule modules[kMaxModules];
    int moduleCount;
    wchar_t mappedName[MAX_PATH + 64];
    TextBuffer<3072> line; // the whole crash.log entry (short line + stack line), so it is appended in one write
};

// Static, not on the crashing thread's stack (it may be nearly exhausted); one user at a time (g_stackBusy).
StackCapture g_stack;
volatile LONG g_stackBusy = 0;

bool ReadImageIdentity(std::uint64_t base, DWORD* timestamp, DWORD* size)
{
    __try
    {
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 || dos->e_lfanew > 4096) return false;
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + static_cast<std::uint64_t>(dos->e_lfanew));
        if (nt->Signature != IMAGE_NT_SIGNATURE) return false;
        *timestamp = nt->FileHeader.TimeDateStamp;
        *size = nt->OptionalHeader.SizeOfImage; // same offset in PE32 and PE32+
        return true;
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        return false;
    }
}

// The module (index in c.modules) whose EXECUTABLE image pages hold `address`, or -1 (not code of a loaded image).
int CodeModuleOf(StackCapture& c, std::uint64_t address)
{
    if (address < 0x10000) return -1;
    MEMORY_BASIC_INFORMATION memory{};
    if (VirtualQuery(reinterpret_cast<const void*>(address), &memory, sizeof(memory)) == 0 || memory.State != MEM_COMMIT ||
        memory.Type != MEM_IMAGE)
        return -1;
    const DWORD protect = memory.Protect & 0xFF;
    if (protect != PAGE_EXECUTE && protect != PAGE_EXECUTE_READ && protect != PAGE_EXECUTE_READWRITE && protect != PAGE_EXECUTE_WRITECOPY)
        return -1;
    const auto base = reinterpret_cast<std::uint64_t>(memory.AllocationBase);
    for (int i = 0; i < c.moduleCount; ++i)
        if (c.modules[i].base == base) return i;
    if (c.moduleCount >= kMaxModules) return -1;
    StackModule& module = c.modules[c.moduleCount];
    module.base = base;
    module.used = false;
    if (!ReadImageIdentity(base, &module.timestamp, &module.size)) module.timestamp = module.size = 0;
    // The file name only (never the directory): NtQueryVirtualMemory under the hood, no loader lock, no allocation.
    module.name[0] = '?';
    module.name[1] = 0;
    const DWORD chars = g_mappedFileName ? g_mappedFileName(GetCurrentProcess(), memory.AllocationBase, c.mappedName,
                                                            static_cast<DWORD>(sizeof(c.mappedName) / sizeof(c.mappedName[0])))
                                         : 0;
    if (chars > 0 && chars < sizeof(c.mappedName) / sizeof(c.mappedName[0]))
    {
        c.mappedName[chars] = 0;
        const wchar_t* name = BaseName(c.mappedName);
        int n = 0;
        // Plain ASCII, no separators: the line stays parseable (and a module name can never smuggle in a path).
        for (; name[n] && n < static_cast<int>(sizeof(module.name)) - 1; ++n)
        {
            const wchar_t ch = name[n];
            const bool plain = (ch >= L'a' && ch <= L'z') || (ch >= L'A' && ch <= L'Z') || (ch >= L'0' && ch <= L'9') || ch == L'.' ||
                               ch == L'_' || ch == L'-';
            module.name[n] = plain ? static_cast<char>(ch) : '_';
        }
        module.name[n > 0 ? n : 1] = 0;
    }
    return c.moduleCount++;
}

// The faulting thread's frames, unwound from a copy of `faulting`. Reads only between the thread's stack limits (from its TEB).
void CaptureFrames(StackCapture& c, const CONTEXT* faulting)
{
    c.frameCount = 0;
#if defined(_M_X64)
    __try
    {
        c.context = *faulting;
        for (;;)
        {
            const std::uint64_t pc = c.context.Rip;
            const std::uint64_t sp = c.context.Rsp;
            if (pc == 0 || c.frameCount >= kMaxFrames) break;
            c.frames[c.frameCount++] = pc;
            if (sp < c.stackLow || sp >= c.stackHigh) break;
            DWORD64 imageBase = 0;
            const PRUNTIME_FUNCTION function = RtlLookupFunctionEntry(pc, &imageBase, nullptr);
            if (function)
            {
                PVOID handlerData = nullptr;
                DWORD64 establisher = 0;
                RtlVirtualUnwind(UNW_FLAG_NHANDLER, imageBase, pc, function, &c.context, &handlerData, &establisher, nullptr);
            }
            else
            {
                // No unwind info: a leaf function, or execution in no module (a call through a bad pointer). Treated as a leaf: the
                // return address is at [Rsp].
                if ((sp & 7) != 0 || sp + 8 > c.stackHigh) break;
                c.context.Rip = *reinterpret_cast<const DWORD64*>(sp);
                c.context.Rsp = sp + 8;
            }
            // Each caller's frame is above its callee's; anything else is a damaged stack.
            if (c.context.Rsp <= sp || c.context.Rsp > c.stackHigh) break;
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
    }
#else
    (void)faulting;
#endif
}

// Code addresses in the first kScanBytes above the faulting Rsp (not already a frame), executable image pages only.
void ScanStack(StackCapture& c, std::uint64_t rsp)
{
    c.scanCount = 0;
    if (rsp < c.stackLow || rsp >= c.stackHigh) return;
    const std::uint64_t end = rsp + kScanBytes < c.stackHigh ? rsp + kScanBytes : c.stackHigh;
    __try
    {
        for (std::uint64_t at = rsp & ~std::uint64_t{ 7 }; at + 8 <= end && c.scanCount < kMaxScan; at += 8)
        {
            const std::uint64_t value = *reinterpret_cast<const std::uint64_t*>(at);
            if (value < 0x10000) continue;
            bool seen = false;
            for (int i = 0; i < c.frameCount && !seen; ++i) seen = c.frames[i] == value;
            for (int i = 0; i < c.scanCount && !seen; ++i) seen = c.scan[i] == value;
            if (seen || CodeModuleOf(c, value) < 0) continue;
            c.scan[c.scanCount++] = value;
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
    }
}

template <int Size>
void AddCodeAddress(TextBuffer<Size>& text, StackCapture& c, std::uint64_t address)
{
    const int index = CodeModuleOf(c, address);
    if (index < 0)
    {
        text.AddHex(address); // in no module (or not code of one): the raw address
        return;
    }
    StackModule& module = c.modules[index];
    module.used = true;
    text.Add(module.name);
    text.Add("+");
    text.AddHex(address - module.base);
}

// Appends "stack=... scan=... modules=...\r\n" (at most ~2000 characters) for the current thread's fault in `context`.
template <int Size>
void AddStackLine(TextBuffer<Size>& text, StackCapture& c, const CONTEXT* context)
{
    c.frameCount = c.scanCount = c.moduleCount = 0;
    const auto* tib = reinterpret_cast<const NT_TIB*>(NtCurrentTeb());
    c.stackLow = reinterpret_cast<std::uint64_t>(tib->StackLimit);
    c.stackHigh = reinterpret_cast<std::uint64_t>(tib->StackBase);
    if (context)
    {
        CaptureFrames(c, context);
#if defined(_M_X64)
        ScanStack(c, context->Rsp);
#endif
    }
    const int start = text.length;
    text.Add("stack=");
    for (int i = 0; i < c.frameCount; ++i)
    {
        if (text.length - start > 1100) { text.Add(",..."); break; }
        if (i > 0) text.Add(",");
        AddCodeAddress(text, c, c.frames[i]);
    }
    if (c.frameCount == 0) text.Add("none");
    text.Add(" scan=");
    for (int i = 0; i < c.scanCount; ++i)
    {
        if (text.length - start > 1550) { text.Add(",..."); break; }
        if (i > 0) text.Add(",");
        AddCodeAddress(text, c, c.scan[i]);
    }
    if (c.scanCount == 0) text.Add("none");
    text.Add(" modules=");
    bool first = true;
    for (int i = 0; i < c.moduleCount; ++i)
    {
        const StackModule& module = c.modules[i];
        if (!module.used) continue;
        if (text.length - start > 1900) { text.Add(",..."); break; }
        if (!first) text.Add(",");
        first = false;
        text.Add(module.name);
        text.Add("@");
        text.AddHexDigits(module.timestamp, 8);
        text.Add(":");
        text.AddHexDigits(module.size);
    }
    if (first) text.Add("none");
    text.Add("\r\n");
}

// 5.2.7 (review): what the faulting thread was doing for Glide (stage / route / elapsed), and how many threads are in each stage now.
template <int Size>
void AddActivity(TextBuffer<Size>& text, DWORD threadId)
{
    GlideActivity activity{};
    text.Add(" activity=");
    if (GlideActivityOf(threadId, &activity))
    {
        text.Add(GlideStageName(activity.stage)); // ':' not '/': crash.log never holds a path separator
        text.Add(":");
        text.Add(GlideRouteName(activity.route));
        text.Add(":");
        text.AddDecimal(GlideElapsedMs(activity.since, GlideTickNow()));
        text.Add("ms");
    }
    else text.Add("none");
    text.Add(" busy=load:");
    text.AddDecimal(static_cast<std::uint64_t>(GlideActivityBusy(GlideStageLoad)));
    text.Add(",render:");
    text.AddDecimal(static_cast<std::uint64_t>(GlideActivityBusy(GlideStageRender)));
    text.Add(",shell:");
    text.AddDecimal(static_cast<std::uint64_t>(GlideActivityBusy(GlideStageShell)));
    text.Add(",decode:");
    text.AddDecimal(static_cast<std::uint64_t>(GlideActivityBusy(GlideStageDecode)));
}

// The first line of an entry (kind, code, address, region or module, access, thread, PDF engine state), ending in "\r\n".
template <int Size>
void AddShortLine(TextBuffer<Size>& text, const char* kind, const EXCEPTION_RECORD* record, DWORD threadId, int guardDepth,
                  const GlideFault* fault)
{
    AddTimestamp(text);
    text.Add(" ");
    text.Add(kind);
    if (g_version[0]) { text.Add(" v"); text.Add(g_version); }
    text.Add(g_identity);
    AddActivity(text, threadId);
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
    text.Add("\r\n");
}

// The entry the faulting thread writes itself: the short line plus the stack line (5.2.7), formatted in a static buffer, no loader
// lock, no allocation, appended in one write. If the buffer is in use (a fault on another thread at the same moment), the short
// line alone, from a buffer on this stack.
void WriteShortLine(const char* kind, const EXCEPTION_RECORD* record, DWORD threadId, int guardDepth, const GlideFault* fault,
                    const CONTEXT* context)
{
    if (InterlockedCompareExchange(&g_stackBusy, 1, 0) == 0)
    {
        auto& text = g_stack.line;
        text.length = 0;
        text.data[0] = 0;
        AddShortLine(text, kind, record, threadId, guardDepth, fault);
        AddStackLine(text, g_stack, context);
        text.Add("\r\n");
        AppendRaw(text.data, text.length);
        InterlockedExchange(&g_stackBusy, 0);
        return;
    }
    ShortText text;
    AddShortLine(text, kind, record, threadId, guardDepth, fault);
    text.Add("stack=busy\r\n\r\n");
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
    // 5.2.9: truncating form (-1 when it does not fit): swprintf_s would end the process through the invalid-parameter handler.
    if (_snwprintf_s(path, pathChars, _TRUNCATE, L"%s\\glide-%04u%02u%02u-%02u%02u%02u%03u-%lu.dmp", g_dumpFolder, now.wYear, now.wMonth,
                     now.wDay, now.wHour, now.wMinute, now.wSecond, now.wMilliseconds, GetCurrentProcessId()) < 0)
    {
        path[0] = 0;
        return false;
    }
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

// 5.2.7 (review): the reporter works on its OWN copy of the exception record and context (static storage, no allocation), never on the
// faulting thread's: once the bounded wait below gives up, that thread goes on (and its stack, holding the originals, is reused or
// gone) while a slow reporter may still be reading. One job per process at a time; after a timeout the reporter stays "busy" for good,
// so these copies are never overwritten under it.
EXCEPTION_RECORD g_jobRecord{};
alignas(16) CONTEXT g_jobContext{};
EXCEPTION_POINTERS g_jobPointers{};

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
    text.Add(g_identity);
    AddActivity(text, job.threadId);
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
        if (const LONG delay = g_testReporterDelayMs) Sleep(static_cast<DWORD>(delay));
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
    if (job.pointers)
    {
        g_jobRecord = job.pointers->ExceptionRecord ? *job.pointers->ExceptionRecord : EXCEPTION_RECORD{};
        g_jobRecord.ExceptionRecord = nullptr; // a chained record lives in the faulting thread's memory: not followed
        if (job.pointers->ContextRecord)
        {
            memcpy(&g_jobContext, job.pointers->ContextRecord, sizeof(CONTEXT));
            g_jobContext.ContextFlags &= ~0x40UL; // CONTEXT_XSTATE's own bit: the extended state is not in the copy
        }
        g_jobPointers.ExceptionRecord = job.pointers->ExceptionRecord ? &g_jobRecord : nullptr;
        g_jobPointers.ContextRecord = job.pointers->ContextRecord ? &g_jobContext : nullptr;
        g_job.pointers = &g_jobPointers;
    }
    ResetEvent(g_reportDone);
    SetEvent(g_reportRequest);
    if (WaitForSingleObject(g_reportDone, g_reportWaitMs) != WAIT_OBJECT_0) return false;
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
// 5.2.7 (review): a filter we chain to must still be code in a loaded module (its DLL may have been unloaded since it was installed:
// calling it would jump into freed memory from inside the crash handler). VirtualQuery only: no lock, no allocation.
bool CallableFilter(LPTOP_LEVEL_EXCEPTION_FILTER filter)
{
    if (!filter) return false;
    bool executable = false;
    return RegionOf(reinterpret_cast<const void*>(filter), &executable) == Region::Image && executable;
}

LONG WINAPI Filter(EXCEPTION_POINTERS* pointers)
{
    if (t_inFilter) return EXCEPTION_CONTINUE_SEARCH; // a filter we chain to called back into this one
    t_inFilter = true;
    // 5.2.7 (review): up to kMaxUnhandledReports per process (5.2.6: one). Windows components call the unhandled-exception filter
    // themselves for exceptions they then swallow (the reporter's 0xC0000002 raised on a pool thread); with one report that earlier
    // exception could use it up and the fatal fault got no line. A counter (interlocked), so two threads never share one report.
    if (pointers && InterlockedIncrement(&g_captured) <= kMaxUnhandledReports)
    {
        const EXCEPTION_RECORD* record = pointers->ExceptionRecord;
        const DWORD threadId = GetCurrentThreadId();
        WriteShortLine("native_unhandled_exception", record, threadId, g_glideGuardDepth, nullptr, pointers->ContextRecord);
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
    if (replacement && replacement != Filter && CallableFilter(replacement)) result = replacement(pointers);
    if (result == EXCEPTION_CONTINUE_SEARCH && g_previous && g_previous != Filter && g_previous != replacement && CallableFilter(g_previous))
        result = g_previous(pointers);
    t_inFilter = false;
    return result;
}

// ---- the first-chance vectored handler (5.2.6) --------------------------------------------------------------------------------
LONG CALLBACK FirstChance(EXCEPTION_POINTERS* pointers)
{
    if (!pointers || !pointers->ExceptionRecord || t_inVectored) return EXCEPTION_CONTINUE_SEARCH;
    const EXCEPTION_RECORD* record = pointers->ExceptionRecord;
    const DWORD code = record->ExceptionCode;
    if (code == kStatusNotImplemented)
    {
        // 5.2.7 (review): STATUS_NOT_IMPLEMENTED, also when its raiser handles it: on the reporter's PC one was raised on a pool thread
        // just before the fatal call to 0xD. A line with the stack (who raised it), at most kMaxNotImplementedLines per process; nothing
        // is handled, nothing allocated, no lock taken.
        if (InterlockedIncrement(&g_notImplementedLines) <= kMaxNotImplementedLines)
        {
            t_inVectored = true;
            WriteShortLine("first_chance_not_implemented", record, GetCurrentThreadId(), g_glideGuardDepth, nullptr, pointers->ContextRecord);
            t_inVectored = false;
        }
        return EXCEPTION_CONTINUE_SEARCH;
    }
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
                WriteShortLine("first_chance_fault_guarded", record, threadId, g_glideGuardDepth, nullptr, pointers->ContextRecord);
        }
        else if (InterlockedCompareExchange(&g_firstChance, 1, 0) == 0)
        {
            WriteShortLine("first_chance_fault", record, threadId, g_glideGuardDepth, nullptr, pointers->ContextRecord);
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

// 5.2.7 (review): " pid=<id> started=<process start, UTC> role=ui|helper" for every entry. No path, no user name.
void BuildIdentity()
{
    FILETIME creation{}, exited{}, kernel{}, user{};
    SYSTEMTIME start{};
    if (GetProcessTimes(GetCurrentProcess(), &creation, &exited, &kernel, &user) && FileTimeToSystemTime(&creation, &start))
        sprintf_s(g_started, "%04u-%02u-%02uT%02u:%02u:%02uZ", start.wYear, start.wMonth, start.wDay, start.wHour, start.wMinute, start.wSecond);
    sprintf_s(g_identity, " pid=%lu started=%s role=%s", GetCurrentProcessId(), g_started, g_role == 1 ? "helper" : "ui");
}

// Tests (kind 6): raises STATUS_NOT_IMPLEMENTED and handles it, as a Windows component would.
int RaiseHandledNotImplemented()
{
    __try { RaiseException(kStatusNotImplemented, 0, 0, nullptr); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return 1; }
    return 0;
}

// Tests (kind 7): a fault on a thread that said what it does for Glide.
DWORD WINAPI FaultingRenderThread(LPVOID)
{
    GlideActivitySet(GlideStageRender, GlideRouteShared);
    Sleep(30);
    volatile int* nowhere = nullptr;
    *nowhere = 1;
    return 0;
}

// The NT form of a DOS path for NtCreateFile: C:\x -> \??\C:\x, \\server\share\x -> \??\UNC\server\share\x.
void ToNtPath(const wchar_t* dos, wchar_t* nt, size_t ntChars)
{
    nt[0] = 0;
    if (!dos || !*dos) return;
    // 5.2.9: truncating forms; a path that does not fit leaves `nt` empty (the CreateFileW fallback is used) instead of ending the process.
    int written;
    if (wcsncmp(dos, L"\\\\?\\", 4) == 0) written = _snwprintf_s(nt, ntChars, _TRUNCATE, L"\\??\\%s", dos + 4);
    else if (wcsncmp(dos, L"\\\\", 2) == 0) written = _snwprintf_s(nt, ntChars, _TRUNCATE, L"\\??\\UNC\\%s", dos + 2);
    else written = _snwprintf_s(nt, ntChars, _TRUNCATE, L"\\??\\%s", dos);
    if (written < 0) nt[0] = 0;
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
    WriteShortLine(kind, pointers->ExceptionRecord, GetCurrentThreadId(), g_glideGuardDepth, &fault, pointers->ContextRecord);
}

const char* GlideCrashIdentityText() { return g_identity; }

// 5.2.7 (review): role 1 = the decode helper. Its entries go to the same crash.log as the UI process's (one file for the reporter),
// marked role=helper; its dumps to crash-dumps\helper (so they never prune the UI process's). Call after GlideInstallCrashCapture.
extern "C" __declspec(dllexport) int __cdecl GlideSetCrashRole(int role)
{
    g_role = role == 1 ? 1 : 0;
    if (g_role == 1 && g_folder[0])
    {
        // 5.2.9: truncating form; a folder too long for the buffer means no dumps (never a cut-off path, never a process end).
        if (_snwprintf_s(g_dumpFolder, _TRUNCATE, L"%s\\crash-dumps\\helper", g_folder) < 0) g_dumpFolder[0] = 0;
        if (g_dumpFolder[0]) CreateDirectoryW(g_dumpFolder, nullptr);
    }
    BuildIdentity();
    return g_role;
}

// Installs the capture (once). `folder` is %LOCALAPPDATA%\Glide; `version` goes into the crash.log lines. Returns 1 when installed.
extern "C" __declspec(dllexport) int __cdecl GlideInstallCrashCapture(const wchar_t* folder, const wchar_t* version)
{
    if (!folder || !*folder) return 0;
    if (InterlockedCompareExchange(&g_installed, 1, 0) != 0) return 1;
    // 5.2.9: truncating forms throughout. A data folder too long for these buffers means no crash.log and no dumps (the handlers are
    // still installed); never a cut-off path, and never the invalid-parameter handler that swprintf_s calls on overflow (process end).
    if (wcsncpy_s(g_folder, folder, _TRUNCATE) != 0) g_folder[0] = 0;
    if (!g_folder[0] || _snwprintf_s(g_dumpFolder, _TRUNCATE, L"%s\\crash-dumps", g_folder) < 0) g_dumpFolder[0] = 0;
    if (g_dumpFolder[0]) CreateDirectoryW(g_dumpFolder, nullptr);
    if (!g_folder[0] || _snwprintf_s(g_logPath, _TRUNCATE, L"%s\\crash.log", g_folder) < 0) g_logPath[0] = 0;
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
    if (kernel) g_mappedFileName = reinterpret_cast<GetMappedFileNameFn>(GetProcAddress(kernel, "K32GetMappedFileNameW"));
    g_exe = GetModuleHandleW(nullptr);
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                       reinterpret_cast<LPCWSTR>(&GlideInstallCrashCapture), &g_self);
    BuildIdentity();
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
        text.Add(g_identity);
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
    case 5:
    {
        // 5.2.7 (review): a slow reporter. The faulting thread gives up waiting after 100 ms and destroys its exception record and
        // context; the reporter, still busy for 600 ms, must write the details from its own copy (the right code), never the originals.
        InterlockedExchange(&g_testExitAfterReport, 0);
        g_reportWaitMs = 100;
        InterlockedExchange(&g_testReporterDelayMs, 600);
        EXCEPTION_RECORD record{};
        record.ExceptionCode = EXCEPTION_ACCESS_VIOLATION;
        record.ExceptionAddress = reinterpret_cast<void*>(&GlideCrashCaptureSelfTestFault);
        CONTEXT context{};
        RtlCaptureContext(&context);
        EXCEPTION_POINTERS fault{ &record, &context };
        Filter(&fault);
        record.ExceptionCode = 0x11111111;
        record.ExceptionAddress = nullptr;
        SecureZeroMemory(&context, sizeof(context));
        Sleep(2500);
        TerminateProcess(GetCurrentProcess(), 0x7E57);
        break;
    }
    case 6:
    {
        // 5.2.7 (review): four handled STATUS_NOT_IMPLEMENTED exceptions: three first-chance lines, and the process lives on.
        InterlockedExchange(&g_testExitAfterReport, 0);
        for (int i = 0; i < 4; ++i) RaiseHandledNotImplemented();
        TerminateProcess(GetCurrentProcess(), 0x7E57);
        break;
    }
    case 7:
    {
        // 5.2.7 (review): the decode helper's role and a thread's activity on the crash line.
        GlideSetCrashRole(1);
        const HANDLE thread = CreateThread(nullptr, 0, FaultingRenderThread, nullptr, 0, nullptr);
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
    case 4:
    {
        // 5.2.7 (review): four unhandled exceptions reach the filter in one process (the first one a 0xC0000002 a component would
        // swallow); the first three are reported. The filter chained to first is a function whose module is gone (freed memory): calling
        // it would crash inside the handler, so it must be skipped. The process lives on through all four, then ends itself.
        InterlockedExchange(&g_testExitAfterReport, 0);
        void* gone = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
        if (gone) VirtualFree(gone, 0, MEM_RELEASE);
        g_replacement = reinterpret_cast<LPTOP_LEVEL_EXCEPTION_FILTER>(gone);
        g_previous = nullptr;
        const DWORD codes[] = { 0xC0000002, EXCEPTION_ACCESS_VIOLATION, EXCEPTION_ACCESS_VIOLATION, EXCEPTION_ACCESS_VIOLATION };
        for (const DWORD code : codes)
        {
            EXCEPTION_RECORD record{};
            record.ExceptionCode = code;
            record.ExceptionAddress = reinterpret_cast<void*>(&GlideCrashCaptureSelfTestFault);
            CONTEXT context{};
            RtlCaptureContext(&context);
            EXCEPTION_POINTERS fault{ &record, &context };
            Filter(&fault);
        }
        TerminateProcess(GetCurrentProcess(), 0x7E57);
        break;
    }
    default:
        return 0;
    }
    return 0;
}
