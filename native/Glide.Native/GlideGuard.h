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
#include <exception>

int GlideGuardFilter(unsigned long code, EXCEPTION_POINTERS* pointers);
void GlideGuardRecovered(unsigned long code);

// 5.2.7 (review): the one clock of the native code. GlideTickNow() is GetTickCount64() unless a test injected a clock
// (GlideSetTestClock); GlideElapsedMs() saturates at 0 when `now` is before `since` (an injected clock, a value from another source),
// so an elapsed time can never wrap around to ~2^64 and trip a time limit. Every time decision uses both.
unsigned long long GlideTickNow();
inline unsigned long long GlideElapsedMs(unsigned long long since, unsigned long long now) { return now > since ? now - since : 0; }

// 5.2.7 (review): what a thread is doing for Glide, for crash.log (path-free). A small process-wide table keyed by thread id, written
// with interlocked operations only, read lock-free by the crash capture (also for another thread than the one crashing).
enum GlideStage : int { GlideStageNone = 0, GlideStageDecode = 1, GlideStageLoad = 2, GlideStageRender = 3, GlideStageShell = 4 };
enum GlideRoute : int { GlideRouteNone = 0, GlideRouteShared = 1, GlideRoutePerRender = 2, GlideRouteStream = 3, GlideRouteFallback = 4 };
struct GlideActivity { int stage; int route; unsigned long long since; };
// Sets this thread's activity; returns the previous one (restore it with GlideActivitySet when done).
GlideActivity GlideActivitySet(int stage, int route);
void GlideActivityRestore(const GlideActivity& previous);
bool GlideActivityOf(unsigned long threadId, GlideActivity* activity); // false when the thread is doing nothing for Glide
int GlideActivityBusy(int stage);                                      // threads in `stage` now (any thread)
const char* GlideStageName(int stage);
const char* GlideRouteName(int route);

struct GlideActivityScope
{
    GlideActivity previous;
    GlideActivityScope(int stage, int route) : previous(GlideActivitySet(stage, route)) {}
    ~GlideActivityScope() { GlideActivityRestore(previous); }
    GlideActivityScope(const GlideActivityScope&) = delete;
    GlideActivityScope& operator=(const GlideActivityScope&) = delete;
};

// 5.2.5: how many guarded calls this thread is inside (the crash capture, GlideCrashCapture.cpp, reports it: a fatal fault on a
// thread that is inside a Glide export happened in a decode Glide asked for).
extern thread_local int g_glideGuardDepth;

GlideActivity GlideActivityMarkDecode(bool* marked); // 5.2.7 (review): "decode" for an outermost guarded call that set no stage itself

// 5.2.9: a C++ exception (std::bad_alloc from a large picture) is an ordinary failed call, not a native fault. GlideGuardFilter lets it
// pass (it is not survivable), and every guarded body runs through GlideCatchCpp, so it is caught as C++ right inside the guard
// (destructors run, nothing is recorded, the file is not skipped) and the call returns `failure`. This also means no C++ exception
// ever leaves a guarded export. A separate function because a function with __try cannot also hold try / catch.
template <typename Body>
int GlideCatchCpp(Body& body, int failure)
{
    try { return body(); }
    catch (...) { return failure; }
}

template <typename Body>
int GlideGuarded(Body& body, int failure)
{
    bool marked = false;
    const GlideActivity previous = g_glideGuardDepth == 0 ? GlideActivityMarkDecode(&marked) : GlideActivity{};
    ++g_glideGuardDepth;
    int result;
    __try
    {
        result = GlideCatchCpp(body, failure);
    }
    __except (GlideGuardFilter(GetExceptionCode(), GetExceptionInformation()))
    {
        GlideGuardRecovered(GetExceptionCode());
        result = failure;
    }
    --g_glideGuardDepth;
    if (marked) GlideActivityRestore(previous);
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
    // 5.2.7: gives the helpers back now (before GlideRethrowCallerFault, which skips destructors).
    void Release() { GlideReleaseHelperThreads(granted); granted = 0; }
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
// 5.2.7 (review): " pid=... started=... role=ui|helper" for a crash.log entry written elsewhere (path-free; empty before install).
const char* GlideCrashIdentityText();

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
    // 5.2.7 (review): WARP / Direct2D devices created per route, so a log can never show "1 device" for a folder that used per-render
    // devices: the shared engine (normally 1), per-render (mode perrender), the bounded fallback beside a stuck shared engine, stream renders.
    int sharedDevices;
    int perRenderDevices;
    int fallbackDevices;
    int streamRenders;
    int engineApartment; // CoGetApartmentType of the engine thread (-1 unknown, 0 STA, 1 MTA, 2 NA, 3 main STA)
    int renderApartment; // the same for the last PDF worker thread that rendered
    int apartmentRefused; // renders refused because their thread was not in the multithreaded apartment
};
void GlidePdfReadCrashState(GlidePdfCrashState* state);


// 5.2.7 (GitHub issue #7): the calling thread's own share of a job split over helper threads (bands, tiles, row chunks) runs under
// the guard too (GlideGuardedCall), so a fault there can never skip the join. Before, it unwound straight to the export's guard: the
// helper threads kept running with references into the dead stack frame and kept writing into the destination, which the managed
// caller had already unlocked and disposed (a locked Avalonia bitmap) or freed: writes into freed memory and into a reused stack,
// the kind of damage that later makes another thread call through garbage. After the join the caller re-raises the fault with
// GlideRethrowCallerFault: the export's guard then fails the call exactly as before (the original fault stays this thread's record).
[[noreturn]] void GlideRethrowCallerFault();

// Runs the expression under the guard and returns its int result, or `failure` after a fault.
#define GLIDE_GUARDED(failure, ...) \
    ([&]() -> int { auto glideGuardedBody = [&]() -> int { return (__VA_ARGS__); }; return GlideGuarded(glideGuardedBody, (failure)); }())

// 5.2.7 (review): the calling thread's share of a job split over helper threads. Run() executes it under the guard; Finish(), called
// after the join, makes the call end as the share did: a fault is re-raised to the export's guard (recorded against the file, as for any
// fault), a C++ exception (std::bad_alloc from a large buffer) is re-thrown AS ITSELF, so the export's own catch turns it into an
// ordinary failed decode, never a "native fault" that would get the file skipped.
struct GlideCallerShare
{
    int state = 1; // 1 finished, 0 a fault (recorded on this thread), 2 a C++ exception (kept in `thrown`)
    std::exception_ptr thrown;

    template <typename Fn, typename... Args>
    void Run(Fn& fn, Args... args)
    {
        auto body = [&]() -> int
        {
            try { fn(args...); return 1; }
            catch (...) { thrown = std::current_exception(); return 2; }
        };
        state = GlideGuarded(body, 0);
    }

    bool Ok() const { return state == 1; }

    void Finish(GlideHelperThreads* helpers)
    {
        if (state == 0)
        {
            if (helpers) helpers->Release(); // GlideRethrowCallerFault skips destructors
            GlideRethrowCallerFault();
        }
        if (state == 2) std::rethrow_exception(thrown);
    }
};

// For threads a decoder starts itself (they are not under the export's guard): runs fn(args...) under the guard, false after a
// fault or a C++ exception (GlideCatchCpp). The file is memory-mapped in several decoders, so a page that cannot be read faults on whichever thread touches it.
template <typename Fn, typename... Args>
bool GlideGuardedCall(Fn& fn, Args... args)
{
    auto body = [&]() -> int { fn(args...); return 1; };
    return GlideGuarded(body, 0) != 0;
}
