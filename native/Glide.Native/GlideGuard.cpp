// See GlideGuard.h. The filter decides which faults a decode may survive and remembers the last one per thread.
#include "GlideGuard.h"
#include <malloc.h>
#include <cwchar>

namespace
{
constexpr unsigned long kCppException = 0xE06D7363UL; // a C++ exception that left the decoder

struct Fault
{
    std::uint32_t code = 0;
    std::uint64_t address = 0;
    std::uint64_t offset = 0;
    wchar_t module[64] = {};
};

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
    case kCppException:
        return true;
    default:
        return false;
    }
}
} // namespace

int GlideGuardFilter(unsigned long code, EXCEPTION_POINTERS* pointers)
{
    if (!Survivable(code)) return EXCEPTION_CONTINUE_SEARCH;
    t_fault = {};
    t_fault.code = static_cast<std::uint32_t>(code);
    const void* address = pointers && pointers->ExceptionRecord ? pointers->ExceptionRecord->ExceptionAddress : nullptr;
    t_fault.address = reinterpret_cast<std::uint64_t>(address);
    // After a stack overflow the guard page is gone: do as little as possible on this stack.
    if (code != EXCEPTION_STACK_OVERFLOW && address)
    {
        HMODULE module = nullptr;
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                               static_cast<LPCWSTR>(address), &module) && module)
        {
            t_fault.offset = t_fault.address - reinterpret_cast<std::uint64_t>(module);
            wchar_t full[MAX_PATH] = {};
            const DWORD length = GetModuleFileNameW(module, full, MAX_PATH);
            if (length > 0 && length < MAX_PATH)
            {
                const wchar_t* name = wcsrchr(full, L'\\');
                name = name ? name + 1 : full;
                wcsncpy_s(t_fault.module, name, _TRUNCATE);
            }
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
    case 3: throw 42;                                                            // a C++ exception leaving the decoder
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
