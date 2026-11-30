// 5.2.2: PDF pages rendered by the PDF engine that ships with Windows 10 / 11 (Windows.Data.Pdf), drawn with Direct2D
// (IPdfRendererNative::RenderPageToDeviceContext). Nothing is bundled: no PDFium, no MuPDF, no extra DLL. Everything the
// engine needs is resolved at run time (combase, shcore, windows.data.pdf), so this file adds no import to Glide.Native.dll
// and a PC without the engine only loses PDF pages (the managed caller then falls back to the Windows Shell preview).
//
// One call = one document open + one page: the caller hands over the whole file in memory (SHCreateMemStream copies it, so the
// file on disk is never held open and stays deletable), the page count and the page size come back with every call, and a
// destination size of 0 only reports them. The managed side runs the call on its own worker under a time limit
// (PdfPageRenderer, ShellPreviewGuard), so a document that takes too long can never hold the UI.
//
// Rendering uses a software (WARP) Direct3D 11 device like GlideSvg.cpp: it needs no GPU and works in remote sessions. The
// page is drawn on an opaque white background. Output: premultiplied BGRA, allocated with CoTaskMemAlloc (free it with
// GlideFreeImageBuffer).
#include "GlideGuard.h"
#include <windows.h>
#include <objbase.h>
#include <roapi.h>
#include <winstring.h>
#include <shcore.h>
#include <shlwapi.h>
#include <d3d11.h>
#include <dxgi.h>
#include <d2d1_3.h>
#include <windows.foundation.h>
#include <windows.storage.streams.h>
#include <windows.data.pdf.h>
#include <windows.data.pdf.interop.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>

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
constexpr std::uint32_t kMaxSide = 8192;
constexpr DWORD kLoadTimeoutMs = 8000;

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
using WindowsCreateStringReferenceFn = HRESULT(WINAPI*)(PCWSTR, UINT32, HSTRING_HEADER*, HSTRING*);
using CreateRandomAccessStreamOverStreamFn = HRESULT(WINAPI*)(IStream*, BSOS_OPTIONS, REFIID, void**);

struct Api
{
    RoGetActivationFactoryFn roGetActivationFactory = nullptr;
    WindowsCreateStringReferenceFn createStringReference = nullptr;
    CreateRandomAccessStreamOverStreamFn createStreamOverStream = nullptr;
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
        a.createStringReference = reinterpret_cast<WindowsCreateStringReferenceFn>(GetProcAddress(combase, "WindowsCreateStringReference"));
        a.createStreamOverStream = reinterpret_cast<CreateRandomAccessStreamOverStreamFn>(GetProcAddress(shcore, "CreateRandomAccessStreamOverStream"));
        a.createRenderer = reinterpret_cast<PFN_PDF_CREATE_RENDERER>(GetProcAddress(pdf, "PdfCreateRenderer"));
        a.ok = a.roGetActivationFactory && a.createStringReference && a.createStreamOverStream && a.createRenderer;
        return a;
    }();
    return api;
}

// 5.2.5 (GitHub issue #7): how long a load that was cancelled at the time limit may take to reach a terminal state.
constexpr DWORD kCancelGraceMs = 20000;

// 5.2.5: a fault inside the engine (or the WARP rasteriser under it) that the guard caught leaves their shared state (locks, worker
// threads, JIT-compiled rasteriser code) in an unknown state; using them again could fault on a thread Glide does not own, where
// nothing catches it. After one such fault the engine is not used again this session (the caller falls back to the Shell preview).
std::atomic<bool> g_engineFaulted{ false };
std::atomic<int> g_stuckLoads{ 0 };

enum class LoadWait
{
    Completed, // GetResults may be called
    Ended,     // cancelled or failed: `result` says why, and nothing still uses what the load was given
    Stuck,     // still running after Cancel() and the grace period: nothing it uses may be released
};

// Waits for a Windows Runtime async operation by polling its status (no message pump, no continuation on this thread).
// 5.2.5: before, a load that outlived the limit was cancelled and everything it used (the operation, the stream over the document,
// the activation factory) was released at once and the apartment left, although the load runs on a Windows Runtime pool thread and
// Cancel() only asks it to stop: it could still be reading the stream or calling into freed objects. Now the wait goes on after
// Cancel() until the operation is Completed, Canceled or Error; one that never gets there is deliberately leaked (Stuck), together
// with everything it may touch, and its thread never leaves the apartment.
LoadWait WaitForOperation(IUnknown* operation, DWORD timeoutMs, HRESULT& result)
{
    ABI::Windows::Foundation::IAsyncInfo* info = nullptr;
    result = operation->QueryInterface(IID_PPV_ARGS(&info));
    if (FAILED(result) || !info)
    {
        if (SUCCEEDED(result)) result = E_NOINTERFACE;
        return LoadWait::Stuck; // its state cannot be read: assume it still runs
    }
    const ULONGLONG started = GetTickCount64();
    ULONGLONG cancelledAt = 0;
    for (int spin = 0;; ++spin)
    {
        ABI::Windows::Foundation::AsyncStatus status{};
        const HRESULT read = info->get_Status(&status);
        if (FAILED(read))
        {
            result = read;
            return LoadWait::Stuck; // `info` is not released either
        }
        if (status == ABI::Windows::Foundation::AsyncStatus::Completed)
        {
            info->Release();
            // Finished after the limit: the caller already gave up; the document the operation holds is released with it.
            if (cancelledAt != 0) { result = HRESULT_FROM_WIN32(ERROR_TIMEOUT); return LoadWait::Ended; }
            result = S_OK;
            return LoadWait::Completed;
        }
        if (status == ABI::Windows::Foundation::AsyncStatus::Canceled)
        {
            info->Release();
            result = cancelledAt != 0 ? HRESULT_FROM_WIN32(ERROR_TIMEOUT) : E_ABORT;
            return LoadWait::Ended;
        }
        if (status == ABI::Windows::Foundation::AsyncStatus::Error)
        {
            HRESULT error = E_FAIL;
            info->get_ErrorCode(&error);
            info->Release();
            result = FAILED(error) ? error : E_FAIL;
            return LoadWait::Ended;
        }
        const ULONGLONG now = GetTickCount64();
        if (cancelledAt == 0 && now - started > timeoutMs)
        {
            info->Cancel(); // a request: the load stops at its next check, and only then may its inputs go
            cancelledAt = now;
        }
        else if (cancelledAt != 0 && now - cancelledAt > kCancelGraceMs)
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
} // namespace

static int GlidePdfRenderPageUnguarded(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight, float fitScale, std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info);

// A fault the guard caught switches the engine off for the session (see g_engineFaulted).
static int GlidePdfGuardedRender(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight,
                                 float fitScale, std::uint32_t fitMaxSide, PdfDecodedImage* image, PdfPageInfo* info)
{
    constexpr int kFaulted = -1;
    const int status = GLIDE_GUARDED(kFaulted, GlidePdfRenderPageUnguarded(data, size, pageIndex, destWidth, destHeight, fitScale, fitMaxSide, image, info));
    if (status != kFaulted) return status;
    g_engineFaulted.store(true);
    if (image) *image = {}; // the pixels of a call that faulted are leaked, never handed out
    return kStatusFailed;
}

// 5.2.4: runs under the fault guard (GlideGuard.h).
extern "C" __declspec(dllexport) int __cdecl GlidePdfRenderPage(const std::uint8_t* data, std::uint32_t size, std::uint32_t pageIndex, std::uint32_t destWidth, std::uint32_t destHeight, PdfDecodedImage* image, PdfPageInfo* info)
{
    return GlidePdfGuardedRender(data, size, pageIndex, destWidth, destHeight, 0.0f, 0, image, info);
}

// 5.2.5: 1 while the engine may be used (it never faulted this session). `stuckLoads` = loads that never ended after Cancel() and
// were leaked on purpose (diagnostics).
extern "C" __declspec(dllexport) int __cdecl GlidePdfEngineUsable(int* stuckLoads)
{
    if (stuckLoads) *stuckLoads = g_stuckLoads.load();
    return g_engineFaulted.load() ? 0 : 1;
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
    if (image) *image = {};
    if (info) *info = {};
    if (!image || !info || !data || size < 8) return kStatusFailed;
    if (g_engineFaulted.load()) return kStatusFailed;
    // 5.2.4 (issue #7): a PDF that recurses without end (a tiling pattern painted with itself) overflows the stack inside the
    // engine. Exception handling then needs stack of its own; without a guaranteed reserve the second overflow ends the process.
    // 5.2.5: the guarantee stays with the thread for its life. It is only ever set here, and this export is only called on the
    // dedicated worker thread PdfPageRenderer starts for each render (ShellPreviewGuard), which ends with the call: never on a
    // pool thread or a thread of the caller's.
    ULONG guarantee = 256 * 1024;
    SetThreadStackGuarantee(&guarantee);
    if (destWidth > kMaxSide || destHeight > kMaxSide) return kStatusFailed;
    const Api& api = GetApi();
    if (!api.ok) return kStatusFailed;

    const HRESULT comResult = GlideCoInitializeMta();
    const bool uninitialize = SUCCEEDED(comResult); // RPC_E_CHANGED_MODE: the thread already has an apartment, use it as it is

    IStream* memory = nullptr;
    ABI::Windows::Storage::Streams::IRandomAccessStream* randomAccess = nullptr;
    ABI::Windows::Data::Pdf::IPdfDocumentStatics* statics = nullptr;
    ABI::Windows::Foundation::IAsyncOperation<ABI::Windows::Data::Pdf::PdfDocument*>* loading = nullptr;
    ABI::Windows::Data::Pdf::IPdfDocument* document = nullptr;
    ABI::Windows::Data::Pdf::IPdfPage* page = nullptr;
    IPdfRendererNative* renderer = nullptr;
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    IDXGIDevice* dxgiDevice = nullptr;
    ID2D1Factory1* factory = nullptr;
    ID2D1Device* d2dDevice = nullptr;
    ID2D1DeviceContext* deviceContext = nullptr;
    ID3D11Texture2D* targetTexture = nullptr;
    ID3D11Texture2D* stagingTexture = nullptr;
    ID2D1Bitmap1* targetBitmap = nullptr;
    std::uint8_t* pixels = nullptr;
    int status = kStatusFailed;
    bool leak = false; // 5.2.5: a load that never ended keeps everything it may still use (see WaitForOperation)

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
                HRESULT waited = S_OK;
                const LoadWait wait = WaitForOperation(loading, kLoadTimeoutMs, waited);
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

        {
            D3D_FEATURE_LEVEL level{};
            const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1 };
            if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels, 3,
                                         D3D11_SDK_VERSION, &device, &level, &context)) || !device)
                goto cleanup;
        }
        if (FAILED(device->QueryInterface(IID_PPV_ARGS(&dxgiDevice))) || !dxgiDevice) goto cleanup;
        if (FAILED(api.createRenderer(dxgiDevice, &renderer)) || !renderer) goto cleanup;
        if (FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, IID_PPV_ARGS(&factory))) || !factory) goto cleanup;
        if (FAILED(factory->CreateDevice(dxgiDevice, &d2dDevice)) || !d2dDevice) goto cleanup;
        if (FAILED(d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &deviceContext)) || !deviceContext) goto cleanup;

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
            if (FAILED(device->CreateTexture2D(&description, nullptr, &targetTexture)) || !targetTexture) goto cleanup;
            description.Usage = D3D11_USAGE_STAGING;
            description.BindFlags = 0;
            description.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (FAILED(device->CreateTexture2D(&description, nullptr, &stagingTexture)) || !stagingTexture) goto cleanup;
        }

        {
            IDXGISurface* surface = nullptr;
            if (FAILED(targetTexture->QueryInterface(IID_PPV_ARGS(&surface))) || !surface) goto cleanup;
            const D2D1_BITMAP_PROPERTIES1 properties = D2D1::BitmapProperties1(
                D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
                D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED));
            const HRESULT created = deviceContext->CreateBitmapFromDxgiSurface(surface, &properties, &targetBitmap);
            surface->Release();
            if (FAILED(created) || !targetBitmap) goto cleanup;
        }

        {
            // The whole page (empty source rectangle) scaled to the destination, on opaque white.
            PDF_RENDER_PARAMS parameters{};
            parameters.SourceRect = D2D1::RectF(0.0f, 0.0f, 0.0f, 0.0f);
            parameters.DestinationWidth = destWidth;
            parameters.DestinationHeight = destHeight;
            parameters.BackgroundColor = D2D1::ColorF(1.0f, 1.0f, 1.0f, 1.0f);
            parameters.IgnoreHighContrast = TRUE;
            deviceContext->SetTarget(targetBitmap);
            deviceContext->SetDpi(96.0f, 96.0f);
            deviceContext->BeginDraw();
            deviceContext->Clear(D2D1::ColorF(1.0f, 1.0f, 1.0f, 1.0f));
            const HRESULT drawn = renderer->RenderPageToDeviceContext(page, deviceContext, &parameters);
            const HRESULT ended = deviceContext->EndDraw();
            deviceContext->SetTarget(nullptr);
            if (FAILED(drawn) || FAILED(ended)) goto cleanup;
        }

        {
            context->CopyResource(stagingTexture, targetTexture);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            if (FAILED(context->Map(stagingTexture, 0, D3D11_MAP_READ, 0, &mapped))) goto cleanup;
            const std::uint64_t bytes = static_cast<std::uint64_t>(destWidth) * destHeight * 4;
            pixels = static_cast<std::uint8_t*>(CoTaskMemAlloc(static_cast<SIZE_T>(bytes)));
            if (pixels)
            {
                for (std::uint32_t y = 0; y < destHeight; ++y)
                    std::memcpy(pixels + static_cast<std::size_t>(y) * destWidth * 4,
                                static_cast<const std::uint8_t*>(mapped.pData) + static_cast<std::size_t>(y) * mapped.RowPitch,
                                static_cast<std::size_t>(destWidth) * 4);
            }
            context->Unmap(stagingTexture, 0);
            if (!pixels) goto cleanup;
            image->width = destWidth;
            image->height = destHeight;
            image->stride = destWidth * 4;
            image->bufferBytes = bytes;
            image->data = pixels;
            pixels = nullptr;
            status = kStatusOk;
        }
    }
    catch (...) { status = kStatusFailed; }

cleanup:
    if (pixels) CoTaskMemFree(pixels);
    SafeRelease(targetBitmap);
    SafeRelease(stagingTexture);
    SafeRelease(targetTexture);
    SafeRelease(deviceContext);
    SafeRelease(d2dDevice);
    SafeRelease(factory);
    SafeRelease(renderer);
    SafeRelease(dxgiDevice);
    SafeRelease(context);
    SafeRelease(device);
    SafeRelease(page);
    SafeRelease(document);
    if (leak)
    {
        // The load is still running on a Windows Runtime thread: the operation, the factory and both streams over the document (the
        // engine's own copy of it) stay alive for the process, and this thread does not leave the apartment. A few hundred KB to a
        // few MB per stuck document, against a fault in freed memory on a thread nobody can guard. (The caller's copy of the document
        // is not used: SHCreateMemStream copied it.)
        loading = nullptr;
        statics = nullptr;
        randomAccess = nullptr;
        memory = nullptr;
    }
    SafeRelease(loading);
    SafeRelease(statics);
    SafeRelease(randomAccess);
    SafeRelease(memory);
    if (uninitialize && !leak) CoUninitialize();
    if (status != kStatusOk) *image = {};
    return status;
}
