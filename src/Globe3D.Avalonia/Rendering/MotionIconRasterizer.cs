using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Globe3D.Avalonia;

/// <summary>已栅格化的运动图标：RGBA8888（非预乘 alpha），行 0 为图像顶部。</summary>
internal sealed class MotionIconBitmap
{
    public required byte[] Pixels { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
}

/// <summary>
/// 把任意 <see cref="IImage"/>（位图或内置 SVG）栅格化为 GL 纹理可用的 RGBA 缓冲。
/// 只在图标首次出现或尺寸变化时执行，结果按（图像, 尺寸）缓存；调用方需在 UI 线程使用。
/// </summary>
internal static class MotionIconRasterizer
{
    private const int MaxCacheEntries = 512;
    private const int MaxPixelSize = 128;

    private static readonly Dictionary<(IImage Image, int Size), MotionIconBitmap> Cache = new();
    private static readonly Queue<(IImage Image, int Size)> CacheOrder = new();
    private static MotionIconBitmap? _fallback;

    /// <summary>获取图标位图；没有图标或栅格化失败时返回内置三角占位图。</summary>
    public static MotionIconBitmap Resolve(IImage? image, int pixelSize)
    {
        pixelSize = Math.Clamp(pixelSize, 16, MaxPixelSize);
        if (image == null)
            return Fallback;

        var key = (image, pixelSize);
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        var bitmap = Rasterize(image, pixelSize);
        if (bitmap == null)
            return Fallback;

        // FIFO 淘汰最旧图标，避免图标种类多时整表清空造成每帧重复栅格化
        if (Cache.Count >= MaxCacheEntries && CacheOrder.Count > 0)
            Cache.Remove(CacheOrder.Dequeue());

        Cache[key] = bitmap;
        CacheOrder.Enqueue(key);
        return bitmap;
    }

    private static MotionIconBitmap? Rasterize(IImage image, int pixelSize)
    {
        try
        {
            var source = image.Size;
            if (source.Width <= 0d || source.Height <= 0d)
                return null;

            var scale = pixelSize / Math.Max(source.Width, source.Height);
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));

            using var target = new RenderTargetBitmap(new PixelSize(width, height));
            using (var context = target.CreateDrawingContext())
            {
                context.DrawImage(image, new Rect(source), new Rect(0d, 0d, width, height));
            }

            // 用 PNG 中转一次，复用现有的解码/通道转换（兼容 SVG 等非位图 IImage）
            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            var pixels = TileImageCodec.DecodeToRgba(stream.ToArray(), out var decodedWidth,
                out var decodedHeight);
            if (pixels == null)
                return null;

            return new MotionIconBitmap
            {
                Pixels = pixels,
                Width = decodedWidth,
                Height = decodedHeight
            };
        }
        catch
        {
            return null;
        }
    }

    private static MotionIconBitmap Fallback => _fallback ??= CreateFallback();

    private static MotionIconBitmap CreateFallback()
    {
        const int size = 32;
        try
        {
            using var target = new RenderTargetBitmap(new PixelSize(size, size));
            using (var context = target.CreateDrawingContext())
            {
                var geometry = new StreamGeometry();
                using (var ctx = geometry.Open())
                {
                    ctx.BeginFigure(new Point(size * 0.5d, 2d), true);
                    ctx.LineTo(new Point(size - 2d, size - 2d));
                    ctx.LineTo(new Point(2d, size - 2d));
                    ctx.EndFigure(true);
                }

                context.DrawGeometry(Brushes.OrangeRed, new Pen(Brushes.White, 1.5d), geometry);
            }

            using var stream = new MemoryStream();
            target.Save(stream, PngBitmapEncoderOptions.Default);
            var pixels = TileImageCodec.DecodeToRgba(stream.ToArray(), out var width, out var height);
            if (pixels != null)
                return new MotionIconBitmap { Pixels = pixels, Width = width, Height = height };
        }
        catch
        {
            // 回退到全透明位图，至少不会让渲染失败
        }

        return new MotionIconBitmap
        {
            Pixels = new byte[size * size * 4],
            Width = size,
            Height = size
        };
    }
}
