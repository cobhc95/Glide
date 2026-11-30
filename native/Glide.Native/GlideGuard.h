// 5.2.4 (GitHub issue #7, "Crashing"): every export that reads a file the user's folders hold runs inside a structured
// exception handler. A malformed or unusual file that makes a decoder (ours, libjpeg-turbo, libwebp, WIC and the codecs
// installed on the PC, the Windows PDF engine, a Shell thumbnail handler) read past a buffer, divide by zero or overflow its
// stack used to end the whole process without a word in crash.log; it now makes that one call fail like any undecodable file.
//
// The fault is remembered per thread (code, address, module) until GlideTakeNativeFault reads it: the managed crash guard
// (Glide.Imaging DecodeCrashGuard) then stops asking for that file and writes one line to crash.log.
//
// What this cannot catch: /GS stack-cookie failures and other __fastfail calls (0xC0000409), heap corruption the heap manager
// terminates on, and faults on threads the decoder started itself. DecodeCrashGuard's journal covers those: the files being
// decoded when the process ended are isolated, then skipped, on the next start.
//
// Destructors of the frames between the fault and the handler do not run (/EHsc): the call leaks what it held, which is the
// price of keeping the process alive.
#pragma once

#include <windows.h>
#include <cstdint>

int GlideGuardFilter(unsigned long code, EXCEPTION_POINTERS* pointers);
void GlideGuardRecovered(unsigned long code);

// 5.2.5: how many guarded calls this thread is inside (the crash capture, GlideCrashCapture.cpp, reports it: a fatal fault on a
// thread that is inside a Glide export happened in a decode Glide asked for).
extern thread_local int g_glideGuardDepth;

template <typename Body>
int GlideGuarded(Body& body, int failure)
{
    ++g_glideGuardDepth;
    int result;
    __try
    {
        result = body();
    }
    __except (GlideGuardFilter(GetExceptionCode(), GetExceptionInformation()))
    {
        GlideGuardRecovered(GetExceptionCode());
        result = failure;
    }
    --g_glideGuardDepth;
    return result;
}

// 5.2.5 (GitHub issue #7): the process's multithreaded apartment is kept alive for the whole process (CoIncrementMTAUsage, once,
// never decremented). Without it the MTA is torn down whenever the last thread in it calls CoUninitialize, while work the Windows
// Runtime, WIC or the Shell started on their own threads (a PDF load that was cancelled, a thumbnail-cache lookup) may still run,
// and the DLLs or objects that work uses can be unloaded or freed under it: a fault on a thread Glide does not own, in no module.
// Every native entry point that initialises COM goes through GlideCoInitializeMta. combase is resolved at run time (no new import).
void GlideKeepMtaAlive();
HRESULT GlideCoInitializeMta();

// 5.2.5: helper threads the native decoders start for one call (band, tile and row workers) come from one process-wide budget
// (twice the logical processors, 8..64). With many thumbnail lanes each decoding a large TIFF / JPEG / BMP at once, every call
// used to start up to 8 threads of its own: hundreds of threads, each with its stack. A call that gets fewer helpers than it asked
// for does the rest on its own thread, so the result is the same.
unsigned GlideAcquireHelperThreads(unsigned wanted);
void GlideReleaseHelperThreads(unsigned granted);

struct GlideHelperThreads
{
    unsigned granted;
    explicit GlideHelperThreads(unsigned wanted) : granted(GlideAcquireHelperThreads(wanted)) {}
    ~GlideHelperThreads() { GlideReleaseHelperThreads(granted); }
    GlideHelperThreads(const GlideHelperThreads&) = delete;
    GlideHelperThreads& operator=(const GlideHelperThreads&) = delete;
};

// 5.2.6 (GitHub issue #7): the fault a guard caught, as GlideTakeNativeFault reports it. A fault caught on the PDF engine thread
// (GlidePdf.cpp) is handed to the worker thread whose render it was, so the managed crash guard sees it on that worker.
struct GlideFault
{
    std::uint32_t code = 0;
    std::uint64_t address = 0;
    std::uint64_t offset = 0;
    wchar_t module[64] = {};
};
GlideFault GlideGuardTakeThreadFault();              // this thread's last caught fault (cleared)
void GlideGuardPutThreadFault(const GlideFault& fault); // makes `fault` this thread's last caught fault
bool GlideGuardSurvivable(unsigned long code);       // the exception codes a guard recovers from

// 5.2.6: crash capture services (GlideCrashCapture.cpp). Both are safe to call before the capture is installed (they do nothing).
// Called from an __except filter of a guard that is about to recover from a fault inside the PDF engine or WARP: writes one crash.log
// line naming the faulting module (or "no module" and the address) and a minidump, once per process. The process is NOT ended.
void GlideReportRecoveredFault(const char* kind, EXCEPTION_POINTERS* pointers);

// 5.2.6: what the PDF engine is doing (GlidePdf.cpp), for every crash line. Plain atomic reads: safe while crashing.
struct GlidePdfCrashState
{
    int mode;          // 0 shared, 1 perrender, 2 stream, 3 off
    int faulted;       // 1 once a fault inside the engine was caught (the engine is off for the session)
    int stuck;         // 1 once a draw ran past the stuck limit (no more work is sent to the shared engine)
    int stuckLoads;    // loads / renders leaked because the engine never confirmed they ended
    int engineReady;   // 1 when the long-lived engine (WARP device, Direct2D, renderer) exists
    int drawing;       // 1 while the engine thread draws a page
    unsigned drawingMs; // how long the current draw has run
    int queued;        // renders waiting for the engine thread
};
void GlidePdfReadCrashState(GlidePdfCrashState* state);

// Runs the expression under the guard and returns its int result, or `failure` after a fault.
#define GLIDE_GUARDED(failure, ...) \
    ([&]() -> int { auto glideGuardedBody = [&]() -> int { return (__VA_ARGS__); }; return GlideGuarded(glideGuardedBody, (failure)); }())

// For threads a decoder starts itself (they are not under the export's guard): runs fn(args...) under the guard, false after a
// fault. The file is memory-mapped in several decoders, so a page that cannot be read faults on whichever thread touches it.
template <typename Fn, typename... Args>
bool GlideGuardedCall(Fn& fn, Args... args)
{
    auto body = [&]() -> int { fn(args...); return 1; };
    return GlideGuarded(body, 0) != 0;
}
