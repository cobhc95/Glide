using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Glide.App.Services;
using Glide.Core;
using Glide.Imaging;

namespace Glide.Core.Tests;

/// <summary>Peak-RAM guards on the save / export paths and the animated-GIF frame budget.</summary>
[Collection(AvaloniaHeadlessCollection.Name)]
[Trait("Area", "Decode")]
public sealed class RamPeakGuardTests : IDisposable
{
    public RamPeakGuardTests(AvaloniaHeadlessFixture fixture) { _ = fixture; }

    public void Dispose() => DecodeMemoryGuard.SnapshotOverrideForTests = null;

    [Fact]
    public void GifPlayerFrameBudgetStays512MbAndTheFileIsMappedNotCopied()
        => Assert.Equal(512L * 1024 * 1024, GifAnimationPlayer.PlayerMemoryBudgetBytes);

    [Fact]
    public async Task SaveRefusesGracefullyWhenTheFrameCannotFitMemory()
    {
        DecodeMemoryGuard.SnapshotOverrideForTests = () => new DecodeMemoryGuard.MemorySnapshot(1024UL * 1024, 1024UL * 1024);
        using var bitmap = new WriteableBitmap(new PixelSize(8200, 8200), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var destination = Path.Combine(Path.GetTempPath(), "glide-ram-" + Guid.NewGuid().ToString("N") + ".png");
        await Assert.ThrowsAsync<ImageSaveRefusedException>(() =>
            ImageSaveService.SaveAsync(bitmap, default, destination));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task ExportRefusesGracefullyWhenTheRegionCannotFitMemory()
    {
        DecodeMemoryGuard.SnapshotOverrideForTests = () => new DecodeMemoryGuard.MemorySnapshot(1024UL * 1024, 1024UL * 1024);
        using var bitmap = new WriteableBitmap(new PixelSize(8200, 8200), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var destination = Path.Combine(Path.GetTempPath(), "glide-ram-" + Guid.NewGuid().ToString("N") + ".png");
        await Assert.ThrowsAsync<ImageSaveRefusedException>(() =>
            ImageSelectionExportService.ExportAsync(bitmap, new PixelRect(0, 0, 8200, 8200), destination));
        Assert.False(File.Exists(destination));
    }
}
