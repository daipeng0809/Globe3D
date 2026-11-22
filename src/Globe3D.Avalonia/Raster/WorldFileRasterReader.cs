// 格式规范：World File 通用约定（A/D/B/E/C/F 六行配准系数）。独立实现。
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Globe3D.Avalonia;

/// <summary>
/// 带坐标配准文件（World File）的普通图像读取器。支持 png/jpg/bmp/webp 与
/// .pgw / .jgw / .tfw / .bpw / .wld 配准文件；忽略旋转项（B/D），按轴对齐处理。
/// </summary>
internal static class WorldFileRasterReader
{
    private static readonly string[] WorldFileExtensions =
        [".pgw", ".jgw", ".jpgw", ".tfw", ".tifw", ".bpw", ".bmpw", ".webpw", ".wld"];

    public static GeoRaster Read(string imagePath, GeoRasterLoadOptions options)
    {
        if (options.SourceCoordinateSystem is CoordinateSystem.Gcj02 or CoordinateSystem.Bd09)
        {
            throw new NotSupportedException(
                "World File 图像暂不支持 GCJ-02 / BD-09 纠偏；请先转换为 WGS84，或改用 GeoTIFF");
        }

        var worldPath = FindWorldFile(imagePath)
                        ?? throw new InvalidDataException(
                            "找不到图像对应的坐标配准文件（.pgw / .jgw / .tfw / .wld）");

        var values = ReadWorldFile(worldPath);
        var (width, height, rgba, scaleX, scaleY) = DecodeImage(imagePath, options.MaxSize);

        // World File：A(x 像素宽)、D(行旋转)、B(列旋转)、E(y 像素高，通常为负)、C/F 为左上角像素中心坐标。
        // 降采样后一个输出像素覆盖 scaleX/scaleY 个源像素，像素跨度同步放大
        var pixelWidth = values[0] * scaleX;
        var pixelHeight = values[3] * scaleY;
        if (pixelWidth == 0d || pixelHeight == 0d)
            throw new InvalidDataException("坐标配准文件的像素大小无效");

        var originX = values[4] - pixelWidth * 0.5d;
        var originY = values[5] - pixelHeight * 0.5d;

        var system = options.SourceCoordinateSystem == CoordinateSystem.WebMercator
            ? CoordinateSystem.WebMercator
            : CoordinateSystem.Wgs84;

        return new GeoRaster(width, height, rgba,
            new GeoRasterTransform(originX, originY, pixelWidth, pixelHeight, system));
    }

    private static string? FindWorldFile(string imagePath)
    {
        var directory = Path.GetDirectoryName(imagePath);
        var name = Path.GetFileNameWithoutExtension(imagePath);
        if (directory == null)
            return null;

        // 先按图像扩展名对应（photo.png → photo.pgw），再尝试通用 .wld
        foreach (var extension in WorldFileExtensions)
        {
            var candidate = Path.Combine(directory, name + extension);
            if (File.Exists(candidate))
                return candidate;
        }

        // 大小写不敏感匹配（部分地区导出的扩展名全大写）
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, name + ".*"))
            {
                var extension = Path.GetExtension(file);
                if (WorldFileExtensions.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase)))
                    return file;
            }
        }
        catch
        {
            // 目录不可读
        }

        return null;
    }

    private static double[] ReadWorldFile(string path)
    {
        var lines = File.ReadAllLines(path);
        var values = new List<double>(6);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (double.TryParse(line.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                values.Add(value);
            if (values.Count == 6)
                break;
        }

        if (values.Count < 6)
            throw new InvalidDataException("坐标配准文件格式无效（需要 6 行数值）");
        return values.ToArray();
    }

    private static (int Width, int Height, byte[] Rgba, double ScaleX, double ScaleY) DecodeImage(
        string path, int maxSize)
    {
        using var stream = File.OpenRead(path);
        using var bitmap = new Bitmap(stream);
        var size = bitmap.PixelSize;
        if (size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException("图像尺寸无效");

        var stride = size.Width * 4;
        var fullBytes = (long)stride * size.Height;
        const long maxDecodeBytes = 1_500_000_000L;
        if (fullBytes > maxDecodeBytes)
        {
            throw new InvalidDataException(
                $"图像尺寸过大（{size.Width}×{size.Height}），请先缩小图像后再加载");
        }

        var pixels = new byte[fullBytes];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), handle.AddrOfPinnedObject(),
                pixels.Length, stride);
        }
        finally
        {
            handle.Free();
        }

        // 统一为 RGBA 通道顺序（GeoRaster 约定）
        var format = bitmap.Format;
        if (format is null || format == PixelFormat.Bgra8888)
        {
            for (var i = 0; i + 3 < pixels.Length; i += 4)
                (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }

        // 超过 MaxSize 时按步长降采样，输出像素跨度同步放大
        if (maxSize <= 0 || (size.Width <= maxSize && size.Height <= maxSize))
            return (size.Width, size.Height, pixels, 1d, 1d);

        var scale = Math.Max((double)size.Width / maxSize, (double)size.Height / maxSize);
        var outWidth = Math.Max(1, (int)Math.Round(size.Width / scale));
        var outHeight = Math.Max(1, (int)Math.Round(size.Height / scale));
        var scaleX = (double)size.Width / outWidth;
        var scaleY = (double)size.Height / outHeight;
        var output = new byte[outWidth * outHeight * 4];
        for (var y = 0; y < outHeight; y++)
        {
            var sourceY = Math.Min(size.Height - 1, (int)(y * scaleY));
            for (var x = 0; x < outWidth; x++)
            {
                var sourceX = Math.Min(size.Width - 1, (int)(x * scaleX));
                Buffer.BlockCopy(pixels, (sourceY * size.Width + sourceX) * 4,
                    output, (y * outWidth + x) * 4, 4);
            }
        }

        return (outWidth, outHeight, output, scaleX, scaleY);
    }
}
