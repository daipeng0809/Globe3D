// 格式规范：Esri ASCII Grid 栅格格式说明。独立实现，未使用第三方解析库。
using System.Globalization;
using System.Text;

namespace Globe3D.Avalonia;

/// <summary>
/// ESRI ASCII Grid（.asc）读取器：解析头部地理参考与 NODATA，按色带拉伸为 RGBA 栅格。
/// 支持 xllcorner/yyllcorner 与 xllcenter/yllcenter 两种写法，超大网格按 MaxSize 抽样。
/// </summary>
internal static class AsciiGridReader
{
    public static GeoRaster Read(string path, GeoRasterLoadOptions options, Encoding? encoding)
    {
        if (options.SourceCoordinateSystem is CoordinateSystem.Gcj02 or CoordinateSystem.Bd09)
        {
            throw new NotSupportedException(
                "ASCII Grid 暂不支持 GCJ-02 / BD-09 纠偏；请先转换为 WGS84，或改用 GeoTIFF");
        }

        using var stream = File.OpenRead(path);
        using var reader = new StreamReader(stream, encoding ?? Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var columns = 0;
        var rows = 0;
        var cellSize = double.NaN;
        double? xllCorner = null;
        double? yllCorner = null;
        double? xllCenter = null;
        double? yllCenter = null;
        double? noData = null;

        string? firstDataLine = null;
        while (true)
        {
            var line = reader.ReadLine();
            if (line == null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var tokens = line.Split((char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (tokens.Length == 0)
                continue;

            var key = tokens[0].ToLowerInvariant();
            if (key is "ncols" or "nrows" or "xllcorner" or "yllcorner" or "xllcenter" or "yllcenter"
                or "cellsize" or "dx" or "dy" or "nodata_value")
            {
                if (tokens.Length < 2 || !TryParse(tokens[1], out var value))
                    continue;

                switch (key)
                {
                    case "ncols":
                        columns = (int)value;
                        break;
                    case "nrows":
                        rows = (int)value;
                        break;
                    case "xllcorner":
                        xllCorner = value;
                        break;
                    case "yllcorner":
                        yllCorner = value;
                        break;
                    case "xllcenter":
                        xllCenter = value;
                        break;
                    case "yllcenter":
                        yllCenter = value;
                        break;
                    case "cellsize":
                        cellSize = value;
                        break;
                    case "dx" when double.IsNaN(cellSize):
                        cellSize = value;
                        break;
                    case "nodata_value":
                        noData = value;
                        break;
                }

                continue;
            }

            // 第一个非头部行就是数据起始
            firstDataLine = line;
            break;
        }

        if (columns <= 0 || rows <= 0)
            throw new InvalidDataException("ASCII Grid 缺少 ncols / nrows");
        if (double.IsNaN(cellSize) || cellSize <= 0d)
            throw new InvalidDataException("ASCII Grid 缺少有效的 cellsize");

        var originX = xllCorner ?? (xllCenter.HasValue ? xllCenter.Value - cellSize * 0.5d : double.NaN);
        var originY = yllCorner ?? (yllCenter.HasValue ? yllCenter.Value - cellSize * 0.5d : double.NaN);
        if (double.IsNaN(originX) || double.IsNaN(originY))
            throw new InvalidDataException("ASCII Grid 缺少左下角坐标（xllcorner / yllcorner）");

        var maxSize = Math.Max(0, options.MaxSize);
        var stepX = 1;
        var stepY = 1;
        if (maxSize > 0)
        {
            stepX = Math.Max(1, (int)Math.Ceiling((double)columns / maxSize));
            stepY = Math.Max(1, (int)Math.Ceiling((double)rows / maxSize));
        }

        var outWidth = (columns + stepX - 1) / stepX;
        var outHeight = (rows + stepY - 1) / stepY;
        var requiredBytes = (long)outWidth * outHeight * 4;
        if (requiredBytes > 512L * 1024 * 1024)
        {
            throw new InvalidDataException(
                $"ASCII Grid 输出尺寸过大（{outWidth}×{outHeight}），请设置 GeoRasterLoadOptions.MaxSize");
        }

        var values = new float[outWidth * outHeight];
        Array.Fill(values, float.NaN);

        var rowIndex = 0;
        var line2 = firstDataLine;
        while (rowIndex < rows)
        {
            if (line2 == null)
                line2 = reader.ReadLine();
            if (line2 == null)
                break;

            // 空行不占用行号
            if (string.IsNullOrWhiteSpace(line2))
            {
                line2 = null;
                continue;
            }

            if (rowIndex % stepY == 0)
            {
                var outRow = rowIndex / stepY;
                var tokens = line2.Split((char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (var column = 0; column < tokens.Length && column < columns; column += stepX)
                {
                    if (!TryParse(tokens[column], out var value))
                        continue;
                    var outColumn = column / stepX;
                    values[outRow * outWidth + outColumn] = (float)value;
                }
            }

            rowIndex++;
            line2 = null;
        }

        var pixels = new byte[outWidth * outHeight * 4];
        RasterColorizer.Colorize(values, pixels, noData, options.ColorRamp, options.Stretch,
            invert: false, maxValue: 255d);

        var system = options.SourceCoordinateSystem == CoordinateSystem.WebMercator
            ? CoordinateSystem.WebMercator
            : CoordinateSystem.Wgs84;

        // ASC 数据第一行是最北行，因此 PixelHeight 为负
        var transform = new GeoRasterTransform(originX, originY + rows * cellSize,
            cellSize * stepX, -cellSize * stepY, system);
        return new GeoRaster(outWidth, outHeight, pixels, transform);
    }

    private static bool TryParse(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
}
