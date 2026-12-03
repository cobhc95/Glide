// 5.2.2: PDF pages rendered by the PDF engine that ships with Windows 10 / 11 (Windows.Data.Pdf), drawn with Direct2D
// (IPdfRendererNative::RenderPageToDeviceContext). Nothing is bundled: no PDFium, no MuPDF, no extra DLL. Everything the
// engine needs is resolved at run time (combase, shcore, windows.data.pdf), so this file adds no import to Glide.Native.dll
// and a PC without the engine only loses PDF pages (the managed caller then shows "can't display" / the tile keeps its glyph).
//
// One call = one document open + one page: the caller hands over the whole file in memory (SHCreateMemStream copies it, so the
// file on disk is never held open and stays deletable), the page count and the page size come back with every call, and a
// destination size of 0 only reports them. The managed side runs the call on a PDF worker under a time limit
// (PdfPageRenderer, ShellPreviewGuard), so a document that takes too long can never hold the UI.
//
// 5.2.6 (GitHub issue #7): ONE long-lived render engine per process. Before, every render created and destroyed its own software
// (WARP) Direct3D 11 device, Direct2D factory / device / context and IPdfRendererNative: about 100 times for a folder of 100 PDFs,
// 2-3 at once. WARP compiles its rasteriser code into heap memory, and the reporter's crash was execution in heap memory belonging
// to no module, right after that churn. Now (mode "shared", the default) the engine objects are created once, on one dedicated
// long-lived MTA thread ("Glide PDF engine"), and are never destroyed (which also keeps d3d10warp.dll loaded for the process).
// Every page is drawn by that thread, one at a time; document load and page fetch stay on the PDF workers (different documents,
// the same multithreaded apartment). Per-render objects (render target, staging texture, Direct2D bitmap) are created and released
// inside one draw, and the page and document are released by the worker after its draw ended, never after anything engine-level.
// The page is drawn on an opaque white background exactly as before. Output: premultiplied BGRA, allocated with CoTaskMemAlloc
// (free it with GlideFreeImageBuffer).
//
// Diagnostic modes (GLIDE_PDF_MODE, set by the managed side through GlidePdfSetMode): "perrender" = the 5.2.5 behaviour (a device
// per render, drawn on the worker; release order fixed), "stream" = PdfPage.RenderToStreamAsync (the engine's own rasteriser, no
// Direct3D device of Glide's; the PNG it writes is read back with WIC), "off" = no PDF rendering at all.
#include "GlideGuard.h"
#include <windows.h>
#include <objbase.h>
#include <roapi.h>
#include <winstring.h>
#include <shcore.h>
#include <shlwapi.h>
#include <wincodec.h>
#include <d3d11.h>
#include <dxgi.h>
#include <d2d1_3.h>
#include <windows.foundation.h>
#include <windows.storage.streams.h>
#include <windows.ui.h>
#include <windows.data.pdf.h>
#include <windows.data.pdf.interop.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <new>

namespace
{
struct PdfDecodedImage
{
    std::uint32_t width;
    std::uint32_t height;
    std::uint32_t stride;
    std::uint64_t bufferBytes;
    void* data;
};

struct PdfPageInfo
{
    std::uint32_t pageCount;
    float width;  // the page as displayed (rotation and crop box applied), in device-independent pixels (1/96 inch)
    float height;
};

constexpr int kStatusFailed = 0;
constexpr int kStatusOk = 1;
constexpr int kStatusPasswordProtected = 2;
constexpr int kStatusPageOutOfRange = 3;
// 5.2.6: the shared engine was busy (another page is still being drawn): nothing is wrong with this document; try it again later.
constexpr int kStatusEngineBusy = 4;
constexpr std::uint32_t kMaxSide = 8192;
constexpr DWORD kLoadTimeoutMs = 8000;
// 5.2.6: how long a render may wait for the engine thread before it gives up with kStatusEngineBusy (draws take tens of ms, so only a
// slow or hung draw gets here). Clearly shorter than the managed time limit (PdfPageRenderer.Timeout, 8 s), so the caller gets "busy,
// try later" back before it would give up on the file and remember it as hanging. Counted from the start of the call: the load is part
// of the same limit.
DWORD g_engineQueueWaitMs = 4000;
DWORD g_callBudgetMs = 6000;
// 5.2.6: a draw running longer than this marks the engine stuck for the session: no more work is sent to it, and the following PDFs
// draw with a device of their own on their worker (as when the engine thread cannot start).
DWORD g_engineStuckMs = 10000;

enum PdfMode : int
{
    kModeShared = 0,
    kModePerRender = 1,
    kModeStream = 2,
    kModeOff = 3,
};

template <typename T>
void SafeRelease(T*& pointer)
{
    if (pointer)
    {
        pointer->Release();
        pointer = nullptr;
    }
}

using RoGetActivationFactoryFn = HRESULT(WINAPI*)(HSTRING, REFIID, void**);
using RoActivateInstanceFn = HRESULT(WINAPI*)(HSTRING, IInspectable**);
using WindowsCreateStringReferenceFn = HRESULT(WINAPI*)(PCWSTR, UINT32, HSTRING_HEADER*, HSTRING*);
using CreateRandomAccessStreamOverStreamFn = HRESULT(WINAPI*)(IStream*, BSOS_OPTIONS, REFIID, void**);
using CreateStreamOverRandomAccessStreamFn = HRESULT(WINAPI*)(IUnknown*, REFIID, void**);
using SetThreadDescriptionFn = HRESULT(WINAPI*)(HANDLE, PCWSTR);

struct Api
{
    RoGetActivationFactoryFn roGetActivationFactory = nullptr;
    RoActivateInstanceFn roActivateInstance = nullptr;
    WindowsCreateStringReferenceFn createStringReference = nullptr;
    CreateRandomAccessStreamOverStreamFn createStreamOverStream = nullptr;
    CreateStreamOverRandomAccessStreamFn createStreamOverRandomAccess = nullptr;
    PFN_PDF_CREATE_RENDERER createRenderer = nullptr;
    bool ok = false;
};

// The three modules are system DLLs the process already uses or can always load; they are never freed.
const Api& GetApi()
{
    static const Api api = []
    {
        Api a;
        const HMODULE combase = LoadLibraryExW(L"combase.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        const HMODULE shcore = LoadLibraryExW(L"shcore.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        const HMODULE pdf = LoadLibraryExW(L"windows.data.pdf.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!combase || !shcore || !pdf) return a;
        a.roGetActivationFactory = reinterpret_cast<RoGetActivationFactoryFn>(GetProcAddress(combase, "RoGetActivationFactory"));
        a.roActivateInstance = reinterpret_cast<RoActivateInstanceFn>(GetProcAddress(combase, "RoActivateInstance"));
        a.createStringReference = reinterpret_cast<WindowsCreateStringReferenceFn>(GetProcAddress(combase, "WindowsCreateStringReference"));
        a.createStreamOverStream = reinterpret_cast<CreateRandomAccessStreamOverStreamFn>(GetProcAddress(shcore, "CreateRandomAccessStreamOverStream"));
        a.createStreamOverRandomAccess = reinterpret_cast<CreateStreamOverRandomAccessStreamFn>(GetProcAddress(shcore, "CreateStreamOverRandomAccessStream"));
        a.createRenderer = reinterpret_cast<PFN_PDF_CREATE_RENDERER>(GetProcAddress(pdf, "PdfCreateRenderer"));
        a.ok = a.roGetActivationFactory && a.createStringReference && a.createStreamOverStream && a.createRenderer;
        return a;
    }();
    return api;
}

// 5.2.5 (GitHub issue #7): how long a load that was cancelled at the time limit may take to confirm that it ended.
constexpr DWORD kCancelGraceMs = 20000;

// 5.2.5: a fault inside the engine (or the WARP rasteriser under it) that the guard caught leaves their shared state (locks, worker
// threads, JIT-compiled rasteriser code) in an unknown state; using them again could fault on a thread Glide does not own, where
// nothing catches it. After one such fault the engine is not used again this session.
std::atomic<bool> g_engineFaulted{ false };
// Loads and stream renders leaked on purpose because the engine never confirmed they ended (5.2.6: every leak counts).
std::atomic<int> g_stuckLoads{ 0 };
std::atomic<int> g_mode{ kModeShared };
std::atomic<bool> g_engineStuck{ false };

// ---- completion notification ------------------------------------------------------------------------------------------------
// 5.2.6: after Cancel() a Windows Runtime async object may already report "Canceled" while its work still runs on a pool thread
// (the status changes when the cancel is requested; the work stops at its next check and only then fires Completed). Releasing
// the load's streams, memory and activation factory on "Canceled" alone could free them under that work. The Completed handler
// is the confirmation that the work is over; without it, everything the operation may still touch is leaked (like a load that
// never ends).
template <typename Handler, typename Operation>
class CompletionSignal final : public Handler
{
public:
    std::atomic<bool> fired{ false };

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** out) override
    {
        if (!out) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(Handler) || riid == __uuidof(IAgileObject))
        {
            *out = static_cast<Handler*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return m_refs.fetch_add(1) + 1; }
    ULONG STDMETHODCALLTYPE Release() override
    {
        const ULONG left = m_refs.fetch_sub(1) - 1;
        if (left == 0) delete this;
        return left;
    }
    HRESULT STDMETHODCALLTYPE Invoke(Operation*, ABI::Windows::Foundation::AsyncStatus) override
    {
        fired.store(true);
        return S_OK;
    }

private:
    std::atomic<ULONG> m_refs{ 1 };
};

using DocumentLoad = ABI::Windows::Foundation::IAsyncOperation<ABI::Windows::Data::Pdf::PdfDocument*>;
using DocumentLoadDone = CompletionSignal<ABI::Windows::Foundation::IAsyncOperationCompletedHandler<ABI::Windows::Data::Pdf::PdfDocument*>, DocumentLoad>;
using ActionDone = CompletionSignal<ABI::Windows::Foundation::IAsyncActionCompletedHandler, ABI::Windows::Foundation::IAsyncAction>;

enum class LoadWait
{
    Completed, // GetResults may be called
    Ended,     // cancelled or failed, and confirmed over: nothing still uses what the operation was given
    Stuck,     // not confirmed over: nothing it uses may be released (counted in g_stuckLoads)
};

// Waits for a Windows Runtime async operation by polling its status (no message pump, no continuation on this thread).
// 5.2.5: a load that outlived the limit is cancelled and the wait goes on. 5.2.6: a terminal status reached after Cancel() (or a
// "Canceled" nobody asked for) only counts once the operation's Completed handler fired (`finished`); a load that never confirms it
// within the grace period is leaked on purpose (Stuck), with everything it may touch, and its thread never leaves the apartment.
// `finished` null = no handler could be registered: nothing after a cancel can be confirmed.
LoadWait WaitForOperation(IUnknown* operation, const std::atomic<bool>* finished, DWORD timeoutMs, HRESULT& result)
{
    ABI::Windows::Foundation::IAsyncInfo* info = nullptr;
    result = operation->QueryInterface(IID_PPV_ARGS(&info));
    if (FAILED(result) || !info)
    {
        if (SUCCEEDED(result)) result = E_NOINTERFACE;
        g_stuckLoads.fetch_add(1);
        return LoadWait::Stuck; // its state cannot be read: assume it still runs
    }
    const ULONGLONG started = GlideTickNow();
    ULONGLONG cancelledAt = 0;
    bool cancelRequested = false;
    for (int spin = 0;; ++spin)
    {
        ABI::Windows::Foundation::AsyncStatus status{};
        const HRESULT read = info->get_Status(&status);
        if (FAILED(read))
        {
            result = read;
            g_stuckLoads.fetch_add(1);
            return LoadWait::Stuck; // `info` is not released either
        }
        const ULONGLONG now = GlideTickNow();
        if (status != ABI::Windows::Foundation::AsyncStatus::Started)
        {
            // Completed or Error before anybody cancelled: the work itself reported its end. Anything else needs the handler.
            // 5.2.7 (issue #7): with a handler registered, only the handler confirms the end, for Completed and Error too. The status
            // changes before the operation has called its Completed delegate on a pool thread; releasing the operation, the streams and
            // the document copy at that moment raced the end of that pool-thread work. The handler normally fires within microseconds.
            const bool endedOnItsOwn = !cancelRequested && status != ABI::Windows::Foundation::AsyncStatus::Canceled;
            const bool confirmed = finished ? finished->load() : endedOnItsOwn;
            if (confirmed)
            {
                if (status == ABI::Windows::Foundation::AsyncStatus::Completed && !cancelRequested)
                {
                    info->Release();
                    result = S_OK;
                    return LoadWait::Completed;
                }
                if (status == ABI::Windows::Foundation::AsyncStatus::Error)
                {
                    HRESULT error = E_FAIL;
                    info->get_ErrorCode(&error);
                    result = FAILED(error) ? error : E_FAIL;
                }
                else result = cancelRequested ? HRESULT_FROM_WIN32(ERROR_TIMEOUT) : E_ABORT;
                info->Release();
                return LoadWait::Ended;
            }
            if (!finished)
            {
                // Cancelled, and no handler can ever confirm the end: leak at once instead of waiting for nothing.
                result = HRESULT_FROM_WIN32(ERROR_TIMEOUT);
                g_stuckLoads.fetch_add(1);
                return LoadWait::Stuck;
            }
            if (cancelledAt == 0) cancelledAt = now; // ended, handler not run yet (or a "Canceled" nobody asked for): the same grace
        }
        else if (!cancelRequested && GlideElapsedMs(started, now) > timeoutMs)
        {
            info->Cancel(); // a request: the work stops at its next check, and only then (Completed handler) may its inputs go
            cancelRequested = true;
            cancelledAt = now;
        }
        if (cancelledAt != 0 && GlideElapsedMs(cancelledAt, now) > kCancelGraceMs)
        {
            g_stuckLoads.fetch_add(1);
            result = HRESULT_FROM_WIN32(ERROR_TIMEOUT);
            return LoadWait::Stuck; // `info` is not released either
        }
        // Loading from memory takes a few milliseconds: spin briefly, then sleep, then sleep longer once it was cancelled.
        if (spin < 8) SwitchToThread();
        else if (spin < 200) Sleep(1);
        else Sleep(cancelledAt != 0 ? 20 : 4);
    }
}

// ---- engine objects ---------------------------------------------------------------------------------------------------------
// The WARP device, Direct2D and the PDF renderer. In "shared" mode one set lives for the process (g_engine, engine thread only);
// in "perrender" mode each render makes its own and releases it last.
struct EngineObjects
{
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    IDXGIDevice* dxgiDevice = nullptr;
    IPdfRendererNative* renderer = nullptr;
    ID2D1Factory1* factory = nullptr;
    ID2D1Device* d2dDevice = nullptr;
    ID2D1DeviceContext* deviceContext = nullptr;
};

void ReleaseEngineObjects(EngineObjects& e)
{
    SafeRelease(e.deviceContext);
    SafeRelease(e.d2dDevice);
    SafeRelease(e.factory);
    SafeRelease(e.renderer);
    SafeRelease(e.dxgiDevice);
    SafeRelease(e.context);
    SafeRelease(e.device);
}

bool CreateEngineObjects(const Api& api, EngineObjects& e)
{
    D3D_FEATURE_LEVEL level{};
    const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1 };
    if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 3,
                                 D3D11_SDK_VERSION, &e.device, &level, &e.context)) || !e.device || !e.context
        || FAILED(e.device->QueryInterface(IID_PPV_ARGS(&e.dxgiDevice))) || !e.dxgiDevice
        || FAILED(api.createRenderer(e.dxgiDevice, &e.renderer)) || !e.renderer
        || FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, IID_PPV_ARGS(&e.factory))) || !e.factory
        || FAILED(e.factory->CreateDevice(e.dxgiDevice, &e.d2dDevice)) || !e.d2dDevice
        || FAILED(e.d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &e.deviceContext)) || !e.deviceContext)
    {
        ReleaseEngineObjects(e); // nothing was drawn with them yet
        return false;
    }
    return true;
}

// Draws `page` into a destWidth x destHeight picture with the engine objects. Every per-render object (render target, staging
// texture, Direct2D bitmap) is created and released here, so none outlives its render.
int DrawPage(const EngineObjects& e, ABI::Windows::Data::Pdf::IPdfPage* page, std::uint32_t destWidth, std::uint32_t destHeight,
             PdfDecodedImage* image)
{
    ID3D11Texture2D* targetTexture = nullptr;
    ID3D11Texture2D* stagingTexture = nullptr;
    ID2D1Bitmap1* targetBitmap = nullptr;
    std::uint8_t* pixels = nullptr;
    int status = kStatusFailed;
    {
        D3D11_TEXTURE2D_DESC description{};
        description.Width = destWidth;
        description.Height = destHeight;
        description.MipLevels = 1;
        description.ArraySize = 1;
        description.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        description.SampleDesc.Count = 1;
        description.Usage = D3D11_USAGE_DEFAULT;
        description.BindFlags = D3D11_BIND_RENDER_TARGET;
        if (FAILED(e.device->CreateTexture2D(&description, nullptr, &targetTexture)) || !targetTexture) goto done;
        description.Usage = D3D11_USAGE_STAGING;
        description.BindFlags = 0;
        description.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(e.device->CreateTexture2D(&description, nullptr, &stagingTexture)) || !stagingTexture) goto done;
    }
    {
        IDXGISurface* surface = nullptr;
        if (FAILED(targetTexture->QueryInterface(IID_PPV_ARGS(&surface))) || !surface) goto done;
        const D2D1_BITMAP_PROPERTIES1 properties = D2D1::BitmapProperties1(
            D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
        const HRESULT created = e.deviceContext->CreateBitmapFromDxgiSurface(surface, &properties, &targetBitmap);
        surface->Release();
        if (FAILED(created) || !targetBitmap) goto done;
    }
    {
        // The whole page (empty source rectangle) scaled to the destination, on opaque white.
        PDF_RENDER_PARAMS parameters{};
        parameters.SourceRect = D2D1::RectF(0.0f, 0.0f, 0.0f, 0.0f);
        parameters.DestinationWidth = destWidth;
        parameters.DestinationHeight = destHeight;
        parameters.BackgroundColor = D2D1::ColorF(1.0f, 1.0f, 1.0f, 1.0f);
        parameters.IgnoreHighContrast = TRUE;
        e.deviceContext->SetTarget(targetBitmap);
        e.deviceContext->SetDpi(96.0f, 96.0f);
        e.deviceContext->BeginDraw();
        e.deviceContext->Clear(D2D1::ColorF(1.0f, 1.0f, 1.0f, 1.0f));
        const HRESULT drawn = e.renderer->RenderPageToDeviceContext(page, e.deviceContext, &parameters);
        const HRESULT ended = e.deviceContext->EndDraw();
        e.deviceContext->SetTarget(nullptr);
        if (FAILED(drawn) || FAILED(ended)) goto done;
    }
    {
        e.context->CopyResource(stagingTexture, targetTexture);
        D3D11_MAPPED_SUBRESOURCE mapped{};
        if (FAILED(e.context->Map(stagingTexture, 0, D3D11_MAP_READ, 0, &mapped))) goto done;
        const std::uint64_t bytes = static_cast<std::uint64_t>(destWidth) * destHeight * 4;
        pixels = static_cast<std::uint8_t*>(CoTaskMemAlloc(static_cast<SIZE_T>(bytes)));
        if (pixels)
        {
            for (std::uint32_t y = 0; y < destHeight; ++y)
                std::memcpy(pixels + static_cast<std::size_t>(y) * destWidth * 4,
                            static_cast<const std::uint8_t*>(mapped.pData) + static_cast<std::size_t>(y) * mapped.RowPitch,
                            static_cast<std::size_t>(destWidth) * 4);
        }
        e.context->Unmap(stagingTexture, 0);
        if (!pixels) goto done;
        image->width = destWidth;
        image->height = destHeight;
        image->stride = destWidth * 4;
        image->bufferBytes = bytes;
        image->data = pixels;
        pixels = nullptr;
        status = kStatusOk;
    }
done:
    if (pixels) CoTaskMemFree(pixels);
    SafeRelease(targetBitmap);
    SafeRelease(stagingTexture);
    SafeRelease(targetTexture);
    // A long-lived device destroys released resources lazily: let it do so now, so per-render memory never accumulates.
    e.context->ClearState();
    e.context->Flush();
    return status;
}

// ---- the guard of the PDF engine --------------------------------------------------------------------------------------------
// 5.2.6: like GlideGuarded (GlideGuard.h), and the filter switches the engine off BEFORE anything else (no new render enters it
// from that moment) and writes a crash.log line naming the faulting module plus a dump (GlideReportRecoveredFault). The fault is
// survived: ending the process would turn a recovered fault into the crash this all exists to prevent.
int PdfFaultFilter(unsigned long code, EXCEPTION_POINTERS* pointers)
{
    const int decision = GlideGuardFilter(code, pointers);
    if (decision == EXCEPTION_EXECUTE_HANDLER)
    {
        g_engineFaulted.store(true);
        GlideReportRecoveredFault("pdf_engine_fault_recovered", pointers);
    }
    return decision;
}

template <typename Body>
int PdfGuarded(Body& body, int failure, bool& faulted)
{
    ++g_glideGuardDepth;
    int result;
    __try
    {
        // 5.2.9: a C++ exception is a plain failed render (GlideCatchCpp, GlideGuard.h): the engine stays on, nothing is recorded.
        result = GlideCatchCpp(body, kStatusFailed);
    }
    __except (PdfFaultFilter(GetExceptionCode(), GetExceptionInformation()))
    {
        GlideGuardRecovered(GetExceptionCode());
        result = failure;
        faulted = true;
    }
    --g_glideGuardDepth;
    return result;
}

// ---- the long-lived engine thread (mode "shared") ---------------------------------------------------------------------------
struct DrawRequest
{
    DWORD holdMs = 0; // tests only (GlidePdfTestHoldEngine): the engine thread just waits this long, like a slow draw
    ABI::Windows::Data::Pdf::IPdfPage* page = nullptr;
    std::uint32_t width = 0;
    std::uint32_t height = 0;
    PdfDecodedImage* image = nullptr;
    int status = kStatusFailed;
    bool faulted = false;
    GlideFault fault{};
    int state = 0; // 0 queued, 1 drawing, 2 done (all under g_engineLock)
    DrawRequest* next = nullptr;
};

constexpr int kQueued = 0;
constexpr int kDrawing = 1;
constexpr int kDone = 2;

SRWLOCK g_engineLock = SRWLOCK_INIT;
CONDITION_VARIABLE g_engineWake = CONDITION_VARIABLE_INIT; // the engine thread waits for a request
CONDITION_VARIABLE g_engineDone = CONDITION_VARIABLE_INIT; // the workers wait for theirs
DrawRequest* g_queueHead = nullptr;
DrawRequest* g_queueTail = nullptr;
std::atomic<int> g_queued{ 0 };
INIT_ONCE g_engineStart = INIT_ONCE_STATIC_INIT;
bool g_engineThreadStarted = false;
DWORD g_engineThreadId = 0;
EngineObjects g_engine; // engine thread only; never released
std::atomic<bool> g_engineReady{ false };
std::atomic<int> g_engineCreations{ 0 };
std::atomic<int> g_engineDraws{ 0 };
// 5.2.7 (review): when the current draw began (the real tick) and, separately, whether one is running. 5.2.6 kept both in one value,
// the tick with its lowest bit forced on, with 0 for "idle": on an even tick a check in the same millisecond computed tick - (tick + 1), which wraps to
// ~2^64, so EngineStuck() latched "stuck" for the session after a draw of 0 ms, and every later PDF got a WARP device of its own (the
// 5.2.5 churn 5.2.6 was meant to end). Reproduced by the review: 120 quick renders from three callers latched in both runs.
std::atomic<ULONGLONG> g_drawingSince{ 0 };
std::atomic<bool> g_drawing{ false };
std::atomic<int> g_perRenderDevices{ 0 };
std::atomic<int> g_fallbackDevices{ 0 };
std::atomic<int> g_fallbackInFlight{ 0 };
std::atomic<int> g_streamRenders{ 0 };
std::atomic<int> g_engineApartment{ -1 };
std::atomic<int> g_renderApartment{ -1 };
std::atomic<int> g_apartmentRefused{ 0 };
std::atomic<bool> g_engineComFailed{ false };
// 5.2.7 (review): what a render does when the shared engine is stuck in a hung draw. 0 (Glide's own process, the helper unavailable):
// at most ONE fallback device at a time beside the hung one, others are "busy". 1 (the decode helper): always "busy"; the helper's
// supervisor ends and restarts the whole process once the hung draw passes its time limit, instead of more WARP devices next to it.
std::atomic<int> g_stuckPolicy{ 0 };

// The apartment of the calling thread (-1 when COM cannot say).
int CurrentApartment()
{
    APTTYPE type{};
    APTTYPEQUALIFIER qualifier{};
    return SUCCEEDED(CoGetApartmentType(&type, &qualifier)) ? static_cast<int>(type) : -1;
}

int EngineDrawUnguarded(DrawRequest& request)
{
    if (request.holdMs != 0)
    {
        Sleep(request.holdMs);
        return kStatusOk;
    }
    if (!g_engineReady.load())
    {
        if (!CreateEngineObjects(GetApi(), g_engine)) return kStatusFailed; // tried again with the next render
        g_engineCreations.fetch_add(1); // the shared engine's device (crash state: sharedDevices)
        g_engineReady.store(true);
    }
    g_engineDraws.fetch_add(1);
    return DrawPage(g_engine, request.page, request.width, request.height, request.image);
}

// Fails every waiting request (the engine faulted: nothing is drawn by an engine in an unknown state). Called under the lock.
void FailQueuedLocked()
{
    for (DrawRequest* request = g_queueHead; request;)
    {
        DrawRequest* next = request->next;
        request->status = kStatusFailed;
        request->state = kDone;
        request->next = nullptr;
        request = next;
    }
    g_queueHead = g_queueTail = nullptr;
    g_queued.store(0);
}

DWORD WINAPI EngineThread(LPVOID)
{
    // The engine objects belong to this thread and the multithreaded apartment; the thread never leaves it (it lives as long as the
    // process). A page that recurses without end overflows the stack inside the engine; exception handling then needs a reserve.
    // 5.2.7 (review): the result is checked. The thread lives as long as the process, so a successful initialisation is never
    // balanced (there is no exit to balance it at); a thread that ends up outside the multithreaded apartment draws nothing.
    const HRESULT com = GlideCoInitializeMta();
    const int apartment = CurrentApartment();
    g_engineApartment.store(apartment);
    if (FAILED(com) && apartment != APTTYPE_MTA) g_engineComFailed.store(true);
    ULONG guarantee = 256 * 1024;
    SetThreadStackGuarantee(&guarantee);
    if (const HMODULE kernel = GetModuleHandleW(L"kernel32.dll"))
        if (const auto describe = reinterpret_cast<SetThreadDescriptionFn>(GetProcAddress(kernel, "SetThreadDescription")))
            describe(GetCurrentThread(), L"Glide PDF engine");
    for (;;)
    {
        AcquireSRWLockExclusive(&g_engineLock);
        while (!g_queueHead) SleepConditionVariableSRW(&g_engineWake, &g_engineLock, INFINITE, 0);
        DrawRequest* request = g_queueHead;
        g_queueHead = request->next;
        if (!g_queueHead) g_queueTail = nullptr;
        request->next = nullptr;
        request->state = kDrawing;
        g_queued.fetch_sub(1);
        ReleaseSRWLockExclusive(&g_engineLock);

        int status = kStatusFailed;
        bool faulted = false;
        if (!g_engineFaulted.load() && !g_engineComFailed.load())
        {
            g_drawingSince.store(GlideTickNow()); // the real tick (5.2.7 review; see g_drawing)
            g_drawing.store(true);
            const GlideActivity previous = GlideActivitySet(GlideStageRender, GlideRouteShared);
            auto body = [&]() -> int { return EngineDrawUnguarded(*request); };
            status = PdfGuarded(body, kStatusFailed, faulted);
            GlideActivityRestore(previous);
            g_drawing.store(false);
        }
        GlideFault fault{};
        if (faulted)
        {
            g_engineFaulted.store(true);
            fault = GlideGuardTakeThreadFault();
            if (request->image) *request->image = {}; // the pixels of a draw that faulted are leaked, never handed out
            status = kStatusFailed;
        }

        AcquireSRWLockExclusive(&g_engineLock);
        request->status = status;
        request->faulted = faulted;
        request->fault = fault;
        request->state = kDone;
        if (faulted) FailQueuedLocked();
        ReleaseSRWLockExclusive(&g_engineLock);
        WakeAllConditionVariable(&g_engineDone);
    }
}

BOOL CALLBACK StartEngineThread(PINIT_ONCE, PVOID, PVOID*)
{
    // 4 MB reserved (committed as used): deep but legitimate page content draws; the guarantee above handles an overflow.
    const HANDLE thread = CreateThread(nullptr, 4 * 1024 * 1024, EngineThread, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, &g_engineThreadId);
    if (thread)
    {
        CloseHandle(thread);
        g_engineThreadStarted = true;
    }
    return TRUE;
}

bool EngineThreadAvailable()
{
    InitOnceExecuteOnce(&g_engineStart, StartEngineThread, nullptr, nullptr);
    return g_engineThreadStarted;
}

// 5.2.6: true once a draw ran longer than g_engineStuckMs (then for the rest of the session).
bool EngineStuck()
{
    if (g_engineStuck.load()) return true;
    if (g_drawing.load() && GlideElapsedMs(g_drawingSince.load(), GlideTickNow()) > g_engineStuckMs) g_engineStuck.store(true);
    return g_engineStuck.load();
}

// Takes a request that is still queued out of the queue (nobody else touches it then). Called under the lock.
void WithdrawLocked(DrawRequest& request)
{
    DrawRequest** link = &g_queueHead;
    DrawRequest* previous = nullptr;
    while (*link && *link != &request) { previous = *link; link = &(*link)->next; }
    if (*link == &request)
    {
        *link = request.next;
        if (g_queueTail == &request) g_queueTail = previous;
        g_queued.fetch_sub(1);
    }
}

enum class EngineRoute
{
    Drawn,       // the engine drew it (or failed / faulted drawing it): `status` says
    Busy,        // still queued when the wait ended: kStatusEngineBusy, try again later
    OwnDevice,   // the engine is stuck: draw this page with a device of its own on this thread
};

// Hands the page to the engine thread and waits for its draw. A request still queued when the wait ends (callStart + budget, at most
// g_engineQueueWaitMs in the queue) is withdrawn as "busy"; when the draw in front of it has run longer than g_engineStuckMs it is
// withdrawn and drawn on this thread instead. One being drawn is waited for (its page and picture are this thread's).
EngineRoute DrawOnEngine(ABI::Windows::Data::Pdf::IPdfPage* page, std::uint32_t width, std::uint32_t height, PdfDecodedImage* image,
                         ULONGLONG callStart, int& status, bool& engineFaulted)
{
    status = kStatusFailed;
    if (!EngineThreadAvailable() || EngineStuck()) return EngineRoute::OwnDevice;
    if (g_engineFaulted.load()) return EngineRoute::Drawn;
    DrawRequest request;
    request.page = page;
    request.width = width;
    request.height = height;
    request.image = image;

    AcquireSRWLockExclusive(&g_engineLock);
    if (g_engineFaulted.load())
    {
        ReleaseSRWLockExclusive(&g_engineLock);
        return EngineRoute::Drawn;
    }
    if (g_queueTail) g_queueTail->next = &request;
    else g_queueHead = &request;
    g_queueTail = &request;
    g_queued.fetch_add(1);
    WakeConditionVariable(&g_engineWake);
    const ULONGLONG queuedAt = GlideTickNow();
    ULONGLONG giveUpAt = queuedAt + g_engineQueueWaitMs;
    if (callStart + g_callBudgetMs < giveUpAt) giveUpAt = std::max<ULONGLONG>(callStart + g_callBudgetMs, queuedAt + 250);
    while (request.state != kDone)
    {
        if (request.state == kQueued)
        {
            if (EngineStuck())
            {
                WithdrawLocked(request);
                ReleaseSRWLockExclusive(&g_engineLock);
                return EngineRoute::OwnDevice;
            }
            if (GlideTickNow() > giveUpAt)
            {
                WithdrawLocked(request);
                ReleaseSRWLockExclusive(&g_engineLock);
                status = kStatusEngineBusy;
                return EngineRoute::Busy;
            }
        }
        SleepConditionVariableSRW(&g_engineDone, &g_engineLock, 100, 0);
    }
    ReleaseSRWLockExclusive(&g_engineLock);
    if (request.faulted)
    {
        engineFaulted = true;
        GlideGuardPutThreadFault(request.fault); // the managed crash guard reads it on this worker (GlideTakeNativeFault)
    }
    status = request.status;
    return EngineRoute::Drawn;
}

// Tests only: keeps the engine thread busy for `ms` (a slow or hung draw) without a page. One at a time.
DrawRequest g_holdRequest;
std::atomic<bool> g_holdPending{ false };

// ---- mode "stream": PdfPage.RenderToStreamAsync (PNG), read back with WIC ---------------------------------------------------------
int DrawToStream(const Api& api, ABI::Windows::Data::Pdf::IPdfPage* page, std::uint32_t destWidth, std::uint32_t destHeight,
                 PdfDecodedImage* image, bool& leakPage)
{
    if (!api.roActivateInstance || !api.createStreamOverRandomAccess) return kStatusFailed;
    IInspectable* streamObject = nullptr;
    ABI::Windows::Storage::Streams::IRandomAccessStream* stream = nullptr;
    IInspectable* optionsObject = nullptr;
    ABI::Windows::Data::Pdf::IPdfPageRenderOptions* options = nullptr;
    ABI::Windows::Foundation::IAsyncAction* action = nullptr;
    ActionDone* done = nullptr;
    IStream* comStream = nullptr;
    IWICImagingFactory* wic = nullptr;
    IWICBitmapDecoder* decoder = nullptr;
    IWICBitmapFrameDecode* frame = nullptr;
    IWICFormatConverter* converter = nullptr;
    IWICBitmapScaler* scaler = nullptr;
    std::uint8_t* pixels = nullptr;
    int status = kStatusFailed;
    {
        HSTRING_HEADER header{};
        HSTRING name = nullptr;
        constexpr wchar_t kStream[] = L"Windows.Storage.Streams.InMemoryRandomAccessStream";
        if (FAILED(api.createStringReference(kStream, static_cast<UINT32>(std::size(kStream) - 1), &header, &name))) goto done;
        if (FAILED(api.roActivateInstance(name, &streamObject)) || !streamObject) goto done;
        if (FAILED(streamObject->QueryInterface(IID_PPV_ARGS(&stream))) || !stream) goto done;
    }
    {
        HSTRING_HEADER header{};
        HSTRING name = nullptr;
        constexpr wchar_t kOptions[] = L"Windows.Data.Pdf.PdfPageRenderOptions";
        if (FAILED(api.createStringReference(kOptions, static_cast<UINT32>(std::size(kOptions) - 1), &header, &name))) goto done;
        if (FAILED(api.roActivateInstance(name, &optionsObject)) || !optionsObject) goto done;
        if (FAILED(optionsObject->QueryInterface(IID_PPV_ARGS(&options))) || !options) goto done;
        ABI::Windows::UI::Color white{ 255, 255, 255, 255 };
        // The default encoder (PNG): the engine refuses BMP here. The picture is decoded by Microsoft's own WIC decoder only
        // (CLSID_WICPngDecoder below, 5.2.7), never by a third-party codec installed on the PC.
        if (FAILED(options->put_DestinationWidth(destWidth)) || FAILED(options->put_DestinationHeight(destHeight)) ||
            FAILED(options->put_BackgroundColor(white)) || FAILED(options->put_IsIgnoringHighContrast(TRUE)))
            goto done;
    }
    if (FAILED(page->RenderWithOptionsToStreamAsync(stream, options, &action)) || !action) goto done;
    done = new (std::nothrow) ActionDone();
    if (done && FAILED(action->put_Completed(done))) SafeRelease(done);
    {
        HRESULT waited = S_OK;
        const LoadWait wait = WaitForOperation(action, done ? &done->fired : nullptr, kLoadTimeoutMs, waited);
        if (wait == LoadWait::Stuck)
        {
            // The engine may still be writing into the stream and reading the page: all of it stays alive for the process.
            leakPage = true;
            streamObject = nullptr; stream = nullptr; optionsObject = nullptr; options = nullptr; action = nullptr; done = nullptr;
            return kStatusFailed;
        }
        if (wait != LoadWait::Completed) goto done;
    }
    {
        if (FAILED(api.createStreamOverRandomAccess(stream, IID_PPV_ARGS(&comStream))) || !comStream) goto done;
        const LARGE_INTEGER zero{};
        comStream->Seek(zero, STREAM_SEEK_SET, nullptr);
        if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic))) || !wic) goto done;
        // 5.2.7: Windows' own PNG decoder by its CLSID (a vendor GUID passed to CreateDecoderFromStream is only a preference).
        if (FAILED(CoCreateInstance(CLSID_WICPngDecoder, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&decoder))) || !decoder) goto done;
        if (FAILED(decoder->Initialize(comStream, WICDecodeMetadataCacheOnDemand))) goto done;
        if (FAILED(decoder->GetFrame(0, &frame)) || !frame) goto done;
        if (FAILED(wic->CreateFormatConverter(&converter)) || !converter) goto done;
        if (FAILED(converter->Initialize(frame, GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom))) goto done;
        UINT width = 0, height = 0;
        if (FAILED(converter->GetSize(&width, &height)) || width == 0 || height == 0) goto done;
        // The engine scales the destination by the display's scale factor (DestinationWidth is in view pixels): bring the picture
        // back to the size asked for, so every mode returns the same size.
        IWICBitmapSource* source = converter;
        if (width != destWidth || height != destHeight)
        {
            if (FAILED(wic->CreateBitmapScaler(&scaler)) || !scaler) goto done;
            if (FAILED(scaler->Initialize(converter, destWidth, destHeight, WICBitmapInterpolationModeFant))) goto done;
            source = scaler;
            width = destWidth;
            height = destHeight;
        }
        const std::uint64_t bytes = static_cast<std::uint64_t>(width) * height * 4;
        pixels = static_cast<std::uint8_t*>(CoTaskMemAlloc(static_cast<SIZE_T>(bytes)));
        if (!pixels) goto done;
        if (FAILED(source->CopyPixels(nullptr, width * 4, static_cast<UINT>(bytes), pixels))) goto done;
        image->width = width;
        image->height = height;
        image->stride = width * 4;
        image->bufferBytes = bytes;
        image->data = pixels;
        pixels = nullptr;
        status = kStatusOk;
    }
done:
    if (pixels) CoTaskMemFree(pixels);
    SafeRelease(scaler);
    SafeRelease(converter);
    SafeRelease(frame);
    SafeRelease(decoder);
    SafeRelease(wic);
    SafeRelease(comStream);
    SafeRelease(action);
    SafeRelease(done);
    SafeRelease(options);
    SafeRelease(optionsObject);
    SafeRelease(stream);
    SafeRelease(streamObject);
    return status;
}
} // namespace

void GlidePdfReadCrashState(GlidePdfCrashState* state)
{
    if (!state) return;
    state->mode = g_mode.load();
    state->faulted = g_engineFaulted.load() ? 1 : 0;
    state->stuck = g_engineStuck.load() ? 1 : 0;
    state->stuckLoads = g_stuckLoads.load();
    state->engineReady = g_engineReady.load() ? 1 : 0;
    const bool drawing = g_drawing.load();
    state->drawing = drawing ? 1 : 0;
    state->drawingMs = drawing ? static_cast<unsigned>(std::min<ULONGLONG>(GlideElapsedMs(g_drawingSince.load(), GlideTickNow()), 0xFFFFFFFFull)) : 0;
    state->queued = g_queued.load();
    state->sharedDevices = g_engineCreations.load();
    state->perRenderDevices = g_perRenderDevices.load();
    state->fallbackDevices = g_fallbackDevices.load();
    state->streamRenders = g_streamRenders.load();
    state->engineApartment = g_engineApartment.load();
    state->renderApartment = g_renderApartment.load();
    state->apartmentRefused = g_apartmentRefused.load();
}

static int GlidePdfRenderPageUnguarded(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight, float fitScale, std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info);

// The worker's guard (load, page fetch, and the draw in modes perrender / stream). A fault it catches switches the engine off for the
// session and is reported (PdfFaultFilter).
static int GlidePdfGuardedRender(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight,
                                 float fitScale, std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info)
{
    constexpr int kFaulted = -1;
    bool faulted = false;
    auto body = [&]() -> int { return GlidePdfRenderPageUnguarded(data, size, pageIndex, destWidth, destHeight, fitScale, fitMaxSide, image, info); };
    const int status = PdfGuarded(body, kFaulted, faulted);
    if (!faulted && status != kFaulted) return status;
    g_engineFaulted.store(true);
    if (image) *image = {}; // the pixels of a call that faulted are leaked, never handed out
    return kStatusFailed;
}

// 5.2.4: runs under the fault guard (GlideGuard.h).
extern "C" __declspec(dllexport) int __cdecl GlidePdfRenderPage(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight, PdfDecodedImage* image, PdfPageInfo* info)
{
    return GlidePdfGuardedRender(data, size, pageIndex, destWidth, destHeight, 0.0f, 0, image, info);
}

// 5.2.5: 1 while the engine may be used (it never faulted this session). `stuckLoads` = loads that never confirmed their end after
// Cancel() and were leaked on purpose (diagnostics).
extern "C" __declspec(dllexport) int __cdecl GlidePdfEngineUsable(int* stuckLoads)
{
    if (stuckLoads) *stuckLoads = g_stuckLoads.load();
    return g_engineFaulted.load() ? 0 : 1; // mode "off" is the managed side's to know (PdfEngineOptions)
}

// 5.2.6: the engine's state: 1 usable, 0 faulted (off for the session). `stuck` = 1 once a draw ran longer than the stuck limit (the
// following PDFs draw with a device of their own); `stuckLoads` as in GlidePdfEngineUsable.
extern "C" __declspec(dllexport) int __cdecl GlidePdfEngineState(int* stuck, int* stuckLoads)
{
    if (stuck) *stuck = EngineStuck() ? 1 : 0; // 5.2.7: evaluated here too (with the saturating clock), not only read
    if (stuckLoads) *stuckLoads = g_stuckLoads.load();
    return g_engineFaulted.load() ? 0 : 1;
}

// 5.2.7 (review): 1 in the decode helper (a render that finds the shared engine stuck answers "busy"; the supervisor recycles the
// helper), 0 in Glide's own process (at most one fallback device at a time). Returns the previous policy.
extern "C" __declspec(dllexport) int __cdecl GlidePdfSetStuckPolicy(int policy)
{
    return g_stuckPolicy.exchange(policy != 0 ? 1 : 0);
}

// 5.2.7 (review): devices per route and the apartments, for the diagnostics line and tests. Returns the mode.
extern "C" __declspec(dllexport) int __cdecl GlidePdfRouteStats(int* sharedDevices, int* perRenderDevices, int* fallbackDevices,
                                                                int* streamRenders, int* engineApartment, int* renderApartment, int* apartmentRefused)
{
    if (sharedDevices) *sharedDevices = g_engineCreations.load();
    if (perRenderDevices) *perRenderDevices = g_perRenderDevices.load();
    if (fallbackDevices) *fallbackDevices = g_fallbackDevices.load();
    if (streamRenders) *streamRenders = g_streamRenders.load();
    if (engineApartment) *engineApartment = g_engineApartment.load();
    if (renderApartment) *renderApartment = g_renderApartment.load();
    if (apartmentRefused) *apartmentRefused = g_apartmentRefused.load();
    return g_mode.load();
}

// 5.2.6, tests only: the engine thread waits `ms` as if drawing (returns 0 when a hold is already running); limits for the queue wait,
// the call budget and the stuck mark (0 = keep), and `clearStuck` = 1 clears the stuck mark.
extern "C" __declspec(dllexport) int __cdecl GlidePdfTestHoldEngine(std::uint32_t ms)
{
    if (!EngineThreadAvailable() || g_holdPending.exchange(true)) return 0;
    AcquireSRWLockExclusive(&g_engineLock);
    g_holdRequest = DrawRequest{};
    g_holdRequest.holdMs = ms == 0 ? 1 : ms;
    if (g_queueTail) g_queueTail->next = &g_holdRequest;
    else g_queueHead = &g_holdRequest;
    g_queueTail = &g_holdRequest;
    g_queued.fetch_add(1);
    WakeConditionVariable(&g_engineWake);
    ReleaseSRWLockExclusive(&g_engineLock);
    return 1;
}

// Tests only: 1 while a hold is queued or running.
extern "C" __declspec(dllexport) int __cdecl GlidePdfTestHoldRunning()
{
    if (!g_holdPending.load()) return 0;
    AcquireSRWLockShared(&g_engineLock);
    const bool done = g_holdRequest.state == kDone;
    ReleaseSRWLockShared(&g_engineLock);
    if (done) g_holdPending.store(false);
    return done ? 0 : 1;
}

extern "C" __declspec(dllexport) void __cdecl GlidePdfTestSetEngineLimits(std::uint32_t queueWaitMs, std::uint32_t callBudgetMs, std::uint32_t stuckMs, int clearStuck)
{
    if (queueWaitMs) g_engineQueueWaitMs = queueWaitMs;
    if (callBudgetMs) g_callBudgetMs = callBudgetMs;
    if (stuckMs) g_engineStuckMs = stuckMs;
    if (clearStuck) g_engineStuck.store(false);
}

// 5.2.6: the render mode (GLIDE_PDF_MODE, read once by the managed side): 0 shared (default), 1 perrender, 2 stream, 3 off. Returns
// the previous mode; anything else is ignored.
extern "C" __declspec(dllexport) int __cdecl GlidePdfSetMode(int mode)
{
    if (mode < kModeShared || mode > kModeOff) return g_mode.load();
    return g_mode.exchange(mode);
}

// 5.2.6 (tests, diagnostics): how often the long-lived engine was created (stays 1), how many pages it drew, the engine thread
// (0 before the first shared render), whether it faulted, and the stuck-load count.
extern "C" __declspec(dllexport) int __cdecl GlidePdfEngineStats(int* creations, int* draws, std::uint32_t* engineThreadId, int* faulted, int* stuckLoads)
{
    if (creations) *creations = g_engineCreations.load();
    if (draws) *draws = g_engineDraws.load();
    if (engineThreadId) *engineThreadId = g_engineThreadStarted ? g_engineThreadId : 0;
    if (faulted) *faulted = g_engineFaulted.load() ? 1 : 0;
    if (stuckLoads) *stuckLoads = g_stuckLoads.load();
    return g_mode.load();
}

// 5.2.4: one call instead of two for a page whose size the caller does not know yet (an Explorer tile): destWidth x destHeight is
// a box, and the page is drawn at fitScale pixels per device-independent pixel, reduced to fit the box and fitMaxSide (the managed
// PdfPageRenderer.ComputeSize rule). The document is read and parsed once.
extern "C" __declspec(dllexport) int __cdecl GlidePdfRenderPageFit(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex,
                                                                   std::uint32_t boxWidth, std::uint32_t boxHeight, float fitScale,
                                                                   std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info)
{
    if (!(fitScale > 0.0f) || fitMaxSide == 0 || boxWidth == 0 || boxHeight == 0) return kStatusFailed;
    return GlidePdfGuardedRender(data, size, pageIndex, boxWidth, boxHeight, fitScale, fitMaxSide, image, info);
}

static int GlidePdfRenderPageUnguarded(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight, float fitScale, std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info)
{
    const ULONGLONG callStart = GlideTickNow();
    if (image) *image = {};
    if (info) *info = {};
    if (!image || !info || !data || size < 8) return kStatusFailed;
    const int mode = g_mode.load();
    if (mode == kModeOff || g_engineFaulted.load()) return kStatusFailed;
    // 5.2.4 (issue #7): a PDF that recurses without end (a tiling pattern painted with itself) overflows the stack inside the
    // engine. Exception handling then needs stack of its own; without a guaranteed reserve the second overflow ends the process.
    // The guarantee stays with the thread for its life. It is only ever set here and on the engine thread, and this export is only
    // called on the long-lived PDF workers (5.2.6, ShellPreviewGuard) or a dedicated thread started for one render: never on a pool
    // thread or a thread of the caller's.
    ULONG guarantee = 256 * 1024;
    SetThreadStackGuarantee(&guarantee);
    if (destWidth > kMaxSide || destHeight > kMaxSide) return kStatusFailed;
    const Api& api = GetApi();
    if (!api.ok) return kStatusFailed;

    // 5.2.7 (review): the result is checked. Success is balanced below (CoUninitialize, unless a load was leaked). A thread that already
    // has an apartment (RPC_E_CHANGED_MODE) is used only when that apartment is the multithreaded one: Windows.Data.Pdf objects created
    // in a single-threaded apartment without a message loop would wait for calls that never arrive. Otherwise the render fails cleanly.
    const HRESULT comResult = GlideCoInitializeMta();
    const bool uninitialize = SUCCEEDED(comResult);
    const int apartment = CurrentApartment();
    g_renderApartment.store(apartment);
    if (apartment != APTTYPE_MTA)
    {
        g_apartmentRefused.fetch_add(1);
        if (uninitialize) CoUninitialize();
        return kStatusFailed;
    }
    GlideActivityScope activity(GlideStageLoad, mode == kModePerRender ? GlideRoutePerRender : mode == kModeStream ? GlideRouteStream : GlideRouteShared);

    IStream* memory = nullptr;
    ABI::Windows::Storage::Streams::IRandomAccessStream* randomAccess = nullptr;
    ABI::Windows::Data::Pdf::IPdfDocumentStatics* statics = nullptr;
    DocumentLoad* loading = nullptr;
    DocumentLoadDone* loadDone = nullptr;
    ABI::Windows::Data::Pdf::IPdfDocument* document = nullptr;
    ABI::Windows::Data::Pdf::IPdfPage* page = nullptr;
    EngineObjects perRender; // mode "perrender" only: released after the page and the document
    int status = kStatusFailed;
    bool leak = false;         // 5.2.5: a load that never confirmed its end keeps everything it may still use (see WaitForOperation)
    bool leakDocument = false; // 5.2.6: the page and document stay alive too (a stuck stream render, or a draw that faulted)

    try
    {
        memory = SHCreateMemStream(data, size);
        if (!memory) goto cleanup;
        if (FAILED(api.createStreamOverStream(memory, BSOS_DEFAULT, IID_PPV_ARGS(&randomAccess))) || !randomAccess) goto cleanup;

        {
            HSTRING_HEADER header{};
            HSTRING className = nullptr;
            constexpr wchar_t kClass[] = L"Windows.Data.Pdf.PdfDocument";
            if (FAILED(api.createStringReference(kClass, static_cast<UINT32>(std::size(kClass) - 1), &header, &className))) goto cleanup;
            if (FAILED(api.roGetActivationFactory(className, IID_PPV_ARGS(&statics))) || !statics) goto cleanup;
        }

        {
            HRESULT loaded = statics->LoadFromStreamAsync(randomAccess, &loading);
            if (SUCCEEDED(loaded) && !loading) loaded = E_POINTER;
            if (SUCCEEDED(loaded))
            {
                // 5.2.6: the Completed handler is the proof that the load's work is over (see CompletionSignal).
                loadDone = new (std::nothrow) DocumentLoadDone();
                if (loadDone && FAILED(loading->put_Completed(loadDone))) SafeRelease(loadDone);
                HRESULT waited = S_OK;
                const LoadWait wait = WaitForOperation(loading, loadDone ? &loadDone->fired : nullptr, kLoadTimeoutMs, waited);
                if (wait == LoadWait::Stuck) { leak = true; goto cleanup; }
                // Only a completed load has results; a cancelled or failed one says why in `waited`.
                loaded = wait == LoadWait::Completed ? loading->GetResults(&document) : waited;
            }
            if (FAILED(loaded) || !document)
            {
                // A document that asks for a password is not damaged: say so, so the caller shows the right message.
                if (loaded == HRESULT_FROM_WIN32(ERROR_WRONG_PASSWORD)) status = kStatusPasswordProtected;
                goto cleanup;
            }
        }

        {
            UINT32 count = 0;
            if (FAILED(document->get_PageCount(&count)) || count == 0) goto cleanup;
            info->pageCount = count;
            if (pageIndex >= count) { status = kStatusPageOutOfRange; goto cleanup; }
        }
        if (FAILED(document->GetPage(pageIndex, &page)) || !page) goto cleanup;
        {
            ABI::Windows::Foundation::Size pageSize{};
            if (FAILED(page->get_Size(&pageSize)) || !(pageSize.Width > 0.0f) || !(pageSize.Height > 0.0f)) goto cleanup;
            info->width = pageSize.Width;
            info->height = pageSize.Height;
        }
        if (destWidth == 0 || destHeight == 0) { status = kStatusOk; goto cleanup; } // size and page count only
        if (fitScale > 0.0f)
        {
            // The box becomes the destination: the page at fitScale, reduced to fit the box and the longest-side limit.
            const double w = info->width, h = info->height;
            double scale = std::min<double>(fitScale, std::min(destWidth / w, destHeight / h));
            scale = std::min(scale, static_cast<double>(fitMaxSide) / std::max(w, h));
            const auto side = [&](double length)
            {
                const double rounded = std::round(length * scale);
                return static_cast<std::uint32_t>(std::clamp(rounded, 1.0, static_cast<double>(std::min<std::uint32_t>(fitMaxSide, kMaxSide))));
            };
            destWidth = side(w);
            destHeight = side(h);
        }
        if (g_engineFaulted.load()) goto cleanup; // 5.2.6: the engine went off while this document loaded: nothing new enters it

        switch (mode)
        {
        case kModePerRender:
        {
            const GlideActivity drawing = GlideActivitySet(GlideStageRender, GlideRoutePerRender);
            if (CreateEngineObjects(api, perRender))
            {
                g_perRenderDevices.fetch_add(1);
                status = DrawPage(perRender, page, destWidth, destHeight, image);
            }
            GlideActivityRestore(drawing);
            break;
        }
        case kModeStream:
        {
            const GlideActivity drawing = GlideActivitySet(GlideStageRender, GlideRouteStream);
            g_streamRenders.fetch_add(1);
            status = DrawToStream(api, page, destWidth, destHeight, image, leakDocument);
            GlideActivityRestore(drawing);
            if (leakDocument) leak = true; // the render still runs: this thread keeps its apartment too
            break;
        }
        default:
        {
            bool engineFaulted = false;
            const EngineRoute route = DrawOnEngine(page, destWidth, destHeight, image, callStart, status, engineFaulted);
            if (engineFaulted) leakDocument = true; // the engine faulted drawing this page: its objects are not touched again
            if (route != EngineRoute::OwnDevice) break;
            // The engine is stuck in a draw, or its thread could not be started. 5.2.7 (review): in the decode helper this page is
            // "busy" (the helper is recycled once the hung draw passes its limit); in Glide's own process at most ONE device of its own
            // exists at a time beside the hung engine, as in "perrender" (released after the page and the document).
            status = kStatusEngineBusy;
            if (g_stuckPolicy.load() != 0) break;
            if (g_fallbackInFlight.fetch_add(1) == 0)
            {
                const GlideActivity drawing = GlideActivitySet(GlideStageRender, GlideRouteFallback);
                status = kStatusFailed;
                if (CreateEngineObjects(api, perRender))
                {
                    g_fallbackDevices.fetch_add(1);
                    status = DrawPage(perRender, page, destWidth, destHeight, image);
                }
                ReleaseEngineObjects(perRender); // the device is gone before the next fallback may create one
                GlideActivityRestore(drawing);
            }
            g_fallbackInFlight.fetch_sub(1);
            break;
        }
        }
    }
    catch (...) { status = kStatusFailed; }

cleanup:
    // 5.2.6: per-render objects are gone (DrawPage / DrawToStream released them); then the page and the document; only then anything
    // engine-level (mode "perrender": this render's own device; mode "shared": nothing, the engine lives for the process).
    if (leakDocument) { page = nullptr; document = nullptr; }
    SafeRelease(page);
    SafeRelease(document);
    ReleaseEngineObjects(perRender);
    if (leak)
    {
        // The load (or the stream render) may still be running on a Windows Runtime thread: the operation, its handler, the factory
        // and both streams over the document (the engine's own copy of it) stay alive for the process, and this thread does not
        // leave the apartment. A few hundred KB to a few MB per stuck document, against a fault in freed memory on a thread nobody
        // can guard. (The caller's copy of the document is not used: SHCreateMemStream copied it.)
        loading = nullptr;
        loadDone = nullptr;
        statics = nullptr;
        randomAccess = nullptr;
        memory = nullptr;
    }
    SafeRelease(loading);
    SafeRelease(loadDone);
    SafeRelease(statics);
    SafeRelease(randomAccess);
    SafeRelease(memory);
    if (uninitialize && !leak) CoUninitialize();
    if (status != kStatusOk) *image = {};
    // A busy engine reports the page facts like a success (they are valid), so the caller can remember them.
    return status;
}
