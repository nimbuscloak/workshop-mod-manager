using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace WorkshopModManager;

public sealed record CoverFile(string Path, long Size, DateTime Modified, string? Fingerprint = null);

public partial class ModCover : UserControl
{
    public static readonly DependencyProperty PackageProperty = DependencyProperty.Register(
        nameof(Package), typeof(CoverFile), typeof(ModCover),
        new PropertyMetadata(null, (element, _) => ((ModCover)element).LoadCover()));

    public CoverFile? Package
    {
        get => (CoverFile?)GetValue(PackageProperty);
        set => SetValue(PackageProperty, value);
    }

    public static readonly DependencyProperty CropProperty = DependencyProperty.Register(nameof(Crop),typeof(bool),typeof(ModCover),
        new PropertyMetadata(false,(target,args) => { var v=(ModCover)target;v.Artwork.Stretch=(bool)args.NewValue? System.Windows.Media.Stretch.UniformToFill : System.Windows.Media.Stretch.Uniform; }));
    public bool Crop { get => (bool)GetValue(CropProperty); set => SetValue(CropProperty,value); }
    public int DecodeSize { get; set; } = 144;
    private CancellationTokenSource? loading;

    public ModCover()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadCover();
        Unloaded += (_, _) => loading?.Cancel();
    }

    // 虚拟化列表滚动时会复用这一行。取消上一张图，避免把过期图片画到另一个 Mod 上。
    private async void LoadCover()
    {
        loading?.Cancel();
        Artwork.Source = null;
        Placeholder.Visibility = Visibility.Visible;
        if (!IsLoaded || Package is not { } file)
            return;
        using var request = new CancellationTokenSource();
        loading = request;
        try
        {
            var cover = await CoverImages.Load(file, DecodeSize, request.Token);
            if (cover != null && !request.IsCancellationRequested)
            {
                Artwork.Source = cover;
                Placeholder.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(loading, request))
                loading = null;
        }
    }
}

internal static class CoverImages
{
    private static readonly SemaphoreSlim Decoders = Installer.PackageIoLane;
    private static readonly Dictionary<CoverFile, BitmapSource?> Thumbnails = new();
    private static readonly Queue<CoverFile> CacheOrder = new();

    public static async Task<BitmapSource?> Load(CoverFile file, int size, CancellationToken cancel)
    {
        var thumbnail = size <= 144;
        if (thumbnail)
            lock (Thumbnails)
                if (Thumbnails.TryGetValue(file, out var prior)) return prior;
        await Decoders.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (thumbnail)
                lock (Thumbnails)
                    if (Thumbnails.TryGetValue(file, out var cached))
                        return cached;
            var bitmap = await Task.Run(() => Decode(file.Path, size), cancel).ConfigureAwait(false);
            if (thumbnail)
                lock (Thumbnails)
                    if (Thumbnails.TryAdd(file, bitmap))
                    {
                        CacheOrder.Enqueue(file);
                        if (CacheOrder.Count > 96)
                            Thumbnails.Remove(CacheOrder.Dequeue());
                    }
            return bitmap;
        }
        finally { Decoders.Release(); }
    }

    private static BitmapSource? Decode(string path, int size)
    {
        try
        {
            var bytes = ModPackage.ReadCover(path);
            if (bytes == null)
                return null;
            using var header = new MemoryStream(bytes, writable: false);
            var frame = BitmapDecoder.Create(header, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if ((long)frame.PixelWidth * frame.PixelHeight > 32_000_000)
                return null;
            using var input = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = input;
            if (frame.PixelWidth >= frame.PixelHeight)
                bitmap.DecodePixelWidth = Math.Min(size, frame.PixelWidth);
            else
                bitmap.DecodePixelHeight = Math.Min(size, frame.PixelHeight);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or ArgumentException or
            InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            return null;
        }
    }
}
