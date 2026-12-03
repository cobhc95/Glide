// Glide.ShellThumbnail — decoding core.
//
// Everything here runs inside Explorer's isolated thumbnail host. It must never load .NET, Avalonia
// or any Glide UI component, must never show UI, and must never throw across a COM boundary. Every
// path is total: malformed, truncated, hostile or gigantic input returns a failed DecodeResult so
// Explorer can fall back to its normal icon.
//
// Pipeline (see docs/explorer-thumbnails.md):
//   outputEdge = Explorer's cx (capped at 2048)
//   decodeEdge = outputEdge x preset supersample, capped by "Maximum source decode size"
//   1. SVG renders straight at the output size (Direct2D).
//   2. WebP decodes through the vendored libwebp with decoder-side scaling.
//   3. WIC decodes from the stream: embedded preview if it is large enough for the preset, otherwise
//      the first frame with decoder-native reduction (IWICBitmapSourceTransform, e.g. JPEG DCT
//      scaling); GIFs are composited on their logical screen.
//   4. Compact native decoders for the simple formats WIC does not cover.
//   Glide's codec libraries (CodecProviders.cpp) slot in around these: glidecodecs.dll (AVIF/HEIF/JPEG XL/
//   JPEG 2000) and glidemanaged.dll (camera RAW, EXR, DICOM/NIfTI/FITS/PFM, ORA/KRA/PDN/XCF, GPU textures)
//   are tried before WIC for their suffixes; glidemanaged.dll is also the fallback for PSD/PSB documents
//   the compact decoder cannot read (ZIP-compressed image data).
//   Every resample uses the preset's WIC interpolation mode on premultiplied BGRA, so transparent
//   pixels never bleed dark fringes into the thumbnail.

#include "ThumbnailCore.h"
#include "CodecProviders.h"

#include <windows.h>
#include <wincodec.h>
#include <d2d1_3.h>
#include <d2d1svg.h>
#include <d3d11.h>
#include <dxgi.h>
#include <shlwapi.h>

// Vendored decode-only libwebp. Windows has no in-box WebP WIC codec, so this is the only
// dependency-free way to render WebP thumbnails (see native/third_party/libwebp/GLIDE_VENDOR.md).
#include <webp/decode.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <memory>
#include <sstream>
#include <string>
#include <vector>

#include <turbojpeg.h>

#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "d2d1.lib")
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "shlwapi.lib")

// 5.2.0: Glide.Native's DC-only progressive JPEG reader (native/Glide.Native/GlideJpegDc.cpp), compiled into this DLL
// too so Explorer's thumbnails of progressive camera JPEGs take the same path as Glide's own Explorer tab.
// GlideJpegDc.cpp needs the decode-cap check below (same limits as Glide.Native).
bool GlideJpegDcOnly(const std::uint8_t* data, std::size_t size, std::uint8_t** pixels, int* width, int* height);
bool GlideWithinDecodeCap(std::uint64_t width, std::uint64_t height)
{
    return width > 0 && height > 0 && width <= 65536 && height <= 65536 && width * height <= 512'000'000ull;
}

namespace glide::thumb
{
    QualityProfile ProfileFor(int quality)
    {
        QualityProfile profile;
        switch (quality)
        {
        case 0:
            profile.quality = Quality::Fast;
            profile.supersample = 1;
            profile.embeddedMinPercent = 50;
            profile.interpolation = WICBitmapInterpolationModeLinear;
            profile.gifFrameSearch = 1;
            profile.webpBypassFiltering = true;
            profile.webpNoFancyUpsampling = true;
            break;
        case 2:
            profile.quality = Quality::High;
            profile.supersample = 2;
            profile.embeddedMinPercent = 100;
            profile.interpolation = WICBitmapInterpolationModeHighQualityCubic;
            profile.gifFrameSearch = 8;
            profile.webpBypassFiltering = false;
            profile.webpNoFancyUpsampling = false;
            break;
        default:
            profile.quality = Quality::Balanced;
            profile.supersample = 1;
            profile.embeddedMinPercent = 100;
            profile.interpolation = WICBitmapInterpolationModeFant;
            profile.gifFrameSearch = 8;
            profile.webpBypassFiltering = false;
            // Chroma "fancy" upsampling is invisible once the image is shrunk at least 2x; the
            // decoder only applies this shortcut in that case.
            profile.webpNoFancyUpsampling = true;
            break;
        }
        return profile;
    }

    namespace
    {
        constexpr std::uint32_t MaxDimension = 65'535;
        constexpr std::uint64_t MaxPixels = 256'000'000ull;   // ~1 GiB at 32bpp
        constexpr std::size_t MaxSourceBytes = 1ull << 30;     // 1 GiB
        constexpr std::uint32_t HardCapLongestSide = MaxThumbnailEdge; // never render a 6000px source for a 256px thumb
        constexpr std::uint32_t DefaultEdge = 256;

        std::uint64_t NowMicros()
        {
            LARGE_INTEGER counter{}, frequency{};
            QueryPerformanceCounter(&counter);
            QueryPerformanceFrequency(&frequency);
            if (frequency.QuadPart == 0) return 0;
            return static_cast<std::uint64_t>((counter.QuadPart * 1'000'000ull) / frequency.QuadPart);
        }

        std::wstring NormalizeExtension(const wchar_t* extension)
        {
            std::wstring value = extension ? extension : L"";
            std::transform(value.begin(), value.end(), value.begin(),
                           [](wchar_t c) { return static_cast<wchar_t>(towlower(c)); });
            return value;
        }

        bool HasPrefix(const std::uint8_t* data, std::size_t size, const char* magic, std::size_t length)
        {
            return size >= length && std::memcmp(data, magic, length) == 0;
        }

        bool AllocateImage(std::uint32_t width, std::uint32_t height, Image& image)
        {
            if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension) return false;
            if (static_cast<std::uint64_t>(width) * height > MaxPixels) return false;
            const std::size_t bytes = static_cast<std::size_t>(width) * height * 4u;
            image.width = width;
            image.height = height;
            image.premultiplied = false;
            try
            {
                image.pixels.assign(bytes, 0);
            }
            catch (...)
            {
                image.pixels.clear();
                image.width = image.height = 0;
                return false;
            }
            return true;
        }

        /// Aspect-fits width x height into a square of `edge`; never enlarges.
        void FitWithin(std::uint32_t width, std::uint32_t height, std::uint32_t edge,
                       std::uint32_t& outWidth, std::uint32_t& outHeight)
        {
            outWidth = width;
            outHeight = height;
            if (edge == 0 || (width <= edge && height <= edge)) return;
            const double ratio = std::min(static_cast<double>(edge) / width, static_cast<double>(edge) / height);
            outWidth = std::max<std::uint32_t>(1, static_cast<std::uint32_t>(std::floor(width * ratio)));
            outHeight = std::max<std::uint32_t>(1, static_cast<std::uint32_t>(std::floor(height * ratio)));
        }

        /// Aspect-fits width x height into a square of `edge`, enlarging when smaller.
        void FitExactly(std::uint32_t width, std::uint32_t height, std::uint32_t edge,
                        std::uint32_t& outWidth, std::uint32_t& outHeight)
        {
            const double ratio = std::min(static_cast<double>(edge) / width, static_cast<double>(edge) / height);
            outWidth = std::clamp<std::uint32_t>(static_cast<std::uint32_t>(std::floor(width * ratio)), 1, edge);
            outHeight = std::clamp<std::uint32_t>(static_cast<std::uint32_t>(std::floor(height * ratio)), 1, edge);
        }

        struct Edges
        {
            std::uint32_t output = DefaultEdge;   // what Explorer asked for
            std::uint32_t decode = DefaultEdge;   // intermediate decode bound
        };

        Edges ResolveEdges(const DecodeOptions& options, const QualityProfile& profile)
        {
            Edges edges;
            std::uint32_t requested = std::max(options.maxWidth, options.maxHeight);
            if (requested == 0) requested = DefaultEdge;
            edges.output = std::min(requested, HardCapLongestSide);
            std::uint64_t decode = static_cast<std::uint64_t>(edges.output) * std::max<std::uint32_t>(1, profile.supersample);
            decode = std::min<std::uint64_t>(decode, HardCapLongestSide);
            if (options.maxSourceEdge > 0) decode = std::min<std::uint64_t>(decode, std::max<std::uint32_t>(16, options.maxSourceEdge));
            edges.decode = static_cast<std::uint32_t>(decode);
            return edges;
        }

        // Straight -> premultiplied, in place. Opaque images are left untouched (no work).
        void Premultiply(Image& image)
        {
            if (image.premultiplied || !image.Valid()) return;
            for (std::size_t i = 0; i < image.pixels.size(); i += 4)
            {
                const unsigned alpha = image.pixels[i + 3];
                if (alpha == 255) continue;
                image.pixels[i + 0] = static_cast<std::uint8_t>((image.pixels[i + 0] * alpha + 127) / 255);
                image.pixels[i + 1] = static_cast<std::uint8_t>((image.pixels[i + 1] * alpha + 127) / 255);
                image.pixels[i + 2] = static_cast<std::uint8_t>((image.pixels[i + 2] * alpha + 127) / 255);
            }
            image.premultiplied = true;
        }

        // CPU bilinear fallback, used only if WIC cannot be created (never in practice).
        void BilinearResize(const Image& source, std::uint32_t targetWidth, std::uint32_t targetHeight, Image& target)
        {
            if (!AllocateImage(targetWidth, targetHeight, target)) return;
            target.premultiplied = source.premultiplied;
            const double scaleX = static_cast<double>(source.width) / targetWidth;
            const double scaleY = static_cast<double>(source.height) / targetHeight;
            for (std::uint32_t y = 0; y < targetHeight; ++y)
            {
                const double sy = std::max(0.0, (y + 0.5) * scaleY - 0.5);
                const std::uint32_t y0 = std::min(static_cast<std::uint32_t>(sy), source.height - 1);
                const std::uint32_t y1 = std::min(y0 + 1, source.height - 1);
                const double fy = std::clamp(sy - y0, 0.0, 1.0);
                for (std::uint32_t x = 0; x < targetWidth; ++x)
                {
                    const double sx = std::max(0.0, (x + 0.5) * scaleX - 0.5);
                    const std::uint32_t x0 = std::min(static_cast<std::uint32_t>(sx), source.width - 1);
                    const std::uint32_t x1 = std::min(x0 + 1, source.width - 1);
                    const double fx = std::clamp(sx - x0, 0.0, 1.0);
                    const std::uint8_t* p00 = source.pixels.data() + (static_cast<std::size_t>(y0) * source.width + x0) * 4;
                    const std::uint8_t* p10 = source.pixels.data() + (static_cast<std::size_t>(y0) * source.width + x1) * 4;
                    const std::uint8_t* p01 = source.pixels.data() + (static_cast<std::size_t>(y1) * source.width + x0) * 4;
                    const std::uint8_t* p11 = source.pixels.data() + (static_cast<std::size_t>(y1) * source.width + x1) * 4;
                    std::uint8_t* dst = target.pixels.data() + (static_cast<std::size_t>(y) * targetWidth + x) * 4;
                    for (int c = 0; c < 4; ++c)
                    {
                        const double top = p00[c] + (p10[c] - p00[c]) * fx;
                        const double bottom = p01[c] + (p11[c] - p01[c]) * fx;
                        dst[c] = static_cast<std::uint8_t>(std::clamp(top + (bottom - top) * fy + 0.5, 0.0, 255.0));
                    }
                }
            }
        }

        // ---------------------------------------------------------------- WIC ----------------

        struct ComPtr
        {
            template <typename T> static void Release(T*& p) { if (p) { p->Release(); p = nullptr; } }
        };

        template <typename T>
        struct Com
        {
            T* p = nullptr;
            Com() = default;
            Com(const Com&) = delete;
            Com& operator=(const Com&) = delete;
            ~Com() { if (p) p->Release(); }
            T** put() { if (p) { p->Release(); p = nullptr; } return &p; }
            T* operator->() const { return p; }
            explicit operator bool() const { return p != nullptr; }
        };

        IWICImagingFactory* CreateFactory()
        {
            IWICImagingFactory* factory = nullptr;
            if (FAILED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))))
                return nullptr;
            return factory;
        }

        /// Zero-copy IWICBitmapSource over an Image, so WIC's scalers can resample decoder output
        /// that did not come from WIC (compact decoders, composited GIF canvases) without a copy.
        class ImageBitmapSource final : public IWICBitmapSource
        {
        public:
            explicit ImageBitmapSource(const Image& image) : image_(image) {}

            IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
            {
                if (!ppv) return E_POINTER;
                *ppv = nullptr;
                if (riid == IID_IUnknown || riid == IID_IWICBitmapSource)
                {
                    *ppv = static_cast<IWICBitmapSource*>(this);
                    AddRef();
                    return S_OK;
                }
                return E_NOINTERFACE;
            }
            // Stack-owned: lifetime is the enclosing scope, which always outlives the scaler.
            IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
            IFACEMETHODIMP_(ULONG) Release() override { return 1; }

            IFACEMETHODIMP GetSize(UINT* width, UINT* height) override
            {
                if (!width || !height) return E_INVALIDARG;
                *width = image_.width;
                *height = image_.height;
                return S_OK;
            }
            IFACEMETHODIMP GetPixelFormat(WICPixelFormatGUID* format) override
            {
                if (!format) return E_INVALIDARG;
                *format = image_.premultiplied ? GUID_WICPixelFormat32bppPBGRA : GUID_WICPixelFormat32bppBGRA;
                return S_OK;
            }
            IFACEMETHODIMP GetResolution(double* dpiX, double* dpiY) override
            {
                if (!dpiX || !dpiY) return E_INVALIDARG;
                *dpiX = *dpiY = 96.0;
                return S_OK;
            }
            IFACEMETHODIMP CopyPalette(IWICPalette*) override { return WINCODEC_ERR_PALETTEUNAVAILABLE; }
            IFACEMETHODIMP CopyPixels(const WICRect* rect, UINT stride, UINT bufferSize, BYTE* buffer) override
            {
                if (!buffer) return E_INVALIDARG;
                WICRect full{ 0, 0, static_cast<INT>(image_.width), static_cast<INT>(image_.height) };
                const WICRect r = rect ? *rect : full;
                if (r.X < 0 || r.Y < 0 || r.Width <= 0 || r.Height <= 0 ||
                    static_cast<std::uint32_t>(r.X + r.Width) > image_.width ||
                    static_cast<std::uint32_t>(r.Y + r.Height) > image_.height)
                    return E_INVALIDARG;
                const std::size_t rowBytes = static_cast<std::size_t>(r.Width) * 4;
                if (stride < rowBytes) return E_INVALIDARG;
                if (static_cast<std::uint64_t>(stride) * (r.Height - 1) + rowBytes > bufferSize) return E_INVALIDARG;
                for (INT y = 0; y < r.Height; ++y)
                {
                    std::memcpy(buffer + static_cast<std::size_t>(y) * stride,
                                image_.pixels.data() + (static_cast<std::size_t>(r.Y + y) * image_.width + r.X) * 4,
                                rowBytes);
                }
                return S_OK;
            }

        private:
            const Image& image_;
        };

        /// Converts `source` to premultiplied BGRA and resamples it to exactly targetWidth x
        /// targetHeight with the given interpolation. Conversion happens before scaling so alpha
        /// edges are filtered in premultiplied space.
        bool CopySourceToImage(IWICImagingFactory* factory, IWICBitmapSource* source,
                               std::uint32_t targetWidth, std::uint32_t targetHeight,
                               int interpolation, Image& out)
        {
            if (!factory || !source || targetWidth == 0 || targetHeight == 0) return false;
            UINT sourceWidth = 0, sourceHeight = 0;
            if (FAILED(source->GetSize(&sourceWidth, &sourceHeight)) || sourceWidth == 0 || sourceHeight == 0) return false;
            if (sourceWidth > MaxDimension || sourceHeight > MaxDimension) return false;

            Com<IWICFormatConverter> converter;
            Com<IWICBitmapScaler> scaler;
            IWICBitmapSource* pipeline = source;

            WICPixelFormatGUID format{};
            const bool alreadyPbgra = SUCCEEDED(source->GetPixelFormat(&format)) && format == GUID_WICPixelFormat32bppPBGRA;
            if (!alreadyPbgra)
            {
                if (FAILED(factory->CreateFormatConverter(converter.put())) || !converter) return false;
                if (FAILED(converter->Initialize(source, GUID_WICPixelFormat32bppPBGRA,
                                                 WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
                    return false;
                pipeline = converter.p;
            }
            if (targetWidth != sourceWidth || targetHeight != sourceHeight)
            {
                if (FAILED(factory->CreateBitmapScaler(scaler.put())) || !scaler) return false;
                if (FAILED(scaler->Initialize(pipeline, targetWidth, targetHeight,
                                              static_cast<WICBitmapInterpolationMode>(interpolation))))
                {
                    // HighQualityCubic needs Windows 10; fall back to Fant rather than failing.
                    if (interpolation == WICBitmapInterpolationModeFant ||
                        FAILED(scaler->Initialize(pipeline, targetWidth, targetHeight, WICBitmapInterpolationModeFant)))
                        return false;
                }
                pipeline = scaler.p;
            }

            if (!AllocateImage(targetWidth, targetHeight, out)) return false;
            const UINT stride = targetWidth * 4;
            if (FAILED(pipeline->CopyPixels(nullptr, stride, stride * targetHeight, out.pixels.data())))
            {
                out = {};
                return false;
            }
            out.premultiplied = true;
            return true;
        }

        /// Resamples a decoded image to exactly width x height with the preset's filter.
        bool ResampleImage(IWICImagingFactory* factory, Image& image, std::uint32_t width, std::uint32_t height, int interpolation)
        {
            if (!image.Valid()) return false;
            if (image.width == width && image.height == height) return true;
            Image scaled;
            if (factory)
            {
                Premultiply(image);
                ImageBitmapSource source(image);
                if (CopySourceToImage(factory, &source, width, height, interpolation, scaled))
                {
                    image = std::move(scaled);
                    return true;
                }
            }
            BilinearResize(image, width, height, scaled);
            if (!scaled.Valid()) return false;
            image = std::move(scaled);
            return true;
        }

        std::uint16_t ReadOrientation(IWICBitmapFrameDecode* frame)
        {
            if (!frame) return 1;
            IWICMetadataQueryReader* reader = nullptr;
            if (FAILED(frame->GetMetadataQueryReader(&reader)) || !reader) return 1;
            std::uint16_t orientation = 1;
            const wchar_t* paths[] = { L"/app1/ifd/{ushort=274}", L"/ifd/{ushort=274}" };
            for (const auto* query : paths)
            {
                PROPVARIANT value;
                PropVariantInit(&value);
                if (SUCCEEDED(reader->GetMetadataByName(query, &value)))
                {
                    if (value.vt == VT_UI2) orientation = value.uiVal;
                    else if (value.vt == VT_UI4) orientation = static_cast<std::uint16_t>(value.ulVal);
                    PropVariantClear(&value);
                    if (orientation >= 1 && orientation <= 8) break;
                    orientation = 1;
                }
                else
                {
                    PropVariantClear(&value);
                }
            }
            reader->Release();
            return orientation;
        }

        void ApplyOrientation(Image& image, std::uint16_t orientation)
        {
            if (orientation < 2 || orientation > 8 || !image.Valid()) return;
            const bool swap = orientation >= 5;
            const std::uint32_t outWidth = swap ? image.height : image.width;
            const std::uint32_t outHeight = swap ? image.width : image.height;
            Image oriented;
            if (!AllocateImage(outWidth, outHeight, oriented)) return;
            oriented.premultiplied = image.premultiplied;
            const auto* source = reinterpret_cast<const std::uint32_t*>(image.pixels.data());
            auto* target = reinterpret_cast<std::uint32_t*>(oriented.pixels.data());
            for (std::uint32_t y = 0; y < image.height; ++y)
            {
                for (std::uint32_t x = 0; x < image.width; ++x)
                {
                    std::uint32_t dx = x, dy = y;
                    switch (orientation)
                    {
                    case 2: dx = image.width - 1 - x; break;
                    case 3: dx = image.width - 1 - x; dy = image.height - 1 - y; break;
                    case 4: dy = image.height - 1 - y; break;
                    case 5: dx = y; dy = x; break;
                    case 6: dx = image.height - 1 - y; dy = x; break;
                    case 7: dx = image.height - 1 - y; dy = image.width - 1 - x; break;
                    case 8: dx = y; dy = image.width - 1 - x; break;
                    default: break;
                    }
                    target[static_cast<std::size_t>(dy) * outWidth + dx] = source[static_cast<std::size_t>(y) * image.width + x];
                }
            }
            image = std::move(oriented);
        }

        // ------------------------------------------------------------ source access ----------

        /// Read-only IStream over another stream with an on-demand block cache. WIC pulls only the
        /// blocks it touches (an embedded preview, the first GIF frame), and each block crosses the
        /// Explorer -> thumbnail-host boundary once, in large reads, however small WIC's reads are.
        /// Backed by one reserved-and-committed region, so untouched blocks never cost physical memory.
        class BlockStream final : public IStream
        {
        public:
            static constexpr std::size_t BlockSize = 256 * 1024;

            static BlockStream* Create(IStream* source, std::uint64_t size)
            {
                if (!source || size == 0 || size > MaxSourceBytes) return nullptr;
                void* memory = VirtualAlloc(nullptr, static_cast<SIZE_T>(size), MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
                if (!memory) return nullptr;
                auto* stream = new (std::nothrow) BlockStream(source, static_cast<std::size_t>(size), static_cast<std::uint8_t*>(memory));
                if (!stream) VirtualFree(memory, 0, MEM_RELEASE);
                return stream;
            }

            /// Ensures [offset, offset + count) is loaded; returns how many bytes are available.
            std::size_t Ensure(std::size_t offset, std::size_t count)
            {
                if (offset >= size_) return 0;
                count = std::min(count, size_ - offset);
                const std::size_t first = offset / BlockSize;
                const std::size_t last = (offset + count - 1) / BlockSize;
                for (std::size_t block = first; block <= last; ++block)
                {
                    if (!LoadBlock(block)) break;
                }
                if (offset >= size_) return 0;
                return std::min(count, size_ - offset);
            }

            /// Loads everything and returns the contiguous buffer.
            const std::uint8_t* All(std::size_t& size)
            {
                Ensure(0, size_);
                size = size_;
                return failed_ ? nullptr : memory_;
            }

            std::uint64_t BytesRead() const { return bytesRead_; }

            /// Start of the contiguous backing store; only bytes loaded via Ensure() are valid.
            const std::uint8_t* Data() const { return memory_; }

            // IUnknown
            IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
            {
                if (!ppv) return E_POINTER;
                *ppv = nullptr;
                if (riid == IID_IUnknown || riid == IID_ISequentialStream || riid == IID_IStream)
                {
                    *ppv = static_cast<IStream*>(this);
                    AddRef();
                    return S_OK;
                }
                return E_NOINTERFACE;
            }
            IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&references_)); }
            IFACEMETHODIMP_(ULONG) Release() override
            {
                const long count = InterlockedDecrement(&references_);
                if (count == 0) delete this;
                return static_cast<ULONG>(count);
            }

            // ISequentialStream
            IFACEMETHODIMP Read(void* buffer, ULONG count, ULONG* read) override
            {
                if (read) *read = 0;
                if (!buffer) return STG_E_INVALIDPOINTER;
                if (position_ >= size_ || count == 0) return count == 0 ? S_OK : S_FALSE;
                const std::size_t available = Ensure(static_cast<std::size_t>(position_), count);
                std::memcpy(buffer, memory_ + position_, available);
                position_ += available;
                if (read) *read = static_cast<ULONG>(available);
                return available == count ? S_OK : S_FALSE;
            }
            IFACEMETHODIMP Write(const void*, ULONG, ULONG*) override { return STG_E_ACCESSDENIED; }

            // IStream
            IFACEMETHODIMP Seek(LARGE_INTEGER move, DWORD origin, ULARGE_INTEGER* newPosition) override
            {
                std::int64_t base = 0;
                switch (origin)
                {
                case STREAM_SEEK_SET: base = 0; break;
                case STREAM_SEEK_CUR: base = static_cast<std::int64_t>(position_); break;
                case STREAM_SEEK_END: base = static_cast<std::int64_t>(size_); break;
                default: return STG_E_INVALIDFUNCTION;
                }
                const std::int64_t target = base + move.QuadPart;
                if (target < 0) return STG_E_INVALIDFUNCTION;
                position_ = static_cast<std::uint64_t>(target);
                if (newPosition) newPosition->QuadPart = position_;
                return S_OK;
            }
            IFACEMETHODIMP SetSize(ULARGE_INTEGER) override { return STG_E_ACCESSDENIED; }
            IFACEMETHODIMP CopyTo(IStream*, ULARGE_INTEGER, ULARGE_INTEGER*, ULARGE_INTEGER*) override { return E_NOTIMPL; }
            IFACEMETHODIMP Commit(DWORD) override { return S_OK; }
            IFACEMETHODIMP Revert() override { return S_OK; }
            IFACEMETHODIMP LockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
            IFACEMETHODIMP UnlockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
            IFACEMETHODIMP Stat(STATSTG* stat, DWORD) override
            {
                if (!stat) return STG_E_INVALIDPOINTER;
                std::memset(stat, 0, sizeof(*stat));
                stat->type = STGTY_STREAM;
                stat->cbSize.QuadPart = size_;
                stat->grfMode = STGM_READ;
                return S_OK;
            }
            IFACEMETHODIMP Clone(IStream**) override { return E_NOTIMPL; }

        private:
            BlockStream(IStream* source, std::size_t size, std::uint8_t* memory)
                : source_(source), size_(size), memory_(memory),
                  loaded_((size + BlockSize - 1) / BlockSize, false)
            {
                source_->AddRef();
            }
            ~BlockStream()
            {
                if (source_) source_->Release();
                if (memory_) VirtualFree(memory_, 0, MEM_RELEASE);
            }

            bool LoadBlock(std::size_t block)
            {
                if (block >= loaded_.size()) return false;
                if (loaded_[block]) return true;
                if (failed_) return false;
                const std::size_t offset = block * BlockSize;
                // An earlier short read can have shrunk size_ below this block: nothing to load here
                // (without this, size_ - offset wraps and the read below runs past the buffer).
                if (offset >= size_) return false;
                const std::size_t wanted = std::min(BlockSize, size_ - offset);
                LARGE_INTEGER seek{};
                seek.QuadPart = static_cast<LONGLONG>(offset);
                if (FAILED(source_->Seek(seek, STREAM_SEEK_SET, nullptr))) { failed_ = true; return false; }
                std::size_t got = 0;
                while (got < wanted)
                {
                    ULONG read = 0;
                    const HRESULT hr = source_->Read(memory_ + offset + got, static_cast<ULONG>(wanted - got), &read);
                    if (FAILED(hr) || read == 0) break;
                    got += read;
                }
                bytesRead_ += got;
                if (got < wanted)
                {
                    // The file shrank (or the read failed) mid-way: expose only what really exists.
                    size_ = offset + got;
                    failed_ = got == 0 && offset == 0;
                }
                loaded_[block] = true;
                return got > 0;
            }

            ModuleReference moduleReference_; // first member: destroyed last (DllCanUnloadNow)
            long references_ = 1;
            IStream* source_ = nullptr;
            std::size_t size_ = 0;
            std::uint8_t* memory_ = nullptr;
            std::vector<bool> loaded_;
            std::uint64_t position_ = 0;
            std::uint64_t bytesRead_ = 0;
            bool failed_ = false;
        };

        /// The bytes being thumbnailed: either a caller-owned buffer or a stream read on demand.
        class Source
        {
        public:
            Source(const std::uint8_t* data, std::size_t size) : data_(data), size_(size) {}

            explicit Source(IStream* stream)
            {
                if (!stream) return;
                STATSTG stat{};
                std::uint64_t size = 0;
                if (SUCCEEDED(stream->Stat(&stat, STATFLAG_NONAME))) size = stat.cbSize.QuadPart;
                LARGE_INTEGER zero{};
                if (size > 0 && size <= MaxSourceBytes && SUCCEEDED(stream->Seek(zero, STREAM_SEEK_SET, nullptr)))
                    blocks_ = BlockStream::Create(stream, size);
                if (!blocks_)
                {
                    // Unknown size or unseekable: fall back to one sequential read (still capped).
                    stream->Seek(zero, STREAM_SEEK_SET, nullptr);
                    std::uint8_t chunk[64 * 1024];
                    for (;;)
                    {
                        ULONG read = 0;
                        const HRESULT hr = stream->Read(chunk, static_cast<ULONG>(sizeof(chunk)), &read);
                        if (FAILED(hr) || read == 0) break;
                        if (owned_.size() + read > MaxSourceBytes) { owned_.clear(); break; }
                        try { owned_.insert(owned_.end(), chunk, chunk + read); }
                        catch (...) { owned_.clear(); break; }
                    }
                    data_ = owned_.data();
                    size_ = owned_.size();
                    fallbackRead_ = size_;
                }
                else
                {
                    size_ = static_cast<std::size_t>(size);
                }
            }

            ~Source() { if (blocks_) blocks_->Release(); }
            Source(const Source&) = delete;
            Source& operator=(const Source&) = delete;

            std::size_t Size() const { return size_; }

            /// First `count` bytes (for signature sniffing).
            const std::uint8_t* Head(std::size_t count, std::size_t& available)
            {
                if (blocks_)
                {
                    available = blocks_->Ensure(0, count);
                    return available > 0 ? blocks_->Data() : nullptr;
                }
                available = std::min(count, size_);
                return data_;
            }

            /// Whole source as one buffer (reads the rest of the stream on first use).
            const std::uint8_t* All(std::size_t& size)
            {
                if (blocks_)
                {
                    const std::uint8_t* all = blocks_->All(size);
                    size_ = size;
                    return all;
                }
                size = size_;
                return data_;
            }

            /// A stream WIC can decode from. Caller releases.
            IStream* WicStream(IWICImagingFactory* factory)
            {
                if (blocks_)
                {
                    blocks_->AddRef();
                    blocks_->Seek(LARGE_INTEGER{}, STREAM_SEEK_SET, nullptr);
                    return blocks_;
                }
                if (!factory || !data_ || size_ == 0 || size_ > std::numeric_limits<DWORD>::max()) return nullptr;
                IWICStream* stream = nullptr;
                if (FAILED(factory->CreateStream(&stream)) || !stream) return nullptr;
                if (FAILED(stream->InitializeFromMemory(const_cast<BYTE*>(data_), static_cast<DWORD>(size_))))
                {
                    stream->Release();
                    return nullptr;
                }
                return stream;
            }

            std::uint64_t BytesRead() const { return blocks_ ? blocks_->BytesRead() : fallbackRead_; }

        private:
            const std::uint8_t* data_ = nullptr;
            std::size_t size_ = 0;
            std::vector<std::uint8_t> owned_;
            BlockStream* blocks_ = nullptr;
            std::uint64_t fallbackRead_ = 0;
        };

        // ------------------------------------------------------------------ WIC decode ----------

        bool ReadMetadataUInt(IWICMetadataQueryReader* reader, const wchar_t* query, std::uint32_t& value)
        {
            if (!reader) return false;
            PROPVARIANT variant;
            PropVariantInit(&variant);
            bool ok = false;
            if (SUCCEEDED(reader->GetMetadataByName(query, &variant)))
            {
                switch (variant.vt)
                {
                case VT_UI1: value = variant.bVal; ok = true; break;
                case VT_UI2: value = variant.uiVal; ok = true; break;
                case VT_UI4: value = variant.ulVal; ok = true; break;
                default: break;
                }
            }
            PropVariantClear(&variant);
            return ok;
        }

        /// Decides whether an embedded preview is good enough for the preset, and centre-crops
        /// letterboxed previews (cameras often store a 4:3 thumbnail with black bars for a 3:2
        /// photo) to the main image's aspect ratio. Returns false to fall back to a real decode.
        bool UseEmbedded(IWICImagingFactory* factory, IWICBitmapSource* preview,
                         std::uint32_t frameWidth, std::uint32_t frameHeight,
                         const Edges& edges, const QualityProfile& profile, Image& out)
        {
            UINT width = 0, height = 0;
            if (!preview || FAILED(preview->GetSize(&width, &height)) || width == 0 || height == 0) return false;
            const std::uint32_t needed = std::min(edges.output, edges.decode);
            if (static_cast<std::uint64_t>(std::max(width, height)) * 100 < static_cast<std::uint64_t>(needed) * profile.embeddedMinPercent)
                return false;

            WICRect crop{ 0, 0, static_cast<INT>(width), static_cast<INT>(height) };
            if (frameWidth > 0 && frameHeight > 0)
            {
                const double frameAspect = static_cast<double>(frameWidth) / frameHeight;
                const double previewAspect = static_cast<double>(width) / height;
                const double mismatch = std::abs(previewAspect - frameAspect) / frameAspect;
                // A rotated preview (portrait vs landscape) or a wildly different shape is not a
                // preview of this frame; anything beyond a letterbox is rejected.
                if (mismatch > 0.35) return false;
                if (mismatch > 0.02)
                {
                    if (previewAspect > frameAspect)
                    {
                        crop.Width = std::max<INT>(1, static_cast<INT>(std::lround(height * frameAspect)));
                        crop.X = (static_cast<INT>(width) - crop.Width) / 2;
                    }
                    else
                    {
                        crop.Height = std::max<INT>(1, static_cast<INT>(std::lround(width / frameAspect)));
                        crop.Y = (static_cast<INT>(height) - crop.Height) / 2;
                    }
                }
            }

            Com<IWICBitmapClipper> clipper;
            IWICBitmapSource* source = preview;
            if (crop.Width != static_cast<INT>(width) || crop.Height != static_cast<INT>(height))
            {
                if (FAILED(factory->CreateBitmapClipper(clipper.put())) || !clipper) return false;
                if (FAILED(clipper->Initialize(preview, &crop))) return false;
                source = clipper.p;
            }
            std::uint32_t targetWidth = 0, targetHeight = 0;
            FitWithin(static_cast<std::uint32_t>(crop.Width), static_cast<std::uint32_t>(crop.Height), edges.decode, targetWidth, targetHeight);
            return CopySourceToImage(factory, source, targetWidth, targetHeight, profile.interpolation, out);
        }

        /// Decodes a frame at (at least) the target size, letting the decoder reduce natively when
        /// it can (JPEG DCT scaling to 1/2, 1/4, 1/8): a 24 MP JPEG is never fully materialised for
        /// a 256 px thumbnail.
        bool DecodeFrameReduced(IWICImagingFactory* factory, IWICBitmapFrameDecode* frame,
                                std::uint32_t sourceWidth, std::uint32_t sourceHeight,
                                std::uint32_t targetWidth, std::uint32_t targetHeight,
                                int interpolation, Image& out, bool& reduced)
        {
            reduced = false;
            Com<IWICBitmapSourceTransform> transform;
            if ((targetWidth < sourceWidth || targetHeight < sourceHeight) &&
                SUCCEEDED(frame->QueryInterface(IID_PPV_ARGS(transform.put()))) && transform)
            {
                UINT width = targetWidth, height = targetHeight;
                WICPixelFormatGUID format = GUID_WICPixelFormat32bppPBGRA;
                if (SUCCEEDED(transform->GetClosestSize(&width, &height)) &&
                    width >= targetWidth && height >= targetHeight &&
                    width < sourceWidth && height < sourceHeight &&
                    SUCCEEDED(transform->GetClosestPixelFormat(&format)))
                {
                    Com<IWICBitmap> bitmap;
                    if (SUCCEEDED(factory->CreateBitmap(width, height, format, WICBitmapCacheOnLoad, bitmap.put())) && bitmap)
                    {
                        bool copied = false;
                        {
                            Com<IWICBitmapLock> lock;
                            WICRect rect{ 0, 0, static_cast<INT>(width), static_cast<INT>(height) };
                            if (SUCCEEDED(bitmap->Lock(&rect, WICBitmapLockWrite, lock.put())) && lock)
                            {
                                UINT bufferSize = 0, stride = 0;
                                BYTE* pointer = nullptr;
                                if (SUCCEEDED(lock->GetDataPointer(&bufferSize, &pointer)) && pointer &&
                                    SUCCEEDED(lock->GetStride(&stride)))
                                {
                                    copied = SUCCEEDED(transform->CopyPixels(&rect, width, height, &format,
                                                                             WICBitmapTransformRotate0, stride, bufferSize, pointer));
                                }
                            }
                        }
                        if (copied && CopySourceToImage(factory, bitmap.p, targetWidth, targetHeight, interpolation, out))
                        {
                            reduced = true;
                            return true;
                        }
                    }
                }
            }
            // Scale straight off the frame decoder. Measured: materialising the full frame first
            // (CreateBitmapFromSource) is slower for TIFF/BMP/PNG, and the bilinear (Fast) scaler
            // lets strip-based TIFFs skip strips it never samples.
            return CopySourceToImage(factory, frame, targetWidth, targetHeight, interpolation, out);
        }

        /// GIF: composites frame 0 onto the logical screen (frames may be smaller than the canvas
        /// and offset), working at thumbnail scale so a large canvas is never materialised. When
        /// frame 0 is fully transparent (fade-in animations), later frames are composited, honouring
        /// disposal, up to the preset's frame budget. Transparent areas stay transparent all the way
        /// to Explorer (WTSAT_ARGB), like every other format.
        bool DecodeGif(IWICImagingFactory* factory, IWICBitmapDecoder* decoder,
                       const Edges& edges, const QualityProfile& profile, Image& out,
                       std::uint32_t& sourceWidth, std::uint32_t& sourceHeight)
        {
            std::uint32_t screenWidth = 0, screenHeight = 0;
            {
                Com<IWICMetadataQueryReader> reader;
                if (SUCCEEDED(decoder->GetMetadataQueryReader(reader.put())) && reader)
                {
                    ReadMetadataUInt(reader.p, L"/logscrdesc/Width", screenWidth);
                    ReadMetadataUInt(reader.p, L"/logscrdesc/Height", screenHeight);
                }
            }

            struct FrameInfo { std::uint32_t left = 0, top = 0, width = 0, height = 0, disposal = 0; };
            auto describe = [](IWICBitmapFrameDecode* frame, FrameInfo& info) -> bool
            {
                UINT width = 0, height = 0;
                if (FAILED(frame->GetSize(&width, &height)) || width == 0 || height == 0) return false;
                info.width = width;
                info.height = height;
                Com<IWICMetadataQueryReader> reader;
                if (SUCCEEDED(frame->GetMetadataQueryReader(reader.put())) && reader)
                {
                    ReadMetadataUInt(reader.p, L"/imgdesc/Left", info.left);
                    ReadMetadataUInt(reader.p, L"/imgdesc/Top", info.top);
                    ReadMetadataUInt(reader.p, L"/grctlext/Disposal", info.disposal);
                }
                return true;
            };

            Com<IWICBitmapFrameDecode> first;
            if (FAILED(decoder->GetFrame(0, first.put())) || !first) return false;
            FrameInfo firstInfo;
            if (!describe(first.p, firstInfo)) return false;

            // Some encoders write a logical screen smaller than (or missing) the frame; browsers
            // then use the frame bounds, and so do we.
            const std::uint32_t canvasWidth = std::max<std::uint32_t>(screenWidth, firstInfo.left + firstInfo.width);
            const std::uint32_t canvasHeight = std::max<std::uint32_t>(screenHeight, firstInfo.top + firstInfo.height);
            if (canvasWidth == 0 || canvasHeight == 0 || canvasWidth > MaxDimension || canvasHeight > MaxDimension) return false;
            if (static_cast<std::uint64_t>(canvasWidth) * canvasHeight > MaxPixels) return false;
            sourceWidth = canvasWidth;
            sourceHeight = canvasHeight;

            std::uint32_t outWidth = 0, outHeight = 0;
            FitWithin(canvasWidth, canvasHeight, edges.decode, outWidth, outHeight);
            const double scaleX = static_cast<double>(outWidth) / canvasWidth;
            const double scaleY = static_cast<double>(outHeight) / canvasHeight;
            if (!AllocateImage(outWidth, outHeight, out)) return false;
            out.premultiplied = true; // all zero = fully transparent

            struct Rect { std::uint32_t x0, y0, x1, y1; };
            auto scaledRect = [&](const FrameInfo& info) -> Rect
            {
                Rect r{};
                r.x0 = std::min<std::uint32_t>(outWidth, static_cast<std::uint32_t>(std::floor(info.left * scaleX)));
                r.y0 = std::min<std::uint32_t>(outHeight, static_cast<std::uint32_t>(std::floor(info.top * scaleY)));
                r.x1 = std::min<std::uint32_t>(outWidth, static_cast<std::uint32_t>(std::ceil((info.left + info.width) * scaleX)));
                r.y1 = std::min<std::uint32_t>(outHeight, static_cast<std::uint32_t>(std::ceil((info.top + info.height) * scaleY)));
                if (r.x1 <= r.x0) r.x1 = std::min(outWidth, r.x0 + 1);
                if (r.y1 <= r.y0) r.y1 = std::min(outHeight, r.y0 + 1);
                return r;
            };

            // Premultiplied "source over" of a scaled frame into the canvas.
            auto composite = [&](IWICBitmapFrameDecode* frame, const FrameInfo& info, bool& visible) -> bool
            {
                const Rect r = scaledRect(info);
                if (r.x0 >= r.x1 || r.y0 >= r.y1) return true;
                Image scaled;
                if (!CopySourceToImage(factory, frame, r.x1 - r.x0, r.y1 - r.y0, profile.interpolation, scaled)) return false;
                for (std::uint32_t y = 0; y < scaled.height; ++y)
                {
                    const std::uint8_t* src = scaled.pixels.data() + static_cast<std::size_t>(y) * scaled.width * 4;
                    std::uint8_t* dst = out.pixels.data() + ((static_cast<std::size_t>(r.y0) + y) * outWidth + r.x0) * 4;
                    for (std::uint32_t x = 0; x < scaled.width; ++x, src += 4, dst += 4)
                    {
                        const unsigned a = src[3];
                        if (a == 0) continue;
                        visible = true;
                        if (a == 255) { std::memcpy(dst, src, 4); continue; }
                        const unsigned inverse = 255 - a;
                        for (int c = 0; c < 4; ++c)
                            dst[c] = static_cast<std::uint8_t>(std::min(255u, src[c] + (dst[c] * inverse + 127) / 255));
                    }
                }
                return true;
            };
            auto clearRect = [&](const FrameInfo& info)
            {
                const Rect r = scaledRect(info);
                for (std::uint32_t y = r.y0; y < r.y1; ++y)
                    std::memset(out.pixels.data() + (static_cast<std::size_t>(y) * outWidth + r.x0) * 4, 0, static_cast<std::size_t>(r.x1 - r.x0) * 4);
            };

            bool visible = false;
            if (!composite(first.p, firstInfo, visible)) return false;
            if (visible || profile.gifFrameSearch <= 1) return true;

            // Frame 0 drew nothing. Walk forward (without GetFrameCount, which would scan the
            // whole file) until something is visible or the budget is spent.
            FrameInfo previous = firstInfo;
            Image beforePrevious;
            for (UINT index = 1; index < profile.gifFrameSearch && !visible; ++index)
            {
                if (previous.disposal == 2) clearRect(previous);
                else if (previous.disposal == 3 && beforePrevious.Valid()) out = beforePrevious;

                Com<IWICBitmapFrameDecode> frame;
                if (FAILED(decoder->GetFrame(index, frame.put())) || !frame) break;
                FrameInfo info;
                if (!describe(frame.p, info)) break;
                if (info.disposal == 3) beforePrevious = out;
                if (!composite(frame.p, info, visible)) break;
                previous = info;
            }
            return true; // a genuinely blank animation still yields a (white) thumbnail
        }

        /// The largest CIPA DC-007 (MPF) large-thumbnail entry (VGA / full-HD class) stored after the main image.
        /// Gain maps, depth maps and other entries are never used as a picture. Same rules as Glide.Native's first view.
        bool FindMpfPreview(const std::uint8_t* d, std::size_t n, std::size_t& offset, std::size_t& length)
        {
            offset = length = 0;
            std::size_t i = 2;
            while (i + 4 <= n && d[i] == 0xFF)
            {
                const std::uint8_t marker = d[i + 1];
                if (marker == 0xDA || marker == 0xD9) break;
                const std::size_t len = (static_cast<std::size_t>(d[i + 2]) << 8) | d[i + 3];
                if (len < 2 || i + 2 + len > n) break;
                if (marker == 0xE2 && len >= 16 && std::memcmp(d + i + 4, "MPF\0", 4) == 0)
                {
                    const std::size_t base = i + 8;
                    const std::uint8_t* t = d + base;
                    const std::size_t tn = n - base;
                    const bool le = t[0] == 'I';
                    auto u16 = [&](std::size_t o) -> std::uint32_t { return o + 2 > tn ? 0u : le ? (t[o] | (t[o + 1] << 8)) : ((t[o] << 8) | t[o + 1]); };
                    auto u32 = [&](std::size_t o) -> std::uint32_t {
                        return o + 4 > tn ? 0u : le ? (t[o] | (t[o + 1] << 8) | (t[o + 2] << 16) | (static_cast<std::uint32_t>(t[o + 3]) << 24))
                                                    : ((static_cast<std::uint32_t>(t[o]) << 24) | (t[o + 1] << 16) | (t[o + 2] << 8) | t[o + 3]);
                    };
                    const std::size_t ifd = u32(4);
                    if (ifd + 2 <= tn)
                    {
                        for (std::uint32_t e = 0, c = u16(ifd); e < c && e < 64; ++e)
                        {
                            const std::size_t en = ifd + 2 + static_cast<std::size_t>(e) * 12;
                            if (u16(en) != 0xB002) continue;
                            const std::size_t entries = std::min<std::size_t>(u32(en + 4) / 16, 64), at = u32(en + 8);
                            for (std::size_t k = 1; k < entries; ++k)
                            {
                                const std::uint32_t type = u32(at + k * 16) & 0x00FFFFFFu;
                                if (type != 0x010001u && type != 0x010002u) continue;
                                const std::size_t sz = u32(at + k * 16 + 4), off = u32(at + k * 16 + 8);
                                if (sz > length && off != 0 && base + off + sz <= n) { offset = base + off; length = sz; }
                            }
                        }
                    }
                }
                i += 2 + len;
            }
            return length > 0;
        }

        /// 5.1.7: 8-bit JPEG through libjpeg-turbo at the smallest DCT scale (1/2, 1/4, 1/8) that still covers the
        /// target, then the preset's WIC scaler down to the target. Measured on 24 MP camera JPEGs: several times faster
        /// than WIC's IWICBitmapSourceTransform reduction (SIMD Huffman/IDCT; the fast integer IDCT and plain chroma
        /// upsampling are invisible once the result is shrunk again, and High keeps the accurate ones). Anything unusual
        /// (CMYK, 12-bit, lossless, any decoder warning) returns false and WIC decodes it exactly as before.
        /// `preview`: the bytes are a camera's MPF preview; it must cover the target and have the main image's aspect
        /// ratio (sourceWidth/sourceHeight, within 1%), and it may decode at full size.
        bool DecodeJpegTurbo(IWICImagingFactory* factory, const std::uint8_t* data, std::size_t size,
                             std::uint32_t targetWidth, std::uint32_t targetHeight, const QualityProfile& profile, Image& out,
                             bool preview = false, std::uint32_t sourceWidth = 0, std::uint32_t sourceHeight = 0)
        {
            if (!factory || !data || size < 4 || size > MaxSourceBytes) return false;
            tjhandle h = tj3Init(TJINIT_DECOMPRESS);
            if (!h) return false;
            struct Guard { tjhandle h; ~Guard() { tj3Destroy(h); } } guard{ h };
            if (tj3DecompressHeader(h, data, size) != 0) return false;
            const int width = tj3Get(h, TJPARAM_JPEGWIDTH), height = tj3Get(h, TJPARAM_JPEGHEIGHT);
            const int colorspace = tj3Get(h, TJPARAM_COLORSPACE);
            if (width <= 0 || height <= 0 || width > static_cast<int>(MaxDimension) || height > static_cast<int>(MaxDimension)) return false;
            if (static_cast<std::uint64_t>(width) * height > MaxPixels) return false;
            if (tj3Get(h, TJPARAM_PRECISION) != 8 || tj3Get(h, TJPARAM_LOSSLESS) == 1) return false;
            if (colorspace != TJCS_YCbCr && colorspace != TJCS_GRAY && colorspace != TJCS_RGB) return false;
            if (tj3Get(h, TJPARAM_SUBSAMP) == TJSAMP_UNKNOWN) return false;
            if (preview)
            {
                if (static_cast<std::uint32_t>(width) < targetWidth || static_cast<std::uint32_t>(height) < targetHeight) return false;
                if (sourceWidth == 0 || sourceHeight == 0) return false;
                const double a = static_cast<double>(width) / height, b = static_cast<double>(sourceWidth) / sourceHeight;
                if (std::abs(a - b) > 0.01 * b) return false;
            }
            tjscalingfactor scale{ 1, 1 };
            for (int denom = 8; denom > 1; denom /= 2)
            {
                const tjscalingfactor f{ 1, denom };
                if (static_cast<std::uint32_t>(TJSCALED(width, f)) >= targetWidth && static_cast<std::uint32_t>(TJSCALED(height, f)) >= targetHeight)
                {
                    scale = f;
                    break;
                }
            }
            if (scale.denom == 1 && !preview) return false; // no reduction possible: WIC's own path is as good
            tj3Set(h, TJPARAM_STOPONWARNING, 1);
            tj3Set(h, TJPARAM_FASTDCT, profile.quality == Quality::High ? 0 : 1);
            tj3Set(h, TJPARAM_FASTUPSAMPLE, profile.quality == Quality::High ? 0 : 1);
            if (tj3SetScalingFactor(h, scale) != 0) return false;
            const int w = TJSCALED(width, scale), hgt = TJSCALED(height, scale);
            std::vector<std::uint8_t> pixels;
            try { pixels.resize(static_cast<std::size_t>(w) * hgt * 4); }
            catch (...) { return false; }
            if (tj3Decompress8(h, data, size, pixels.data(), w * 4, TJPF_BGRA) != 0) return false;
            Com<IWICBitmap> bitmap;
            if (FAILED(factory->CreateBitmapFromMemory(static_cast<UINT>(w), static_cast<UINT>(hgt), GUID_WICPixelFormat32bppPBGRA,
                                                       static_cast<UINT>(w) * 4, static_cast<UINT>(pixels.size()), pixels.data(),
                                                       bitmap.put())) || !bitmap)
                return false;
            return CopySourceToImage(factory, bitmap.p, targetWidth, targetHeight, profile.interpolation, out);
        }

        /// Progressive JPEG DC-only thumbnail (see GlideJpegDc.cpp). Needs ceil(w/8) x ceil(h/8) to cover the target.
        bool DecodeJpegDcPrefix(IWICImagingFactory* factory, Source& source, std::uint32_t sourceWidth, std::uint32_t sourceHeight,
                                std::uint32_t targetWidth, std::uint32_t targetHeight, const QualityProfile& profile, Image& out)
        {
            if (!factory || (sourceWidth + 7) / 8 < targetWidth || (sourceHeight + 7) / 8 < targetHeight) return false;
            const std::size_t total = source.Size();
            std::uint8_t* pixels = nullptr;
            int w = 0, h = 0;
            bool ok = false;
            for (std::size_t want = 1024 * 1024;; want *= 4)
            {
                const std::size_t ask = std::min(want, total);
                std::size_t have = 0;
                const std::uint8_t* head = source.Head(ask, have);
                if (!head || have < 4) return false;
                // A prefix that ends inside the DC scans makes the reader fail; retry with more bytes, up to the whole file.
                if (GlideJpegDcOnly(head, have, &pixels, &w, &h)) { ok = true; break; }
                if (have >= total) return false;
                if (head[0] != 0xFF || head[1] != 0xD8) return false;
            }
            struct Free { std::uint8_t* p; ~Free() { if (p) CoTaskMemFree(p); } } guard{ pixels };
            if (!ok || w <= 0 || h <= 0) return false;
            Com<IWICBitmap> bitmap;
            if (FAILED(factory->CreateBitmapFromMemory(static_cast<UINT>(w), static_cast<UINT>(h), GUID_WICPixelFormat32bppPBGRA,
                                                       static_cast<UINT>(w) * 4, static_cast<UINT>(w) * h * 4, pixels, bitmap.put())) || !bitmap)
                return false;
            return CopySourceToImage(factory, bitmap.p, targetWidth, targetHeight, profile.interpolation, out) && out.Valid();
        }

        bool DecodeWithWic(IWICImagingFactory* factory, IStream* stream, const Edges& edges,
                           const QualityProfile& profile, bool preferEmbedded, DecodeResult& result, Source* source = nullptr)
        {
            if (!factory || !stream) return false;
            Com<IWICBitmapDecoder> decoder;
            if (FAILED(factory->CreateDecoderFromStream(stream, nullptr, WICDecodeMetadataCacheOnDemand, decoder.put())) || !decoder)
                return false;

            GUID container{};
            decoder->GetContainerFormat(&container);
            if (container == GUID_ContainerFormatGif)
            {
                std::uint32_t width = 0, height = 0;
                if (!DecodeGif(factory, decoder.p, edges, profile, result.image, width, height)) return false;
                result.decoder = "gif";
                result.sourceWidth = width;
                result.sourceHeight = height;
                return result.image.Valid();
            }

            Com<IWICBitmapFrameDecode> frame;
            if (FAILED(decoder->GetFrame(0, frame.put())) || !frame) return false;
            UINT sourceWidth = 0, sourceHeight = 0;
            if (FAILED(frame->GetSize(&sourceWidth, &sourceHeight)) || sourceWidth == 0 || sourceHeight == 0) return false;
            if (sourceWidth > MaxDimension || sourceHeight > MaxDimension) return false;
            result.sourceWidth = sourceWidth;
            result.sourceHeight = sourceHeight;
            const std::uint16_t orientation = ReadOrientation(frame.p);

            if (preferEmbedded)
            {
                // 1. The frame's own thumbnail (EXIF IFD1 in JPEG, TIFF sub-IFD, RAW thumbnails).
                Com<IWICBitmapSource> preview;
                if (SUCCEEDED(frame->GetThumbnail(preview.put())) && preview &&
                    UseEmbedded(factory, preview.p, sourceWidth, sourceHeight, edges, profile, result.image))
                {
                    // Embedded previews are stored in sensor orientation like the main image.
                    ApplyOrientation(result.image, orientation);
                    result.decoder = "embedded";
                    result.embedded = true;
                    return result.image.Valid();
                }
                // 2. The container's preview (RAW codecs expose their large JPEG preview here).
                Com<IWICBitmapSource> containerPreview;
                if (SUCCEEDED(decoder->GetPreview(containerPreview.put())) && containerPreview &&
                    UseEmbedded(factory, containerPreview.p, sourceWidth, sourceHeight, edges, profile, result.image))
                {
                    ApplyOrientation(result.image, orientation);
                    result.decoder = "preview";
                    result.embedded = true;
                    return result.image.Valid();
                }
            }

            std::uint32_t targetWidth = 0, targetHeight = 0;
            FitWithin(sourceWidth, sourceHeight, edges.decode, targetWidth, targetHeight);
            if (source && container == GUID_ContainerFormatJpeg)
            {
                // 5.2.0: progressive JPEG whose 1/8 picture still covers the thumbnail: Huffman-decode only the first
                // (DC) scans, a few ms per 45 MP file against the several hundred ms of libjpeg-turbo's scaled decode,
                // which has to entropy-decode every scan. Reads only a growing prefix of the file (the DC scans come
                // first). Anything the reader declines (baseline, arithmetic, 12-bit...) falls through unchanged.
                if (DecodeJpegDcPrefix(factory, *source, sourceWidth, sourceHeight, targetWidth, targetHeight, profile, result.image))
                {
                    ApplyOrientation(result.image, orientation);
                    result.decoder = "dc";
                    return result.image.Valid();
                }
                std::size_t size = 0;
                const std::uint8_t* data = source->All(size);
                // Camera JPEGs (Canon, Nikon, Sony, Fujifilm, ...) carry a 1620x1080-class MPF preview after the main
                // image: when it covers the thumbnail it costs ~1/30 of the main image's entropy decode.
                std::size_t previewOffset = 0, previewLength = 0;
                Image previewImage;
                if (data && preferEmbedded && FindMpfPreview(data, size, previewOffset, previewLength) &&
                    DecodeJpegTurbo(factory, data + previewOffset, previewLength, targetWidth, targetHeight, profile, previewImage,
                                    true, sourceWidth, sourceHeight) && previewImage.Valid())
                {
                    result.image = std::move(previewImage);
                    ApplyOrientation(result.image, orientation);
                    result.decoder = "mpf";
                    result.embedded = true;
                    return result.image.Valid();
                }
                Image fast;
                if (data && DecodeJpegTurbo(factory, data, size, targetWidth, targetHeight, profile, fast) && fast.Valid())
                {
                    result.image = std::move(fast);
                    ApplyOrientation(result.image, orientation);
                    result.decoder = "turbo";
                    return result.image.Valid();
                }
            }
            bool reduced = false;
            if (!DecodeFrameReduced(factory, frame.p, sourceWidth, sourceHeight, targetWidth, targetHeight,
                                    profile.interpolation, result.image, reduced))
                return false;
            ApplyOrientation(result.image, orientation);
            result.decoder = reduced ? "wic-reduced" : "wic";
            return result.image.Valid();
        }

        // ------------------------------------------------------- compact decoders --------------

        class Reader
        {
        public:
            Reader(const std::uint8_t* data, std::size_t size) : data_(data), size_(size) {}
            std::size_t Position() const { return position_; }
            std::size_t Size() const { return size_; }
            bool Seek(std::size_t position) { if (position > size_) return false; position_ = position; return true; }
            bool Skip(std::size_t count) { return Seek(position_ + count); }
            std::uint8_t U8() { return position_ < size_ ? data_[position_++] : 0; }
            std::uint16_t U16Le() { const auto a = U8(); return static_cast<std::uint16_t>(a | (U8() << 8)); }
            std::uint16_t U16Be() { const auto a = U8(); return static_cast<std::uint16_t>((a << 8) | U8()); }
            std::uint32_t U32Le() { const auto a = U16Le(); return static_cast<std::uint32_t>(a | (U16Le() << 16)); }
            std::uint32_t U32Be() { const auto a = U16Be(); return static_cast<std::uint32_t>((a << 16) | U16Be()); }
            bool Bytes(void* destination, std::size_t count)
            {
                if (position_ + count > size_) return false;
                std::memcpy(destination, data_ + position_, count);
                position_ += count;
                return true;
            }
            const std::uint8_t* Raw() const { return data_; }
            bool Remaining(std::size_t count) const { return position_ + count <= size_; }

        private:
            const std::uint8_t* data_;
            std::size_t size_;
            std::size_t position_ = 0;
        };

        void SetPixel(Image& image, std::uint32_t x, std::uint32_t y, std::uint8_t r, std::uint8_t g, std::uint8_t b, std::uint8_t a = 255)
        {
            std::uint8_t* p = image.pixels.data() + (static_cast<std::size_t>(y) * image.width + x) * 4;
            p[0] = b; p[1] = g; p[2] = r; p[3] = a;
        }

        std::uint32_t ReadU32BeAt(const std::uint8_t* data, std::size_t size, std::size_t position)
        {
            if (position + 4 > size) return 0;
            return (static_cast<std::uint32_t>(data[position]) << 24) |
                   (static_cast<std::uint32_t>(data[position + 1]) << 16) |
                   (static_cast<std::uint32_t>(data[position + 2]) << 8) |
                   static_cast<std::uint32_t>(data[position + 3]);
        }

        bool DecodeTga(const std::uint8_t* data, std::size_t size, Image& out)
        {
            Reader r(data, size);
            const std::uint8_t idLength = r.U8();
            const std::uint8_t colorMapType = r.U8();
            const std::uint8_t imageType = r.U8();
            const std::uint16_t colorMapFirst = r.U16Le();
            const std::uint16_t colorMapLength = r.U16Le();
            const std::uint8_t colorMapEntrySize = r.U8();
            r.U16Le(); r.U16Le();            // x/y origin
            const std::uint16_t width = r.U16Le();
            const std::uint16_t height = r.U16Le();
            const std::uint8_t bpp = r.U8();
            const std::uint8_t descriptor = r.U8();
            if (width == 0 || height == 0 || !r.Skip(idLength)) return false;
            if (bpp != 8 && bpp != 15 && bpp != 16 && bpp != 24 && bpp != 32) return false;
            if (!AllocateImage(width, height, out)) return false;

            const bool rle = imageType == 9 || imageType == 10 || imageType == 11;
            const int base = imageType >= 9 ? imageType - 8 : imageType;
            const bool colorMapped = base == 1;
            const bool trueColor = base == 2;
            const bool gray = base == 3;
            if (!colorMapped && !trueColor && !gray) return false;

            // The colour map follows the ID field; its size and index base come from the header.
            const std::uint8_t* palette = nullptr;
            const std::size_t entryBytes = (colorMapEntrySize + 7) / 8;
            if (colorMapType == 1)
            {
                if (entryBytes < 2 || entryBytes > 4) return false;
                const std::size_t paletteBytes = static_cast<std::size_t>(colorMapLength) * entryBytes;
                if (!r.Remaining(paletteBytes)) return false;
                palette = r.Raw() + r.Position();
                r.Skip(paletteBytes);
            }
            if (colorMapped && !palette) return false;

            const int pixelBytes = (bpp + 7) / 8;
            if (pixelBytes > 4) return false;
            const bool topLeft = (descriptor & 0x20) != 0;
            const std::uint32_t total = static_cast<std::uint32_t>(width) * height;
            std::uint32_t produced = 0;

            auto readColor = [&](std::uint8_t* bgra) -> bool
            {
                if (trueColor)
                {
                    if (pixelBytes == 2)
                    {
                        const std::uint16_t value = r.U16Le();
                        bgra[0] = static_cast<std::uint8_t>(((value & 0x1F) * 255) / 31);
                        bgra[1] = static_cast<std::uint8_t>((((value >> 5) & 0x1F) * 255) / 31);
                        bgra[2] = static_cast<std::uint8_t>((((value >> 10) & 0x1F) * 255) / 31);
                        bgra[3] = (descriptor & 0x0F) ? 255 : 255;
                        return true;
                    }
                    if (!r.Bytes(bgra, pixelBytes)) return false;
                    // 32-bit TGA without declared alpha bits stores an unused byte (often 0): opaque.
                    bgra[3] = pixelBytes >= 4 && (descriptor & 0x0F) != 0 ? bgra[3] : 255;
                    return true;
                }
                if (gray)
                {
                    const std::uint8_t value = r.U8();
                    bgra[0] = bgra[1] = bgra[2] = value;
                    bgra[3] = 255;
                    return true;
                }
                // colour-mapped
                const std::uint32_t index = pixelBytes == 2 ? r.U16Le() : r.U8();
                if (index < colorMapFirst || index - colorMapFirst >= colorMapLength) return false;
                const std::uint8_t* entry = palette + static_cast<std::size_t>(index - colorMapFirst) * entryBytes;
                if (entryBytes == 2)
                {
                    const std::uint16_t value = static_cast<std::uint16_t>(entry[0] | (entry[1] << 8));
                    bgra[0] = static_cast<std::uint8_t>(((value & 0x1F) * 255) / 31);
                    bgra[1] = static_cast<std::uint8_t>((((value >> 5) & 0x1F) * 255) / 31);
                    bgra[2] = static_cast<std::uint8_t>((((value >> 10) & 0x1F) * 255) / 31);
                    bgra[3] = 255;
                }
                else
                {
                    bgra[0] = entry[0]; bgra[1] = entry[1]; bgra[2] = entry[2];
                    bgra[3] = entryBytes == 4 ? entry[3] : 255;
                }
                return true;
            };

            while (produced < total)
            {
                int run = 1;
                if (rle)
                {
                    std::uint8_t packet = r.U8();
                    run = (packet & 0x7F) + 1;
                    if (packet & 0x80) // raw packet
                    {
                        for (int i = 0; i < run && produced < total; ++i, ++produced)
                        {
                            std::uint8_t bgra[4] = { 0, 0, 0, 255 };
                            if (!readColor(bgra)) return false;
                            const std::uint32_t index = produced;
                            const std::uint32_t x = index % width;
                            const std::uint32_t y = index / width;
                            const std::uint32_t fy = topLeft ? y : height - 1 - y;
                            SetPixel(out, x, fy, bgra[2], bgra[1], bgra[0], bgra[3]);
                        }
                        continue;
                    }
                }
                std::uint8_t bgra[4] = { 0, 0, 0, 255 };
                if (!readColor(bgra)) return false;
                for (int i = 0; i < run && produced < total; ++i, ++produced)
                {
                    const std::uint32_t index = produced;
                    const std::uint32_t x = index % width;
                    const std::uint32_t y = index / width;
                    const std::uint32_t fy = topLeft ? y : height - 1 - y;
                    SetPixel(out, x, fy, bgra[2], bgra[1], bgra[0], bgra[3]);
                }
            }
            return true;
        }

        bool DecodePcx(const std::uint8_t* data, std::size_t size, Image& out)
        {
            if (size < 128) return false;
            Reader r(data, size);
            r.U8();                           // manufacturer
            r.U8();                           // version
            const std::uint8_t encoding = r.U8();
            const std::uint8_t bitsPerPixel = r.U8();
            const std::uint16_t xMin = r.U16Le(), yMin = r.U16Le(), xMax = r.U16Le(), yMax = r.U16Le();
            r.Skip(4);                        // horizontal/vertical resolution
            r.Skip(48);                       // 16-colour palette
            r.U8();                           // reserved
            const std::uint8_t planes = r.U8();
            const std::uint16_t headerBytesPerPlane = r.U16Le();
            r.U16Le();                        // palette type
            r.Skip(58);                       // header filler
            if (encoding != 1 || bitsPerPixel != 1 && bitsPerPixel != 2 && bitsPerPixel != 4 && bitsPerPixel != 8)
                return false;
            const bool rgb24 = bitsPerPixel == 8 && planes == 3;
            if (planes != 1 && !rgb24) return false;
            const std::uint32_t width = static_cast<std::uint32_t>(xMax - xMin) + 1;
            const std::uint32_t height = static_cast<std::uint32_t>(yMax - yMin) + 1;
            if (!AllocateImage(width, height, out)) return false;

            std::uint8_t palette[256][3] = {};
            if (bitsPerPixel == 8 && !rgb24)
            {
                // VGA palette lives in the final 769 bytes: 0x0C then 256 RGB triples.
                if (size < 769) return false;
                const std::uint8_t* tail = data + size - 769;
                if (tail[0] != 0x0C) return false;
                for (int i = 0; i < 256; ++i)
                {
                    palette[i][0] = tail[1 + i * 3 + 0];
                    palette[i][1] = tail[1 + i * 3 + 1];
                    palette[i][2] = tail[1 + i * 3 + 2];
                }
            }
            else if (bitsPerPixel == 4 || bitsPerPixel == 1)
            {
                for (int i = 0; i < 16; ++i)
                {
                    palette[i][0] = data[16 + i * 3 + 0];
                    palette[i][1] = data[16 + i * 3 + 1];
                    palette[i][2] = data[16 + i * 3 + 2];
                }
            }

            // Each plane's scanline is padded to the header's (even) bytes-per-plane value.
            const std::uint32_t minPlaneBytes = (width * bitsPerPixel + 7) / 8;
            const std::uint32_t planeBytes = headerBytesPerPlane >= minPlaneBytes ? headerBytesPerPlane : minPlaneBytes;
            const std::uint32_t bytesPerLine = planes * planeBytes;
            std::vector<std::uint8_t> line(bytesPerLine);
            std::size_t read = 128;
            for (std::uint32_t y = 0; y < height; ++y)
            {
                std::size_t produced = 0;
                while (produced < bytesPerLine)
                {
                    if (read >= size) return false;
                    std::uint8_t value = data[read++];
                    if ((value & 0xC0) == 0xC0)
                    {
                        const int run = value & 0x3F;
                        if (read >= size) return false;
                        const std::uint8_t repeated = data[read++];
                        for (int i = 0; i < run && produced < bytesPerLine; ++i) line[produced++] = repeated;
                    }
                    else
                    {
                        line[produced++] = value;
                    }
                }
                for (std::uint32_t x = 0; x < width; ++x)
                {
                    std::uint8_t r8 = 0, g8 = 0, b8 = 0;
                    if (rgb24)
                    {
                        // Planes are stored R, G, B.
                        r8 = line[x];
                        g8 = line[planeBytes + x];
                        b8 = line[planeBytes * 2 + x];
                    }
                    else if (bitsPerPixel == 8)
                    {
                        const std::uint8_t index = line[x];
                        r8 = palette[index][0]; g8 = palette[index][1]; b8 = palette[index][2];
                    }
                    else
                    {
                        const std::uint32_t rowBytes = (width * bitsPerPixel + 7) / 8;
                        std::uint32_t index = 0;
                        if (bitsPerPixel == 1)
                        {
                            index = (line[x / 8] >> (7 - (x % 8))) & 1;
                            index = index ? 15 : 0;
                        }
                        else if (bitsPerPixel == 2)
                        {
                            index = (line[x / 4] >> (6 - 2 * (x % 4))) & 3;
                        }
                        else
                        {
                            index = (line[x / 2] >> (4 - 4 * (x % 2))) & 0x0F;
                        }
                        (void)rowBytes;
                        r8 = palette[index][0]; g8 = palette[index][1]; b8 = palette[index][2];
                    }
                    SetPixel(out, x, y, r8, g8, b8);
                }
            }
            return true;
        }

        bool DecodePnm(const std::uint8_t* data, std::size_t size, Image& out)
        {
            Reader r(data, size);
            auto skipWhitespaceAndComments = [&]()
            {
                while (r.Remaining(1))
                {
                    const std::uint8_t c = data[r.Position()];
                    if (c == '#') { while (r.Remaining(1) && data[r.Position()] != '\n') r.Skip(1); }
                    else if (c == ' ' || c == '\t' || c == '\r' || c == '\n') r.Skip(1);
                    else break;
                }
            };
            auto readNumber = [&]() -> long
            {
                skipWhitespaceAndComments();
                long value = 0;
                bool any = false;
                while (r.Remaining(1))
                {
                    const std::uint8_t c = data[r.Position()];
                    if (c < '0' || c > '9') break;
                    value = value * 10 + (c - '0');
                    any = true;
                    r.Skip(1);
                }
                return any ? value : -1;
            };

            if (size < 2 || !HasPrefix(data, size, "P", 1)) return false;
            // The magic is the ASCII digit after 'P' ("P1".."P7").
            const int kind = data[1] - '0';
            if (kind < 1 || kind > 7) return false;
            r.Skip(2);

            if (kind == 7) // PAM
            {
                std::uint32_t width = 0, height = 0, depth = 0, maxValue = 255;
                // Parse the header line by line until ENDHDR.
                while (r.Remaining(1))
                {
                    std::string line;
                    while (r.Remaining(1) && data[r.Position()] != '\n') line.push_back(static_cast<char>(r.U8()));
                    if (r.Remaining(1)) r.Skip(1);
                    if (line.rfind("WIDTH", 0) == 0) width = static_cast<std::uint32_t>(std::strtoul(line.c_str() + 5, nullptr, 10));
                    else if (line.rfind("HEIGHT", 0) == 0) height = static_cast<std::uint32_t>(std::strtoul(line.c_str() + 6, nullptr, 10));
                    else if (line.rfind("DEPTH", 0) == 0) depth = static_cast<std::uint32_t>(std::strtoul(line.c_str() + 5, nullptr, 10));
                    else if (line.rfind("MAXVAL", 0) == 0) maxValue = static_cast<std::uint32_t>(std::strtoul(line.c_str() + 6, nullptr, 10));
                    else if (line.rfind("ENDHDR", 0) == 0) break;
                }
                if (width == 0 || height == 0 || depth == 0 || depth > 4) return false;
                if (!AllocateImage(width, height, out)) return false;
                const std::size_t bytesPerSample = maxValue > 255 ? 2 : 1;
                for (std::uint32_t y = 0; y < height; ++y)
                {
                    for (std::uint32_t x = 0; x < width; ++x)
                    {
                        std::uint8_t samples[4] = { 0, 0, 0, 255 };
                        for (std::uint32_t c = 0; c < depth; ++c)
                        {
                            std::uint32_t value = 0;
                            if (bytesPerSample == 2) value = r.U16Be();
                            else value = r.U8();
                            if (maxValue != 0 && maxValue != 255)
                                value = static_cast<std::uint32_t>((value * 255u) / maxValue);
                            samples[c] = static_cast<std::uint8_t>(value);
                        }
                        if (depth >= 3) SetPixel(out, x, y, samples[0], samples[1], samples[2], depth >= 4 ? samples[3] : 255);
                        else SetPixel(out, x, y, samples[0], samples[0], samples[0]);
                    }
                }
                return true;
            }

            const long widthLong = readNumber();
            const long heightLong = readNumber();
            long maxValue = 1;
            if (kind != 1 && kind != 4) maxValue = readNumber();
            if (widthLong <= 0 || heightLong <= 0 || maxValue <= 0 || maxValue > 65535) return false;
            const auto width = static_cast<std::uint32_t>(widthLong);
            const auto height = static_cast<std::uint32_t>(heightLong);
            if (!AllocateImage(width, height, out)) return false;

            const bool ascii = kind == 1 || kind == 2 || kind == 3;
            // Binary rasters start after exactly one whitespace byte following the header.
            if (!ascii && !r.Skip(1)) return false;
            const std::size_t bytesPerSample = maxValue > 255 ? 2 : 1;
            auto nextSample = [&]() -> std::uint32_t
            {
                if (ascii)
                {
                    const long value = readNumber();
                    return value < 0 ? 0u : static_cast<std::uint32_t>(value);
                }
                if (bytesPerSample == 2) return r.U16Be();
                return r.U8();
            };
            auto scale = [&](std::uint32_t value) -> std::uint8_t
            {
                if (value > static_cast<std::uint32_t>(maxValue)) value = static_cast<std::uint32_t>(maxValue);
                if (maxValue == 255) return static_cast<std::uint8_t>(value);
                return static_cast<std::uint8_t>((value * 255u) / static_cast<std::uint32_t>(maxValue));
            };

            if (kind == 4)
            {
                // Binary PBM pads every row to a byte boundary.
                const std::size_t rowBytes = (static_cast<std::size_t>(width) + 7) / 8;
                std::vector<std::uint8_t> row(rowBytes);
                for (std::uint32_t y = 0; y < height; ++y)
                {
                    if (!r.Bytes(row.data(), rowBytes)) return false;
                    for (std::uint32_t x = 0; x < width; ++x)
                    {
                        const bool set = (row[x / 8] >> (7 - (x % 8))) & 1;
                        const std::uint8_t value = set ? 0 : 255;
                        SetPixel(out, x, y, value, value, value);
                    }
                }
                return true;
            }

            for (std::uint32_t y = 0; y < height; ++y)
            {
                for (std::uint32_t x = 0; x < width; ++x)
                {
                    if (kind == 1) // ASCII PBM bitmap: 1 = black; digits may be unseparated
                    {
                        skipWhitespaceAndComments();
                        if (!r.Remaining(1)) return false;
                        const std::uint32_t bit = r.U8() == '1' ? 1u : 0u;
                        const std::uint8_t value = bit ? 0 : 255;
                        SetPixel(out, x, y, value, value, value);
                    }
                    else if (kind == 2 || kind == 5) // grey
                    {
                        const std::uint8_t value = scale(nextSample());
                        SetPixel(out, x, y, value, value, value);
                    }
                    else // P3/P6 colour
                    {
                        const std::uint8_t red = scale(nextSample());
                        const std::uint8_t green = scale(nextSample());
                        const std::uint8_t blue = scale(nextSample());
                        SetPixel(out, x, y, red, green, blue);
                    }
                }
            }
            return true;
        }

        bool DecodeQoi(const std::uint8_t* data, std::size_t size, Image& out)
        {
            if (size < 14 || std::memcmp(data, "qoif", 4) != 0) return false;
            Reader r(data, size);
            r.Skip(4);
            const std::uint32_t width = r.U32Be();
            const std::uint32_t height = r.U32Be();
            const std::uint8_t channels = r.U8();
            r.U8(); // colour space
            if (!AllocateImage(width, height, out)) return false;
            (void)channels;

            std::uint8_t index[64][4] = {};
            std::uint8_t px[4] = { 0, 0, 0, 255 };
            const std::uint32_t total = width * height;
            std::uint32_t produced = 0;
            while (produced < total)
            {
                const std::uint8_t b1 = r.U8();
                if (b1 == 0xFE)
                {
                    px[0] = r.U8(); px[1] = r.U8(); px[2] = r.U8();
                }
                else if (b1 == 0xFF)
                {
                    px[0] = r.U8(); px[1] = r.U8(); px[2] = r.U8(); px[3] = r.U8();
                }
                else
                {
                    switch (b1 & 0xC0)
                    {
                    case 0x00: // INDEX
                        px[0] = index[b1 & 0x3F][0];
                        px[1] = index[b1 & 0x3F][1];
                        px[2] = index[b1 & 0x3F][2];
                        px[3] = index[b1 & 0x3F][3];
                        break;
                    case 0x40: // DIFF (single byte)
                        px[0] = static_cast<std::uint8_t>(px[0] + ((b1 >> 4) & 0x03) - 2);
                        px[1] = static_cast<std::uint8_t>(px[1] + ((b1 >> 2) & 0x03) - 2);
                        px[2] = static_cast<std::uint8_t>(px[2] + (b1 & 0x03) - 2);
                        break;
                    case 0x80:
                    {
                        const std::uint8_t b2 = r.U8();
                        const int dg = (b1 & 0x3F) - 32;
                        px[0] = static_cast<std::uint8_t>(px[0] + dg + (b2 >> 4) - 8);
                        px[1] = static_cast<std::uint8_t>(px[1] + dg);
                        px[2] = static_cast<std::uint8_t>(px[2] + dg + (b2 & 0x0F) - 8);
                        break;
                    }
                    default: // 0xC0 run
                    {
                        const int run = (b1 & 0x3F) + 1;
                        for (int i = 0; i < run && produced < total; ++i, ++produced)
                            SetPixel(out, produced % width, produced / width, px[0], px[1], px[2], px[3]);
                        const std::uint8_t hash = static_cast<std::uint8_t>((px[0] * 3 + px[1] * 5 + px[2] * 7 + px[3] * 11) % 64);
                        std::memcpy(index[hash], px, 4);
                        continue;
                    }
                    }
                }
                const std::uint8_t hash = static_cast<std::uint8_t>((px[0] * 3 + px[1] * 5 + px[2] * 7 + px[3] * 11) % 64);
                std::memcpy(index[hash], px, 4);
                SetPixel(out, produced % width, produced / width, px[0], px[1], px[2], px[3]);
                ++produced;
            }
            return true;
        }

        bool DecodeHdr(const std::uint8_t* data, std::size_t size, Image& out)
        {
            // Radiance RGBE. Header is text until a blank line, then a resolution line.
            if (!HasPrefix(data, size, "#?", 2)) return false;
            std::size_t position = 0;
            bool sawBlank = false;
            while (position < size && !sawBlank)
            {
                const std::size_t lineStart = position;
                while (position < size && data[position] != '\n') ++position;
                std::size_t lineEnd = position;
                if (lineEnd > lineStart && data[lineEnd - 1] == '\r') --lineEnd;
                if (position < size) ++position;   // consume the newline
                if (lineEnd == lineStart) sawBlank = true;
            }
            // Resolution line: "-Y height +X width" (or variants).
            int heightSign = 0, widthSign = 0;
            std::uint32_t height = 0, width = 0;
            {
                while (position < size && (data[position] == ' ' || data[position] == '\t')) ++position;
                if (position >= size) return false;
                // Each axis is "<sign><axis letter> <count>": skip the sign, the letter and the blanks before
                // the digits (reading digits straight after the sign used to reject every standard file).
                auto skipAxis = [&]()
                {
                    ++position;                                                     // sign
                    if (position < size && (data[position] == 'Y' || data[position] == 'X')) ++position;
                    while (position < size && (data[position] == ' ' || data[position] == '\t')) ++position;
                };
                heightSign = data[position] == '-' ? -1 : 1;
                skipAxis();
                while (position < size && data[position] >= '0' && data[position] <= '9')
                    height = height * 10 + (data[position++] - '0');
                while (position < size && data[position] == ' ') ++position;
                if (position >= size) return false;
                widthSign = data[position] == '-' ? -1 : 1;
                skipAxis();
                while (position < size && data[position] >= '0' && data[position] <= '9')
                    width = width * 10 + (data[position++] - '0');
                if (position < size && data[position] == '\n') ++position;
            }
            if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension) return false;
            if (!AllocateImage(width, height, out)) return false;

            auto writeRgbe = [&](std::uint32_t x, std::uint32_t y, std::uint8_t re, std::uint8_t g, std::uint8_t b, std::uint8_t e)
            {
                std::uint8_t r = 0, gg = 0, bb = 0;
                if (e != 0)
                {
                    const double scale = std::ldexp(1.0, e - (128 + 8));
                    r = static_cast<std::uint8_t>(std::clamp(std::pow(re * scale, 1.0 / 2.2) * 255.0, 0.0, 255.0));
                    gg = static_cast<std::uint8_t>(std::clamp(std::pow(g * scale, 1.0 / 2.2) * 255.0, 0.0, 255.0));
                    bb = static_cast<std::uint8_t>(std::clamp(std::pow(b * scale, 1.0 / 2.2) * 255.0, 0.0, 255.0));
                }
                const std::uint32_t fy = heightSign < 0 ? y : height - 1 - y;
                const std::uint32_t fx = widthSign < 0 ? width - 1 - x : x;
                SetPixel(out, fx, fy, r, gg, bb);
            };

            std::vector<std::uint8_t> scanline(width * 4);
            for (std::uint32_t y = 0; y < height; ++y)
            {
                if (position + 4 > size) return false;
                const bool newRle = width >= 8 && width < 32768 && data[position] == 2 && data[position + 1] == 2 &&
                                    (data[position + 2] & 0x80) == 0;
                if (newRle)
                {
                    const std::uint32_t scanWidth = (data[position + 2] << 8) | data[position + 3];
                    position += 4;
                    if (scanWidth != width) return false;
                    for (int channel = 0; channel < 4; ++channel)
                    {
                        std::uint32_t x = 0;
                        while (x < width)
                        {
                            if (position >= size) return false;
                            std::uint8_t count = data[position++];
                            if (count > 128)
                            {
                                const int run = count - 128;
                                if (position >= size) return false;
                                const std::uint8_t value = data[position++];
                                for (int i = 0; i < run && x < width; ++i) scanline[x++ * 4 + channel] = value;
                            }
                            else
                            {
                                for (int i = 0; i < count && x < width; ++i)
                                {
                                    if (position >= size) return false;
                                    scanline[x++ * 4 + channel] = data[position++];
                                }
                            }
                        }
                    }
                }
                else
                {
                    for (std::uint32_t x = 0; x < width; ++x)
                    {
                        if (position + 4 > size) return false;
                        scanline[x * 4 + 0] = data[position++];
                        scanline[x * 4 + 1] = data[position++];
                        scanline[x * 4 + 2] = data[position++];
                        scanline[x * 4 + 3] = data[position++];
                    }
                }
                for (std::uint32_t x = 0; x < width; ++x)
                    writeRgbe(x, y, scanline[x * 4 + 0], scanline[x * 4 + 1], scanline[x * 4 + 2], scanline[x * 4 + 3]);
            }
            return true;
        }

        bool DecodeWbmp(const std::uint8_t* data, std::size_t size, Image& out)
        {
            Reader r(data, size);
            const std::uint8_t type = r.U8();
            if (type != 0) return false; // only type 0 (no compression) is defined
            r.U8(); // fixed header
            auto readMb = [&]() -> std::uint32_t
            {
                std::uint32_t value = 0;
                for (int i = 0; i < 5; ++i)
                {
                    const std::uint8_t b = r.U8();
                    value = (value << 7) | (b & 0x7F);
                    if ((b & 0x80) == 0) break;
                }
                return value;
            };
            const std::uint32_t width = readMb();
            const std::uint32_t height = readMb();
            if (!AllocateImage(width, height, out)) return false;
            for (std::uint32_t y = 0; y < height; ++y)
            {
                std::uint32_t x = 0;
                while (x < width)
                {
                    if (!r.Remaining(1)) return false;
                    const std::uint8_t b = r.U8();
                    for (int bit = 7; bit >= 0 && x < width; --bit, ++x)
                    {
                        const std::uint8_t value = (b >> bit) & 1 ? 255 : 0; // WBMP type 0: 1 = white, 0 = black
                        SetPixel(out, x, y, value, value, value);
                    }
                }
            }
            return true;
        }

        bool DecodeXbm(const std::uint8_t* data, std::size_t size, Image& out)
        {
            std::string text(reinterpret_cast<const char*>(data), size);
            auto findDefine = [&](const char* suffix) -> long
            {
                std::size_t position = 0;
                while ((position = text.find("#define", position)) != std::string::npos)
                {
                    const std::size_t end = text.find('\n', position);
                    const std::string line = text.substr(position, end == std::string::npos ? std::string::npos : end - position);
                    if (line.find(suffix) != std::string::npos)
                    {
                        const std::size_t valueStart = line.find_last_of(" \t");
                        if (valueStart != std::string::npos)
                            return std::strtol(line.c_str() + valueStart + 1, nullptr, 10);
                    }
                    position = end == std::string::npos ? text.size() : end + 1;
                }
                return -1;
            };
            const long width = findDefine("_width");
            const long height = findDefine("_height");
            if (width <= 0 || height <= 0) return false;
            if (!AllocateImage(static_cast<std::uint32_t>(width), static_cast<std::uint32_t>(height), out)) return false;

            std::vector<std::uint8_t> bits;
            std::size_t position = 0;
            while ((position = text.find("0x", position)) != std::string::npos)
            {
                const std::size_t comma = text.find_first_of(",}", position);
                const std::string token = text.substr(position + 2, (comma == std::string::npos ? text.size() : comma) - position - 2);
                bits.push_back(static_cast<std::uint8_t>(std::strtoul(token.c_str(), nullptr, 16)));
                position = comma == std::string::npos ? text.size() : comma + 1;
                if (bits.size() > (static_cast<std::size_t>(width) * height + 7) / 8 + 8) break;
            }
            const std::size_t rowBytes = (static_cast<std::size_t>(width) + 7) / 8;
            for (long y = 0; y < height; ++y)
            {
                for (long x = 0; x < width; ++x)
                {
                    const std::size_t index = static_cast<std::size_t>(y) * rowBytes + x / 8;
                    if (index >= bits.size()) return false;
                    const bool set = (bits[index] >> (x % 8)) & 1; // LSB first
                    const std::uint8_t value = set ? 0 : 255;
                    SetPixel(out, static_cast<std::uint32_t>(x), static_cast<std::uint32_t>(y), value, value, value);
                }
            }
            return true;
        }

        bool DecodeXpm(const std::uint8_t* data, std::size_t size, Image& out)
        {
            std::string text(reinterpret_cast<const char*>(data), size);
            const std::size_t values = text.find('"');
            if (values == std::string::npos) return false;
            const std::size_t valuesEnd = text.find('"', values + 1);
            if (valuesEnd == std::string::npos) return false;
            std::istringstream header(text.substr(values + 1, valuesEnd - values - 1));
            int width = 0, height = 0, colors = 0, chars = 0;
            if (!(header >> width >> height >> colors >> chars) || width <= 0 || height <= 0 || chars <= 0) return false;
            if (!AllocateImage(static_cast<std::uint32_t>(width), static_cast<std::uint32_t>(height), out)) return false;

            std::vector<std::string> keys(colors);
            std::vector<std::array<std::uint8_t, 4>> valuesRgba(colors, { 0, 0, 0, 255 });
            std::size_t position = valuesEnd + 1;
            for (int i = 0; i < colors; ++i)
            {
                const std::size_t start = text.find('"', position);
                if (start == std::string::npos) return false;
                const std::size_t end = text.find('"', start + 1);
                if (end == std::string::npos) return false;
                const std::string entry = text.substr(start + 1, end - start - 1);
                position = end + 1;
                if (static_cast<int>(entry.size()) < chars) return false;
                keys[i] = entry.substr(0, chars);
                const std::size_t colorAt = entry.find('c');
                if (colorAt == std::string::npos) continue;
                std::string color = entry.substr(colorAt + 1);
                while (!color.empty() && (color.front() == ' ' || color.front() == '\t')) color.erase(color.begin());
                if (color.rfind("None", 0) == 0) { valuesRgba[i][3] = 0; continue; }
                if (color.size() >= 7 && color[0] == '#')
                {
                    const unsigned long value = std::strtoul(color.c_str() + 1, nullptr, 16);
                    valuesRgba[i][0] = static_cast<std::uint8_t>((value >> 16) & 0xFF);
                    valuesRgba[i][1] = static_cast<std::uint8_t>((value >> 8) & 0xFF);
                    valuesRgba[i][2] = static_cast<std::uint8_t>(value & 0xFF);
                }
            }
            for (int y = 0; y < height; ++y)
            {
                const std::size_t start = text.find('"', position);
                if (start == std::string::npos) return false;
                const std::size_t end = text.find('"', start + 1);
                if (end == std::string::npos) return false;
                const std::string row = text.substr(start + 1, end - start - 1);
                position = end + 1;
                for (int x = 0; x < width; ++x)
                {
                    const std::string key = row.substr(static_cast<std::size_t>(x) * chars, chars);
                    for (int i = 0; i < colors; ++i)
                    {
                        if (keys[i] == key)
                        {
                            SetPixel(out, static_cast<std::uint32_t>(x), static_cast<std::uint32_t>(y),
                                     valuesRgba[i][0], valuesRgba[i][1], valuesRgba[i][2], valuesRgba[i][3]);
                            break;
                        }
                    }
                }
            }
            return true;
        }

        bool DecodeSgi(const std::uint8_t* data, std::size_t size, Image& out)
        {
            Reader r(data, size);
            if (r.U16Be() != 0x01DA) return false;
            const std::uint8_t storage = r.U8();
            const std::uint8_t bytesPerChannel = r.U8();
            r.U16Be(); // dimension
            const std::uint16_t width = r.U16Be();
            const std::uint16_t height = r.U16Be();
            const std::uint16_t channels = r.U16Be();
            r.Skip(512 - 12);                 // the SGI header is 512 bytes
            if (width == 0 || height == 0 || channels < 1 || channels > 4) return false;
            if (bytesPerChannel != 1 && bytesPerChannel != 2) return false;
            if (!AllocateImage(width, height, out)) return false;

            const std::uint32_t planeSize = static_cast<std::uint32_t>(width) * height;
            std::vector<std::uint8_t> planar(static_cast<std::size_t>(planeSize) * channels * bytesPerChannel, 0);

            if (storage == 1) // RLE
            {
                // All scanline start offsets come first, then all lengths, ordered channel-major.
                const std::size_t entries = static_cast<std::size_t>(height) * channels;
                const std::size_t tableBytes = entries * 4 * 2;
                if (!r.Remaining(tableBytes)) return false;
                const std::size_t offsetTable = r.Position();
                const std::size_t lengthTable = offsetTable + entries * 4;
                r.Skip(tableBytes);
                for (std::uint32_t channel = 0; channel < channels; ++channel)
                {
                    for (std::uint32_t y = 0; y < height; ++y)
                    {
                        const std::size_t entry = static_cast<std::size_t>(channel) * height + y;
                        const std::uint32_t offset = ReadU32BeAt(data, size, offsetTable + entry * 4);
                        const std::uint32_t length = ReadU32BeAt(data, size, lengthTable + entry * 4);
                        if (offset > size || length > size - offset) return false;
                        std::size_t source = offset;
                        std::size_t produced = 0;
                        std::uint8_t* plane = planar.data() + (static_cast<std::size_t>(channel) * planeSize + y * width) * bytesPerChannel;
                        while (produced < width && source < offset + length)
                        {
                            std::uint8_t packet = data[source++];
                            const int count = packet & 0x7F;
                            if (count == 0) break;
                            if (packet & 0x80)
                            {
                                for (int i = 0; i < count && produced < width; ++i)
                                {
                                    for (int b = 0; b < bytesPerChannel; ++b)
                                        if (source < offset + length) plane[produced * bytesPerChannel + b] = data[source++];
                                    ++produced;
                                }
                            }
                            else
                            {
                                for (int i = 0; i < count && produced < width; ++i)
                                    for (int b = 0; b < bytesPerChannel; ++b)
                                        plane[produced * bytesPerChannel + b] = source < offset + length ? data[source] : 0;
                                if (source < offset + length) ++source;
                                produced += count;
                            }
                        }
                    }
                }
            }
            else
            {
                const std::size_t needed = static_cast<std::size_t>(planeSize) * channels * bytesPerChannel;
                if (!r.Remaining(needed)) return false;
                r.Bytes(planar.data(), needed);
            }

            for (std::uint32_t y = 0; y < height; ++y)
            {
                for (std::uint32_t x = 0; x < width; ++x)
                {
                    const std::size_t index = static_cast<std::size_t>(y) * width + x;
                    auto sample = [&](std::uint32_t channel) -> std::uint8_t
                    {
                        const std::uint8_t* base = planar.data() + (static_cast<std::size_t>(channel) * planeSize + index) * bytesPerChannel;
                        return bytesPerChannel == 2 ? base[0] : base[0]; // 16-bit: take the high byte
                    };
                    const std::uint8_t red = sample(0);
                    const std::uint8_t green = channels >= 3 ? sample(1) : red;
                    const std::uint8_t blue = channels >= 3 ? sample(2) : red;
                    const std::uint8_t alpha = channels == 4 ? sample(3) : 255;
                    SetPixel(out, x, y, red, green, blue, alpha);
                }
            }
            return true;
        }

        // ---------------------------------------------------------------- PSD / PSB ----------
        //
        // Renders the flattened composite ("image data" section) Photoshop stores after the layer
        // data. Layers are never composited here; files saved without "Maximize Compatibility"
        // still carry a composite, it is just occasionally stale.

        std::uint8_t PsdSample(const std::uint8_t* row, std::uint32_t x, std::uint32_t depth)
        {
            switch (depth)
            {
            case 1: return (row[x >> 3] & (0x80 >> (x & 7))) ? 0 : 255;
            case 8: return row[x];
            case 16: return row[x * 2];
            case 32:
            {
                const std::uint8_t* p = row + static_cast<std::size_t>(x) * 4;
                const std::uint32_t bits = (static_cast<std::uint32_t>(p[0]) << 24) | (p[1] << 16) | (p[2] << 8) | p[3];
                float value;
                std::memcpy(&value, &bits, 4);
                if (!(value > 0.0f)) return 0;
                if (value >= 1.0f) return 255;
                return static_cast<std::uint8_t>(std::pow(value, 1.0f / 2.2f) * 255.0f + 0.5f);
            }
            default: return 0;
            }
        }

        bool PsdPackBits(const std::uint8_t* src, std::size_t srcSize, std::uint8_t* dst, std::size_t dstSize)
        {
            std::size_t in = 0, out = 0;
            while (out < dstSize && in < srcSize)
            {
                const int n = static_cast<std::int8_t>(src[in++]);
                if (n >= 0)
                {
                    const std::size_t count = static_cast<std::size_t>(n) + 1;
                    if (in + count > srcSize || out + count > dstSize) return false;
                    std::memcpy(dst + out, src + in, count);
                    in += count; out += count;
                }
                else if (n != -128)
                {
                    const std::size_t count = static_cast<std::size_t>(1 - n);
                    if (in >= srcSize || out + count > dstSize) return false;
                    std::memset(dst + out, src[in++], count);
                    out += count;
                }
            }
            return out == dstSize;
        }

        std::uint64_t PsdLength(Reader& r, bool large)
        {
            if (!large) return r.U32Be();
            const std::uint64_t high = r.U32Be();
            return (high << 32) | r.U32Be();
        }

        bool DecodePsd(const std::uint8_t* data, std::size_t size, Image& out)
        {
            if (size < 26 || std::memcmp(data, "8BPS", 4) != 0) return false;
            Reader r(data, size);
            r.Skip(4);
            const std::uint16_t version = r.U16Be();
            if (version != 1 && version != 2) return false;
            const bool large = version == 2;
            r.Skip(6);
            const std::uint32_t channels = r.U16Be();
            const std::uint32_t height = r.U32Be();
            const std::uint32_t width = r.U32Be();
            const std::uint32_t depth = r.U16Be();
            const std::uint32_t mode = r.U16Be();
            if (channels == 0 || channels > 56) return false;
            if (depth != 1 && depth != 8 && depth != 16 && depth != 32) return false;

            const std::uint32_t paletteLength = r.U32Be();
            const std::size_t paletteStart = r.Position();
            if (!r.Skip(paletteLength)) return false;
            if (!r.Skip(r.U32Be())) return false; // image resources

            const std::uint64_t layerSectionLength = PsdLength(r, large);
            const std::size_t layerSectionStart = r.Position();
            if (layerSectionLength > size - layerSectionStart) return false;
            // A negative layer count means the first extra channel holds the composite's transparency.
            bool mergedAlpha = false;
            if (layerSectionLength >= (large ? 10u : 6u))
            {
                const std::uint64_t layerInfoLength = PsdLength(r, large);
                if (layerInfoLength >= 2) mergedAlpha = static_cast<std::int16_t>(r.U16Be()) < 0;
            }
            if (!r.Seek(layerSectionStart + static_cast<std::size_t>(layerSectionLength))) return false;

            std::uint32_t colorChannels;
            switch (mode)
            {
            case 0: case 1: case 2: case 8: colorChannels = 1; break; // bitmap, gray, indexed, duotone
            case 3: case 9: colorChannels = 3; break;                 // RGB, Lab
            case 4: colorChannels = 4; break;                         // CMYK
            default: return false;
            }
            if (mode == 0 && depth != 1) return false;
            if (mode == 2 && (depth != 8 || paletteLength < 768)) return false;
            if (channels < colorChannels) return false;
            const bool alpha = mergedAlpha && channels > colorChannels && mode != 0 && mode != 2;
            const std::uint32_t needed = colorChannels + (alpha ? 1u : 0u);

            const std::uint16_t compression = r.U16Be();
            if (compression > 1) return false;
            if (!AllocateImage(width, height, out)) return false;
            const std::size_t rowBytes = (static_cast<std::size_t>(width) * depth + 7) / 8;

            std::vector<std::vector<std::uint8_t>> planes(needed);
            std::vector<std::uint8_t> row;
            try
            {
                row.resize(rowBytes);
                for (auto& plane : planes) plane.resize(static_cast<std::size_t>(width) * height);
            }
            catch (...) { out = {}; return false; }

            const std::size_t countSize = large ? 4 : 2;
            const std::size_t tableStart = r.Position();
            const std::uint64_t rows = static_cast<std::uint64_t>(channels) * height;
            const std::uint64_t dataStart = compression == 1 ? tableStart + rows * countSize : tableStart;
            if (dataStart > size) { out = {}; return false; }
            std::size_t cursor = static_cast<std::size_t>(dataStart);

            for (std::uint32_t c = 0; c < needed; ++c)
            {
                for (std::uint32_t y = 0; y < height; ++y)
                {
                    const std::uint8_t* rowData;
                    if (compression == 0)
                    {
                        if (cursor + rowBytes > size) { out = {}; return false; }
                        rowData = data + cursor;
                        cursor += rowBytes;
                    }
                    else
                    {
                        const std::size_t entry = tableStart + (static_cast<std::size_t>(c) * height + y) * countSize;
                        const std::size_t length = large ? ReadU32BeAt(data, size, entry)
                                                         : (static_cast<std::size_t>(data[entry]) << 8) | data[entry + 1];
                        if (cursor + length > size || !PsdPackBits(data + cursor, length, row.data(), rowBytes)) { out = {}; return false; }
                        cursor += length;
                        rowData = row.data();
                    }
                    std::uint8_t* target = planes[c].data() + static_cast<std::size_t>(y) * width;
                    for (std::uint32_t x = 0; x < width; ++x) target[x] = PsdSample(rowData, x, depth);
                }
            }

            const std::uint8_t* palette = data + paletteStart;
            const std::size_t count = static_cast<std::size_t>(width) * height;
            for (std::size_t i = 0; i < count; ++i)
            {
                std::uint8_t red, green, blue;
                const std::uint8_t a = alpha ? planes[colorChannels][i] : 255;
                switch (mode)
                {
                case 2:
                {
                    const std::uint8_t index = planes[0][i];
                    red = palette[index]; green = palette[256 + index]; blue = palette[512 + index];
                    break;
                }
                case 3:
                    red = planes[0][i]; green = planes[1][i]; blue = planes[2][i];
                    break;
                case 4:
                {
                    // PSD stores CMYK inverted: 255 means no ink.
                    const unsigned k = planes[3][i];
                    red = static_cast<std::uint8_t>(planes[0][i] * k / 255);
                    green = static_cast<std::uint8_t>(planes[1][i] * k / 255);
                    blue = static_cast<std::uint8_t>(planes[2][i] * k / 255);
                    break;
                }
                case 9:
                {
                    const double L = planes[0][i] * 100.0 / 255.0;
                    const double fy = (L + 16.0) / 116.0;
                    const double fx = fy + (planes[1][i] - 128.0) / 500.0;
                    const double fz = fy - (planes[2][i] - 128.0) / 200.0;
                    auto inv = [](double t) { return t > 6.0 / 29.0 ? t * t * t : 3.0 * (6.0 / 29.0) * (6.0 / 29.0) * (t - 4.0 / 29.0); };
                    const double X = 0.95047 * inv(fx), Y = inv(fy), Z = 1.08883 * inv(fz);
                    auto gamma = [](double v)
                    {
                        v = std::clamp(v, 0.0, 1.0);
                        v = v <= 0.0031308 ? 12.92 * v : 1.055 * std::pow(v, 1.0 / 2.4) - 0.055;
                        return static_cast<std::uint8_t>(v * 255.0 + 0.5);
                    };
                    red = gamma(3.2406 * X - 1.5372 * Y - 0.4986 * Z);
                    green = gamma(-0.9689 * X + 1.8758 * Y + 0.0415 * Z);
                    blue = gamma(0.0557 * X - 0.2040 * Y + 1.0570 * Z);
                    break;
                }
                default:
                    red = green = blue = planes[0][i];
                    break;
                }
                std::uint8_t* p = out.pixels.data() + i * 4;
                p[0] = blue; p[1] = green; p[2] = red; p[3] = a;
            }
            return true;
        }

        bool DecodeCompact(const std::uint8_t* data, std::size_t size, const std::wstring& extension, Image& out)
        {
            if (extension == L".tga" || extension == L".targa" || extension == L".icb" || extension == L".vda" || extension == L".vst")
                return DecodeTga(data, size, out);
            if (extension == L".pcx") return DecodePcx(data, size, out);
            if (extension == L".pnm" || extension == L".ppm" || extension == L".pgm" || extension == L".pbm" || extension == L".pam")
                return DecodePnm(data, size, out);
            if (extension == L".qoi") return DecodeQoi(data, size, out);
            if (extension == L".psd" || extension == L".psb" || extension == L".pdd") return DecodePsd(data, size, out);
            if (extension == L".hdr" || extension == L".rgbe") return DecodeHdr(data, size, out);
            if (extension == L".wbmp") return DecodeWbmp(data, size, out);
            if (extension == L".xbm") return DecodeXbm(data, size, out);
            if (extension == L".xpm") return DecodeXpm(data, size, out);
            if (extension == L".sgi" || extension == L".rgb" || extension == L".rgba" || extension == L".bw")
                return DecodeSgi(data, size, out);
            return false;
        }

        // ------------------------------------------------------------- SVG (Direct2D) ---------

        // Reads the intrinsic size from an SVG's width/height/viewBox attributes. D2D can scale to a
        // viewport, but we need the aspect ratio before we can choose that viewport.
        bool ReadSvgIntrinsicSize(const std::uint8_t* data, std::size_t size, float& width, float& height)
        {
            const std::size_t limit = std::min<std::size_t>(size, 16 * 1024);
            std::string head(reinterpret_cast<const char*>(data), limit);
            auto attribute = [&](const char* name) -> double
            {
                const std::string needle = std::string(name) + "=\"";
                const std::size_t at = head.find(needle);
                if (at == std::string::npos) return 0.0;
                return std::strtod(head.c_str() + at + needle.size(), nullptr);
            };
            double w = attribute("width");
            double h = attribute("height");
            if (w <= 0 || h <= 0)
            {
                const std::size_t at = head.find("viewBox=\"");
                if (at != std::string::npos)
                {
                    double x = 0, y = 0, vbw = 0, vbh = 0;
                    if (sscanf_s(head.c_str() + at + 9, "%lf %lf %lf %lf", &x, &y, &vbw, &vbh) == 4 && vbw > 0 && vbh > 0)
                    {
                        if (w <= 0) w = vbw;
                        if (h <= 0) h = vbh;
                    }
                }
            }
            if (w <= 0 || h <= 0) return false;
            width = static_cast<float>(w);
            height = static_cast<float>(h);
            return true;
        }

        bool RenderSvg(const std::uint8_t* data, std::size_t size, std::uint32_t maxEdge, Image& out)
        {
            float intrinsicWidth = 0, intrinsicHeight = 0;
            if (!ReadSvgIntrinsicSize(data, size, intrinsicWidth, intrinsicHeight)) return false;

            const double ratio = std::min(static_cast<double>(maxEdge) / intrinsicWidth,
                                          static_cast<double>(maxEdge) / intrinsicHeight);
            const auto targetWidth = static_cast<std::uint32_t>(std::max(1.0, std::floor(intrinsicWidth * ratio)));
            const auto targetHeight = static_cast<std::uint32_t>(std::max(1.0, std::floor(intrinsicHeight * ratio)));
            if (!AllocateImage(targetWidth, targetHeight, out)) return false;

            IStream* stream = SHCreateMemStream(data, static_cast<UINT>(size));
            if (!stream) { out = {}; return false; }

            ID3D11Device* device = nullptr;
            ID3D11DeviceContext* context = nullptr;
            IDXGIDevice* dxgiDevice = nullptr;
            ID2D1Factory1* factory = nullptr;
            ID2D1Device* d2dDevice = nullptr;
            ID2D1DeviceContext* deviceContext = nullptr;
            ID2D1DeviceContext5* deviceContext5 = nullptr;
            ID3D11Texture2D* targetTexture = nullptr;
            ID3D11Texture2D* stagingTexture = nullptr;
            ID2D1Bitmap1* targetBitmap = nullptr;
            ID2D1SvgDocument* svg = nullptr;
            bool ok = false;

            D3D_FEATURE_LEVEL level{};
            const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1 };
            if (FAILED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                         levels, 3, D3D11_SDK_VERSION, &device, &level, &context)) || !device)
                goto cleanup;
            if (FAILED(device->QueryInterface(IID_PPV_ARGS(&dxgiDevice))) || !dxgiDevice) goto cleanup;
            if (FAILED(D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, IID_PPV_ARGS(&factory))) || !factory) goto cleanup;
            if (FAILED(factory->CreateDevice(dxgiDevice, &d2dDevice)) || !d2dDevice) goto cleanup;
            if (FAILED(d2dDevice->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &deviceContext)) || !deviceContext) goto cleanup;
            if (FAILED(deviceContext->QueryInterface(IID_PPV_ARGS(&deviceContext5))) || !deviceContext5) goto cleanup;

            {
                D3D11_TEXTURE2D_DESC description{};
                description.Width = targetWidth;
                description.Height = targetHeight;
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
                const HRESULT hr = deviceContext5->CreateBitmapFromDxgiSurface(surface, &properties, &targetBitmap);
                surface->Release();
                if (FAILED(hr) || !targetBitmap) goto cleanup;
            }

            {
                const D2D1_SIZE_F viewport = D2D1::SizeF(static_cast<float>(targetWidth), static_cast<float>(targetHeight));
                if (FAILED(deviceContext5->CreateSvgDocument(stream, viewport, &svg)) || !svg) goto cleanup;
                deviceContext5->SetTarget(targetBitmap);
                deviceContext5->SetDpi(96.0f, 96.0f);
                deviceContext5->BeginDraw();
                deviceContext5->Clear(D2D1::ColorF(D2D1::ColorF::White));
                // Direct2D draws the document at its intrinsic size; scale it to fill the target.
                deviceContext5->SetTransform(D2D1::Matrix3x2F::Scale(
                    static_cast<float>(targetWidth) / intrinsicWidth,
                    static_cast<float>(targetHeight) / intrinsicHeight));
                deviceContext5->DrawSvgDocument(svg);
                if (FAILED(deviceContext5->EndDraw())) goto cleanup;
                deviceContext5->SetTarget(nullptr);
            }

            {
                context->CopyResource(stagingTexture, targetTexture);
                D3D11_MAPPED_SUBRESOURCE mapped{};
                if (FAILED(context->Map(stagingTexture, 0, D3D11_MAP_READ, 0, &mapped))) goto cleanup;
                for (std::uint32_t y = 0; y < targetHeight; ++y)
                {
                    const std::uint8_t* source = static_cast<const std::uint8_t*>(mapped.pData) + static_cast<std::size_t>(y) * mapped.RowPitch;
                    std::memcpy(out.pixels.data() + static_cast<std::size_t>(y) * targetWidth * 4, source, static_cast<std::size_t>(targetWidth) * 4);
                }
                context->Unmap(stagingTexture, 0);
            }
            ok = true;

        cleanup:
            ComPtr::Release(svg);
            ComPtr::Release(targetBitmap);
            ComPtr::Release(stagingTexture);
            ComPtr::Release(targetTexture);
            ComPtr::Release(deviceContext5);
            ComPtr::Release(deviceContext);
            ComPtr::Release(d2dDevice);
            ComPtr::Release(factory);
            ComPtr::Release(dxgiDevice);
            ComPtr::Release(context);
            ComPtr::Release(device);
            stream->Release();
            if (!ok) out = {};
            return ok;
        }

        // ---------------------------------------------------------------- WebP ----------------

        bool LooksLikeWebp(const std::uint8_t* data, std::size_t size, const std::wstring& extension)
        {
            if (size >= 12 && std::memcmp(data, "RIFF", 4) == 0 && std::memcmp(data + 8, "WEBP", 4) == 0)
                return true;
            return extension == L".webp";
        }

        // Decodes a still WebP (lossy VP8 or lossless VP8L) straight to premultiplied BGRA. libwebp
        // performs the scaled decode itself, so a large source is never materialised at full
        // resolution just to be shrunk afterwards. Returns false for anything it cannot decode
        // (including multi-frame animations), leaving the WIC/icon fallback intact.
        bool DecodeWebp(const std::uint8_t* data, std::size_t size, std::uint32_t maxEdge,
                        const QualityProfile& profile, Image& out, std::uint32_t& sourceWidth, std::uint32_t& sourceHeight)
        {
            if (!data || size == 0 || size > static_cast<std::size_t>(std::numeric_limits<int>::max()))
                return false;

            int width = 0;
            int height = 0;
            if (!WebPGetInfo(data, size, &width, &height) || width <= 0 || height <= 0)
                return false;
            if (static_cast<std::uint32_t>(width) > MaxDimension ||
                static_cast<std::uint32_t>(height) > MaxDimension)
                return false;
            sourceWidth = static_cast<std::uint32_t>(width);
            sourceHeight = static_cast<std::uint32_t>(height);

            std::uint32_t targetWidth = 0, targetHeight = 0;
            FitWithin(sourceWidth, sourceHeight, maxEdge, targetWidth, targetHeight);

            WebPDecoderConfig config;
            if (!WebPInitDecoderConfig(&config)) return false;
            config.output.colorspace = MODE_bgrA; // premultiplied BGRA
            const bool shrinking = targetWidth != sourceWidth || targetHeight != sourceHeight;
            if (shrinking)
            {
                config.options.use_scaling = 1;
                config.options.scaled_width = static_cast<int>(targetWidth);
                config.options.scaled_height = static_cast<int>(targetHeight);
            }
            const bool shrinkAtLeast2x = static_cast<std::uint64_t>(targetWidth) * 2 <= sourceWidth;
            config.options.bypass_filtering = profile.webpBypassFiltering ? 1 : 0;
            config.options.no_fancy_upsampling =
                (profile.webpNoFancyUpsampling && (profile.quality == Quality::Fast || shrinkAtLeast2x)) ? 1 : 0;

            if (WebPDecode(data, size, &config) != VP8_STATUS_OK)
            {
                WebPFreeDecBuffer(&config.output);
                return false;
            }

            const int decodedWidth = config.output.width;
            const int decodedHeight = config.output.height;
            bool ok = false;
            if (decodedWidth > 0 && decodedHeight > 0 &&
                config.output.u.RGBA.rgba != nullptr &&
                config.output.u.RGBA.stride >= decodedWidth * 4)
            {
                if (AllocateImage(static_cast<std::uint32_t>(decodedWidth),
                                  static_cast<std::uint32_t>(decodedHeight), out))
                {
                    const std::uint8_t* source = config.output.u.RGBA.rgba;
                    const std::size_t rowBytes = static_cast<std::size_t>(decodedWidth) * 4;
                    for (int y = 0; y < decodedHeight; ++y)
                    {
                        std::memcpy(out.pixels.data() + static_cast<std::size_t>(y) * rowBytes,
                                    source + static_cast<std::size_t>(y) * config.output.u.RGBA.stride,
                                    rowBytes);
                    }
                    out.premultiplied = true;
                    ok = true;
                }
            }
            WebPFreeDecBuffer(&config.output);
            if (!ok) out = {};
            return ok;
        }

        /// Decodes through one of Glide's codec libraries (lazily loaded, hash-pinned; see CodecProviders.h).
        bool DecodeWithProvider(providers::Kind kind, Source& source, const std::wstring& extension, const Edges& edges,
                                const QualityProfile& profile, std::uint64_t started, DecodeResult& result)
        {
            std::size_t size = 0;
            const std::uint8_t* data = source.All(size);
            if (!data || size == 0) return false;
            Image decoded;
            std::uint32_t width = 0, height = 0;
            if (!providers::Decode(kind, data, size, extension, edges.decode, decoded, width, height)) return false;
            // JPEG 2000 previews stop at the nearest wavelet resolution level, which can exceed the bound.
            std::uint32_t targetWidth = 0, targetHeight = 0;
            FitWithin(decoded.width, decoded.height, edges.decode, targetWidth, targetHeight);
            if (targetWidth != decoded.width || targetHeight != decoded.height)
            {
                IWICImagingFactory* factory = CreateFactory();
                const bool resized = ResampleImage(factory, decoded, targetWidth, targetHeight, profile.interpolation);
                if (factory) factory->Release();
                if (!resized) return false;
            }
            result.image = std::move(decoded);
            result.ok = result.image.Valid();
            result.decoder = kind == providers::Kind::Bundled ? "glidecodecs" : "glidemanaged";
            result.sourceWidth = width;
            result.sourceHeight = height;
            result.decodeMicros = NowMicros() - started;
            result.bytesRead = source.BytesRead();
            return result.ok;
        }

        bool LooksLikeSvg(const std::uint8_t* head, std::size_t size)
        {
            // Skip a UTF-8 BOM and leading whitespace before the signature check.
            std::size_t offset = 0;
            if (size >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) offset = 3;
            while (offset < size && (head[offset] == ' ' || head[offset] == '\t' || head[offset] == '\r' || head[offset] == '\n')) ++offset;
            return HasPrefix(head + offset, size - offset, "<?xml", 5) || HasPrefix(head + offset, size - offset, "<svg", 4);
        }

        DecodeResult Decode(Source& source, const wchar_t* extension, const DecodeOptions& options)
        {
            DecodeResult result;
            if (source.Size() == 0 || source.Size() > MaxSourceBytes) return result;

            const std::wstring extensionValue = NormalizeExtension(extension);
            const QualityProfile profile = ProfileFor(options.quality);
            const Edges edges = ResolveEdges(options, profile);
            const std::uint64_t started = NowMicros();

            std::size_t headSize = 0;
            const std::uint8_t* head = source.Head(64, headSize);
            if (!head) headSize = 0;

            // 1. Vector documents render directly near the requested size.
            if (IsVectorExtension(extensionValue.c_str()) || (head && LooksLikeSvg(head, headSize)))
            {
                std::size_t size = 0;
                const std::uint8_t* data = source.All(size);
                // SVGZ: inflated through glidemanaged.dll (Windows has no public inflate API), capped at 64 MiB.
                std::vector<std::uint8_t> inflated;
                if (data && size >= 2 && data[0] == 0x1F && data[1] == 0x8B &&
                    providers::Gunzip(data, size, 64u << 20, inflated) && !inflated.empty())
                {
                    data = inflated.data();
                    size = inflated.size();
                }
                if (data && size > 0 && RenderSvg(data, size, std::min(edges.output, edges.decode), result.image))
                {
                    result.image.premultiplied = true;
                    result.ok = true;
                    result.decoder = "svg";
                    result.vector = true;
                    result.decodeMicros = NowMicros() - started;
                    result.bytesRead = source.BytesRead();
                    return result;
                }
            }

            // 2. WebP through the vendored libwebp decoder. Windows ships no in-box WebP WIC codec
            //    (it arrives only with the optional "Webp Image Extensions" Store package), so Glide
            //    owns WebP itself. Tried ahead of WIC so a missing or stale platform codec can never
            //    regress .webp thumbnails.
            if (head && LooksLikeWebp(head, headSize, extensionValue))
            {
                std::size_t size = 0;
                const std::uint8_t* data = source.All(size);
                Image decoded;
                std::uint32_t width = 0, height = 0;
                if (data && DecodeWebp(data, size, edges.decode, profile, decoded, width, height) && decoded.Valid())
                {
                    result.image = std::move(decoded);
                    result.ok = true;
                    result.decoder = "webp";
                    result.sourceWidth = width;
                    result.sourceHeight = height;
                    result.decodeMicros = NowMicros() - started;
                    result.bytesRead = source.BytesRead();
                    return result;
                }
            }

            // 3. Glide's codec libraries, ahead of WIC: a clean Windows has no AVIF/HEIF/JPEG XL/JPEG 2000
            //    WIC codec (the in-box "Photo Thumbnail Provider" then fails and Explorer shows a blank page),
            //    and the WIC TIFF decoder would happily show a TIFF-based RAW file's tiny IFD0 strip. PSD-family
            //    files keep the native compact decoder first (step 6 falls back to the managed library).
            if (!extensionValue.empty())
            {
                const bool bundled = providers::IsCandidate(providers::Kind::Bundled, extensionValue);
                const bool managed = !bundled && providers::IsCandidate(providers::Kind::Managed, extensionValue) &&
                                     !IsCompactRasterExtension(extensionValue.c_str());
                if ((bundled || managed) &&
                    DecodeWithProvider(bundled ? providers::Kind::Bundled : providers::Kind::Managed,
                                       source, extensionValue, edges, profile, started, result))
                    return result;
            }

            IWICImagingFactory* factory = CreateFactory();

            // 4. Windows Imaging Component (covers JPEG/PNG/BMP/GIF/TIFF/ICO/DDS/JPEG-XR and any
            //    installed HEIF/AVIF/JXL/RAW codec), decoded from the stream on demand.
            if (factory)
            {
                IStream* stream = source.WicStream(factory);
                DecodeResult attempt;
                const bool ok = stream && DecodeWithWic(factory, stream, edges, profile, options.preferEmbedded, attempt, &source);
                if (stream) stream->Release();
                if (ok)
                {
                    attempt.ok = true;
                    attempt.decodeMicros = NowMicros() - started;
                    attempt.bytesRead = source.BytesRead();
                    factory->Release();
                    return attempt;
                }
            }

            // 5. Compact native decoders for the simple formats WIC does not cover.
            if (IsCompactRasterExtension(extensionValue.c_str()) || extensionValue.empty())
            {
                std::size_t size = 0;
                const std::uint8_t* data = source.All(size);
                Image decoded;
                if (data && DecodeCompact(data, size, extensionValue, decoded) && decoded.Valid())
                {
                    result.sourceWidth = decoded.width;
                    result.sourceHeight = decoded.height;
                    const std::uint64_t resizeStarted = NowMicros();
                    std::uint32_t targetWidth = 0, targetHeight = 0;
                    FitWithin(decoded.width, decoded.height, edges.decode, targetWidth, targetHeight);
                    ResampleImage(factory, decoded, targetWidth, targetHeight, profile.interpolation);
                    result.resizeMicros = NowMicros() - resizeStarted;
                    result.image = std::move(decoded);
                    result.ok = result.image.Valid();
                    result.decoder = "compact";
                    result.decodeMicros = NowMicros() - started;
                }
            }

            if (factory) factory->Release();

            // 6. PSD/PSB/PDD the compact decoder could not read (ZIP-compressed image data).
            if (!result.ok && IsCompactRasterExtension(extensionValue.c_str()) &&
                providers::IsCandidate(providers::Kind::Managed, extensionValue))
            {
                DecodeResult managed;
                if (DecodeWithProvider(providers::Kind::Managed, source, extensionValue, edges, profile, started, managed))
                    return managed;
            }
            result.bytesRead = source.BytesRead();
            return result;
        }
    } // namespace

    namespace
    {
        // Faults the host-decode boundary turns into a failed decode (same list as CodecProviders.cpp).
        int HostDecodeSehFilter(DWORD code)
        {
            switch (code)
            {
            case EXCEPTION_ACCESS_VIOLATION:
            case EXCEPTION_ARRAY_BOUNDS_EXCEEDED:
            case EXCEPTION_DATATYPE_MISALIGNMENT:
            case EXCEPTION_IN_PAGE_ERROR:
            case EXCEPTION_INT_DIVIDE_BY_ZERO:
            case EXCEPTION_INT_OVERFLOW:
            case EXCEPTION_ILLEGAL_INSTRUCTION:
            case EXCEPTION_PRIV_INSTRUCTION:
            case 0xE06D7363: // C++ exception (the body catches these itself; belt and braces)
                return EXCEPTION_EXECUTE_HANDLER;
            default:
                return EXCEPTION_CONTINUE_SEARCH;
            }
        }

        int DecodeEncodedForHostBody(const std::uint8_t* data, std::size_t size, std::uint32_t maxLongestSide,
                                     int probeOnly, HostImage* out);
    } // namespace

    // Called from managed (NativeAOT) code in glidemanaged.dll: a fault must not unwind through its frames
    // (the runtime would FailFast the thumbnail host), so it ends here as a failed decode. No C++ objects
    // with destructors in this function, as __try requires.
    int __cdecl DecodeEncodedForHost(const std::uint8_t* data, std::size_t size, std::uint32_t maxLongestSide,
                                     int probeOnly, HostImage* out)
    {
        if (!out) return 0;
        // glidemanaged.dll may call back from one of its worker threads; make sure COM is usable there.
        const HRESULT initialized = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        int status = 0;
        __try
        {
            status = DecodeEncodedForHostBody(data, size, maxLongestSide, probeOnly, out);
        }
        __except (HostDecodeSehFilter(GetExceptionCode()))
        {
            // Pixels may be half written or the heap damaged: leak the buffer rather than free it.
            out->width = out->height = out->orientation = out->reserved = 0;
            out->data = nullptr;
            out->size = 0;
            status = 0;
        }
        if (SUCCEEDED(initialized)) CoUninitialize();
        return status;
    }

    namespace
    {
    int DecodeEncodedForHostBody(const std::uint8_t* data, std::size_t size, std::uint32_t maxLongestSide,
                                 int probeOnly, HostImage* out)
    {
        *out = HostImage{};
        if (!data || size == 0 || size > MaxSourceBytes || size > std::numeric_limits<DWORD>::max()) return 0;
        int status = 0;
        try
        {
            IWICImagingFactory* factory = CreateFactory();
            if (factory)
            {
                {
                    Com<IWICStream> stream;
                    Com<IWICBitmapDecoder> decoder;
                    Com<IWICBitmapFrameDecode> frame;
                    UINT width = 0, height = 0;
                    if (SUCCEEDED(factory->CreateStream(stream.put())) && stream &&
                        SUCCEEDED(stream->InitializeFromMemory(const_cast<BYTE*>(data), static_cast<DWORD>(size))) &&
                        SUCCEEDED(factory->CreateDecoderFromStream(stream.p, nullptr, WICDecodeMetadataCacheOnDemand, decoder.put())) && decoder &&
                        SUCCEEDED(decoder->GetFrame(0, frame.put())) && frame &&
                        SUCCEEDED(frame->GetSize(&width, &height)) &&
                        width > 0 && height > 0 && width <= MaxDimension && height <= MaxDimension &&
                        static_cast<std::uint64_t>(width) * height <= MaxPixels)
                    {
                        const std::uint16_t orientation = ReadOrientation(frame.p);
                        std::uint32_t targetWidth = width, targetHeight = height;
                        if (maxLongestSide > 0) FitWithin(width, height, maxLongestSide, targetWidth, targetHeight);
                        if (probeOnly)
                        {
                            out->width = width;
                            out->height = height;
                            out->orientation = orientation;
                            status = 1;
                        }
                        else
                        {
                            Image image;
                            bool reduced = false;
                            if (DecodeFrameReduced(factory, frame.p, width, height, targetWidth, targetHeight,
                                                   WICBitmapInterpolationModeFant, image, reduced) && image.Valid())
                            {
                                const std::size_t bytes = image.pixels.size();
                                auto* pixels = static_cast<std::uint8_t*>(std::malloc(bytes));
                                if (pixels)
                                {
                                    // Premultiplied (WIC pipeline) -> straight, as the managed decoders expect.
                                    for (std::size_t i = 0; i < bytes; i += 4)
                                    {
                                        const unsigned alpha = image.pixels[i + 3];
                                        for (int c = 0; c < 3; ++c)
                                        {
                                            const unsigned value = image.pixels[i + c];
                                            pixels[i + c] = alpha == 255 ? static_cast<std::uint8_t>(value)
                                                          : alpha == 0 ? 0
                                                          : static_cast<std::uint8_t>(std::min(255u, (value * 255 + alpha / 2) / alpha));
                                        }
                                        pixels[i + 3] = static_cast<std::uint8_t>(alpha);
                                    }
                                    out->width = image.width;
                                    out->height = image.height;
                                    out->orientation = orientation;
                                    out->data = pixels;
                                    out->size = bytes;
                                    status = 1;
                                }
                            }
                        }
                    }
                }
                factory->Release();
            }
        }
        catch (...)
        {
            if (out->data) std::free(out->data);
            *out = HostImage{};
            status = 0;
        }
        return status;
    }
    } // namespace

    void __cdecl FreeEncodedForHost(void* data)
    {
        std::free(data);
    }

    bool IsCompactRasterExtension(const wchar_t* extension)
    {
        const std::wstring value = NormalizeExtension(extension);
        return value == L".tga" || value == L".targa" || value == L".icb" || value == L".vda" || value == L".vst" ||
               value == L".pcx" || value == L".pnm" || value == L".ppm" || value == L".pgm" || value == L".pbm" ||
               value == L".pam" || value == L".qoi" || value == L".hdr" || value == L".rgbe" || value == L".wbmp" ||
               value == L".xbm" || value == L".xpm" || value == L".sgi" || value == L".rgb" || value == L".rgba" ||
               value == L".bw" || value == L".psd" || value == L".psb" || value == L".pdd";
    }

    bool IsVectorExtension(const wchar_t* extension)
    {
        const std::wstring value = NormalizeExtension(extension);
        return value == L".svg" || value == L".svgz";
    }

    DecodeResult DecodeForThumbnail(const std::uint8_t* data, std::size_t size, const wchar_t* extension,
                                    const DecodeOptions& options)
    {
        if (!data || size == 0 || size > MaxSourceBytes) return {};
        Source source(data, size);
        return Decode(source, extension, options);
    }

    DecodeResult DecodeStreamForThumbnail(IStream* stream, const wchar_t* extension, const DecodeOptions& options)
    {
        if (!stream) return {};
        Source source(stream);
        return Decode(source, extension, options);
    }

    Image ComposeThumbnail(const Image& source, std::uint32_t edge, int quality)
    {
        Image composed;
        if (!source.Valid() || edge == 0) return composed;
        // Defence in depth: the provider clamps the host's request too; never compose a canvas beyond
        // MaxThumbnailEdge (an unclamped edge of e.g. 60000 asked for gigabytes inside Explorer's host).
        edge = ClampRequestedEdge(edge);
        std::uint32_t targetWidth = 0, targetHeight = 0;
        FitExactly(source.width, source.height, edge, targetWidth, targetHeight);

        composed = source;
        if (targetWidth != source.width || targetHeight != source.height)
        {
            IWICImagingFactory* factory = CreateFactory();
            const bool ok = ResampleImage(factory, composed, targetWidth, targetHeight, ProfileFor(quality).interpolation);
            if (factory) factory->Release();
            if (!ok) return {};
        }

        // Keep transparency: the provider returns WTSAT_ARGB, which Explorer expects as premultiplied
        // BGRA and blends itself (like its own PNG thumbnails). Never flatten onto a background.
        Premultiply(composed);
        // Premultiplied invariant: colour never exceeds alpha (guards rounding in resamplers).
        for (std::size_t i = 0; i < composed.pixels.size(); i += 4)
        {
            const std::uint8_t alpha = composed.pixels[i + 3];
            if (alpha == 255) continue;
            for (int c = 0; c < 3; ++c)
                if (composed.pixels[i + c] > alpha) composed.pixels[i + c] = alpha;
        }
        return composed;
    }
}
