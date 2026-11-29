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

template <typename Body>
int GlideGuarded(Body& body, int failure)
{
    __try
    {
        return body();
    }
    __except (GlideGuardFilter(GetExceptionCode(), GetExceptionInformation()))
    {
        GlideGuardRecovered(GetExceptionCode());
        return failure;
    }
}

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
