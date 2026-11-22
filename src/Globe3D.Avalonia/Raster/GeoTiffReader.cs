// 格式规范：TIFF Revision 6.0 (Adobe)；GeoTIFF 1.1 (OGC 19-008r4)；
// 压缩算法依据 TIFF 6.0 描述与 DEFLATE (RFC 1951)。独立实现，未使用 libtiff/libgeotiff。
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Globe3D.Avalonia;

/// <summary>
/// GeoTIFF 读取器：解析 TIFF IFD、条带/瓦片、Deflate / LZW / PackBits 压缩，
/// 读取 GeoKey 地理参考并转换为 WGS84 规则网格栅格。
/// </summary>
/// <remarks>
/// 支持 8/16 位无符号样本、RGB / 灰度 / 调色板 / CMYK；支持 PixelIsArea / PixelIsPoint、
/// ModelPixelScale + ModelTiepoint 与 ModelTransformation；坐标系支持 WGS84、Web 墨卡托、
/// WGS84 UTM 与 CGCS2000 高斯-克吕格（读取时重投影）。
/// </remarks>
internal static class GeoTiffReader
{
    private const ushort TagImageWidth = 256;
    private const ushort TagImageLength = 257;
    private const ushort TagBitsPerSample = 258;
    private const ushort TagCompression = 259;
    private const ushort TagPhotometric = 262;
    private const ushort TagStripOffsets = 273;
    private const ushort TagSamplesPerPixel = 277;
    private const ushort TagRowsPerStrip = 278;
    private const ushort TagStripByteCounts = 279;
    private const ushort TagPlanarConfig = 284;
    private const ushort TagPredictor = 317;
    private const ushort TagColorMap = 320;
    private const ushort TagTileWidth = 322;
    private const ushort TagTileLength = 323;
    private const ushort TagTileOffsets = 324;
    private const ushort TagTileByteCounts = 325;
    private const ushort TagExtraSamples = 338;
    private const ushort TagSampleFormat = 339;
    private const ushort TagPixelScale = 33550;
    private const ushort TagTiePoints = 33922;
    private const ushort TagTransformation = 34264;
    private const ushort TagGeoKeyDirectory = 34735;
    private const ushort TagNoData = 42113;

    /// <summary>单张栅格允许的最大 RGBA 输出字节数（512 MB），防止尺寸异常导致 int 溢出或 OOM。</summary>
    private const long MaxRasterBytes = 512L * 1024 * 1024;

    public static GeoRaster Read(string path, GeoRasterLoadOptions options)
    {
        using var tiff = new TiffFile(path);
        var ifd = tiff.ReadIfd(tiff.FirstIfdOffset);
        var info = ReadInfo(tiff, ifd, options);

        var (width, height, rgba) = Decode(tiff, ifd, info, options);

        if (info.Reprojection is { } reprojection)
            return Reproject(rgba, width, height, info, reprojection);

        return new GeoRaster(width, height, rgba,
            new GeoRasterTransform(info.OriginX, info.OriginY, info.PixelWidth, info.PixelHeight,
                info.System));
    }

    #region 元数据

    private sealed class TiffInfo
    {
        public int Width;
        public int Height;
        public int Samples = 1;
        public int Bits = 8;
        public int Compression = 1;
        public int Photometric = 2;
        public int RowsPerStrip;
        public int Predictor = 1;
        public int TileWidth;
        public int TileLength;
        public double? NoData;
        public double[] ColorMap = [];
        public double OriginX;
        public double OriginY;
        public double PixelWidth = 1;
        public double PixelHeight = -1;
        public CoordinateSystem System = CoordinateSystem.Wgs84;
        public RasterReprojection? Reprojection;

        public bool IsGray => Photometric is 0 or 1;
        public bool IsPalette => Photometric == 3;
        public bool IsCmyk => Photometric == 5;
    }

    /// <summary>把 WGS84 反算到源栅格像素坐标的投影包装。</summary>
    private sealed class RasterReprojection
    {
        public ShapefileProjection? Projection;
        public CoordinateSystem OffsetSystem = CoordinateSystem.Unknown;
        public CoordinateSystem RasterSystem = CoordinateSystem.Wgs84;

        public (double X, double Y) FromWgs84(double latitude, double longitude)
        {
            if (Projection != null)
                return Projection.FromWgs84(latitude, longitude);

            if (OffsetSystem is CoordinateSystem.Gcj02 or CoordinateSystem.Bd09)
            {
                var (lat, lon) = CoordinateConverter.FromWgs84(latitude, longitude, OffsetSystem);
                return RasterSystem == CoordinateSystem.WebMercator
                    ? CoordinateConverter.Wgs84ToWebMercator(lat, lon)
                    : (lon, lat);
            }

            return (longitude, latitude);
        }

        public GeoPoint ToWgs84(double x, double y)
        {
            if (Projection != null)
                return Projection.ToWgs84(x, y);

            if (OffsetSystem is CoordinateSystem.Gcj02 or CoordinateSystem.Bd09)
            {
                var point = RasterSystem == CoordinateSystem.WebMercator
                    ? CoordinateConverter.WebMercatorToWgs84(x, y)
                    : new GeoPoint(y, x);
                var wgs = CoordinateConverter.ToWgs84(point.Latitude, point.Longitude, OffsetSystem);
                return new GeoPoint(wgs.Latitude, wgs.Longitude);
            }

            return new GeoPoint(y, x);
        }
    }

    private static TiffInfo ReadInfo(TiffFile tiff, Dictionary<ushort, TiffEntry> ifd,
        GeoRasterLoadOptions options)
    {
        var info = new TiffInfo
        {
            Width = (int)tiff.GetLong(ifd, TagImageWidth, 0),
            Height = (int)tiff.GetLong(ifd, TagImageLength, 0),
            Samples = (int)tiff.GetLong(ifd, TagSamplesPerPixel, 1),
            Compression = (int)tiff.GetLong(ifd, TagCompression, 1),
            Photometric = (int)tiff.GetLong(ifd, TagPhotometric, 2),
            Predictor = (int)tiff.GetLong(ifd, TagPredictor, 1),
            TileWidth = (int)tiff.GetLong(ifd, TagTileWidth, 0),
            TileLength = (int)tiff.GetLong(ifd, TagTileLength, 0)
        };

        if (info.Width <= 0 || info.Height <= 0)
            throw new InvalidDataException("GeoTIFF 尺寸无效");

        var bits = tiff.GetNumbers(ifd, TagBitsPerSample);
        if (bits.Length > 0)
            info.Bits = (int)bits[0];
        if (info.Bits is not (8 or 16))
            throw new NotSupportedException($"暂不支持 {info.Bits} 位样本的 GeoTIFF（支持 8 / 16 位）");

        var planar = tiff.GetLong(ifd, TagPlanarConfig, 1);
        if (planar != 1)
            throw new NotSupportedException("暂不支持分平面（PlanarConfiguration=2）存储的 GeoTIFF");

        var sampleFormat = tiff.GetNumbers(ifd, TagSampleFormat);
        if (sampleFormat.Length > 0 && (int)sampleFormat[0] is not (0 or 1))
            throw new NotSupportedException("暂不支持浮点/有符号样本的 GeoTIFF");

        info.ColorMap = tiff.GetNumbers(ifd, TagColorMap);
        info.RowsPerStrip = (int)tiff.GetLong(ifd, TagRowsPerStrip, info.Height);

        var noDataText = tiff.GetAscii(ifd, TagNoData);
        if (!string.IsNullOrWhiteSpace(noDataText) &&
            double.TryParse(noDataText.Trim().Trim('\0'), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var noData))
            info.NoData = noData;

        ReadGeoreference(tiff, ifd, options, info);
        return info;
    }

    private static void ReadGeoreference(TiffFile tiff, Dictionary<ushort, TiffEntry> ifd,
        GeoRasterLoadOptions options, TiffInfo info)
    {
        var scale = tiff.GetNumbers(ifd, TagPixelScale);
        var tiePoints = tiff.GetNumbers(ifd, TagTiePoints);
        var matrix = tiff.GetNumbers(ifd, TagTransformation);
        var geoKeys = tiff.GetLongs(ifd, TagGeoKeyDirectory);

        double? GetKey(int key)
        {
            for (var i = 4; i + 3 < geoKeys.Length; i += 4)
            {
                if (geoKeys[i] == key)
                    return geoKeys[i + 3];
            }

            return null;
        }

        var rasterType = (int)(GetKey(1025) ?? 1d);
        var pixelIsPoint = rasterType == 2;

        if (matrix.Length >= 8)
        {
            // ModelTransformation 的 (i,j) 指像素坐标；PixelIsPoint 时原点是像素中心，
            // 转换为左上外角需要减去半个像素（与 ModelTiepoint 分支保持一致）
            info.OriginX = matrix[3] - (pixelIsPoint ? 0.5d * matrix[0] : 0d);
            info.OriginY = matrix[7] - (pixelIsPoint ? 0.5d * matrix[5] : 0d);
            info.PixelWidth = matrix[0];
            info.PixelHeight = matrix[5];
        }
        else if (scale.Length >= 2 && tiePoints.Length >= 6)
        {
            var pixelScaleX = scale[0];
            var pixelScaleY = scale[1];
            var tieI = tiePoints[0];
            var tieJ = tiePoints[1];
            var tieX = tiePoints[3];
            var tieY = tiePoints[4];
            var offset = pixelIsPoint ? 0.5d : 0d;
            info.OriginX = tieX - (tieI + offset) * pixelScaleX;
            info.OriginY = tieY + (tieJ + offset) * pixelScaleY;
            info.PixelWidth = pixelScaleX;
            info.PixelHeight = -pixelScaleY;
        }
        else
        {
            throw new InvalidDataException("GeoTIFF 缺少地理参考（ModelPixelScale/ModelTiepoint 或 ModelTransformation）");
        }

        var modelType = (int)(GetKey(1024) ?? 0d);
        var projectedCrs = (int)(GetKey(3072) ?? 0d);
        var geographicCrs = (int)(GetKey(2048) ?? 0d);

        // 用户显式指定的坐标系优先
        var requested = options.SourceCoordinateSystem;
        if (requested == CoordinateSystem.WebMercator)
        {
            info.System = CoordinateSystem.WebMercator;
            return;
        }

        if (requested is CoordinateSystem.Wgs84)
        {
            info.System = CoordinateSystem.Wgs84;
            return;
        }

        if (requested is CoordinateSystem.Gcj02 or CoordinateSystem.Bd09)
        {
            info.Reprojection = new RasterReprojection { OffsetSystem = requested };
            return;
        }

        if (projectedCrs is 3857 or 3785 or 900913 or 102100 or 102113)
        {
            info.System = CoordinateSystem.WebMercator;
            return;
        }

        if (modelType == 1)
        {
            if (projectedCrs == 0)
            {
                throw new NotSupportedException(
                    "GeoTIFF 声明为投影坐标系但缺少 ProjectedCSTypeGeoKey（EPSG）；" +
                    "请设置 GeoRasterLoadOptions.SourceCoordinateSystem，或先重投影为 WGS84");
            }

            if (TryCreateProjection(projectedCrs) is { } projection)
            {
                info.Reprojection = new RasterReprojection { Projection = projection };
                return;
            }

            // 兰伯特、阿尔伯斯等未实现的投影必须显式失败：静默按经纬度会把米制坐标
            // 归一化到极小范围，用户只会看到空白或一条线
            throw new NotSupportedException(
                $"GeoTIFF 使用暂不支持的投影 EPSG:{projectedCrs}；请先用 GDAL/QGIS 重投影为 WGS84，" +
                "或确认数据实际为经纬度后显式设置 GeoRasterLoadOptions.SourceCoordinateSystem");
        }

        if (modelType == 2 || geographicCrs != 0)
        {
            info.System = CoordinateSystem.Wgs84;
            return;
        }

        // 没有 GeoKey（未声明坐标系）时按经纬度容错（GDAL 导出的非标准文件常见）
        info.System = CoordinateSystem.Wgs84;
    }

    /// <summary>把 EPSG 代码转换为横轴墨卡托投影（UTM / CGCS2000 高斯-克吕格）。</summary>
    private static ShapefileProjection? TryCreateProjection(int epsg)
    {
        // WGS84 UTM 北半球（EPSG:32601-32660）：中央经线 = 带号 × 6 - 183
        if (epsg is >= 32601 and <= 32660)
            return ShapefileProjection.CreateTransverseMercator((epsg - 32600) * 6d - 183d, 0.9996d, 500000d, 0d);

        // WGS84 UTM 南半球（EPSG:32701-32760）
        if (epsg is >= 32701 and <= 32760)
            return ShapefileProjection.CreateTransverseMercator((epsg - 32700) * 6d - 183d, 0.9996d, 500000d,
                10000000d);

        // CGCS2000 3 度带（EPSG:4491-4501，带号 25-45）
        if (epsg is >= 4491 and <= 4501)
            return ShapefileProjection.CreateTransverseMercator((epsg - 4491 + 25) * 3d, 1d, 500000d, 0d,
                6378137d, 298.257222101d);

        // CGCS2000 6 度带（EPSG:4502-4512，带号 13-23）
        if (epsg is >= 4502 and <= 4512)
            return ShapefileProjection.CreateTransverseMercator((epsg - 4502 + 13) * 6d - 3d, 1d, 500000d, 0d,
                6378137d, 298.257222101d);

        return null;
    }

    #endregion

    #region 像素解码

    private static (int Width, int Height, byte[] Rgba) Decode(TiffFile tiff, Dictionary<ushort, TiffEntry> ifd,
        TiffInfo info, GeoRasterLoadOptions options)
    {
        var maxSize = Math.Max(0, options.MaxSize);
        var scaleX = 1d;
        var scaleY = 1d;
        if (maxSize > 0)
        {
            scaleX = Math.Max(1d, (double)info.Width / maxSize);
            scaleY = Math.Max(1d, (double)info.Height / maxSize);
        }

        var outWidth = Math.Max(1, (int)Math.Round(info.Width / scaleX));
        var outHeight = Math.Max(1, (int)Math.Round(info.Height / scaleY));
        var requiredBytes = (long)outWidth * outHeight * 4;
        if (requiredBytes > MaxRasterBytes)
        {
            throw new InvalidDataException(
                $"栅格输出尺寸过大（{outWidth}×{outHeight}），请设置 GeoRasterLoadOptions.MaxSize");
        }

        var target = new byte[requiredBytes];

        // 灰度 / 调色板需要先收集原始值，再统一拉伸着色
        var needsPalette = info.IsGray || info.IsPalette;
        var values = needsPalette ? new float[outWidth * outHeight] : null;
        if (values != null)
            Array.Fill(values, float.NaN);

        if (info.TileWidth > 0 && info.TileLength > 0)
            DecodeTiles(tiff, ifd, info, target, values, outWidth, outHeight, scaleX, scaleY);
        else
            DecodeStrips(tiff, ifd, info, target, values, outWidth, outHeight, scaleX, scaleY);

        if (values != null)
            Colorize(values, target, info, info.NoData, options.ColorRamp, options.Stretch);

        return (outWidth, outHeight, target);
    }

    private static void DecodeStrips(TiffFile tiff, Dictionary<ushort, TiffEntry> ifd, TiffInfo info,
        byte[] target, float[]? values, int outWidth, int outHeight, double scaleX, double scaleY)
    {
        var offsets = tiff.GetLongs(ifd, TagStripOffsets);
        var counts = tiff.GetLongs(ifd, TagStripByteCounts);
        if (offsets.Length == 0)
            throw new InvalidDataException("GeoTIFF 缺少 StripOffsets");

        var rowsPerStrip = info.RowsPerStrip > 0 ? info.RowsPerStrip : info.Height;
        var bytesPerSample = info.Bits / 8;
        var rowBytes = info.Width * info.Samples * bytesPerSample;

        for (var strip = 0; strip < offsets.Length; strip++)
        {
            var startRow = strip * rowsPerStrip;
            if (startRow >= info.Height)
                break;

            var rows = Math.Min(rowsPerStrip, info.Height - startRow);
            var expected = rows * rowBytes;
            // 少数文件缺少 StripByteCounts：按未压缩长度读取
            var count = strip < counts.Length ? (int)counts[strip] : expected;
            var raw = count > 0 ? tiff.ReadAt(offsets[strip], count) : [];
            var data = Decompress(raw, info.Compression, expected);
            if (info.Predictor == 2)
                ApplyPredictor(data, info.Width, rows, info.Samples, info.Bits, tiff.BigEndian);

            WriteBlock(data, info, target, values, outWidth, outHeight, scaleX, scaleY,
                0, startRow, info.Width, rows, info.Width, tiff.BigEndian);
        }
    }

    private static void DecodeTiles(TiffFile tiff, Dictionary<ushort, TiffEntry> ifd, TiffInfo info,
        byte[] target, float[]? values, int outWidth, int outHeight, double scaleX, double scaleY)
    {
        var offsets = tiff.GetLongs(ifd, TagTileOffsets);
        var counts = tiff.GetLongs(ifd, TagTileByteCounts);
        if (offsets.Length == 0)
            throw new InvalidDataException("GeoTIFF 缺少 TileOffsets");

        var tilesX = (info.Width + info.TileWidth - 1) / info.TileWidth;
        var bytesPerSample = info.Bits / 8;
        var tileRowBytes = info.TileWidth * info.Samples * bytesPerSample;

        for (var index = 0; index < offsets.Length; index++)
        {
            var tileX = index % tilesX;
            var tileY = index / tilesX;
            var startX = tileX * info.TileWidth;
            var startY = tileY * info.TileLength;
            if (startX >= info.Width || startY >= info.Height)
                continue;

            var count = index < counts.Length ? (int)counts[index] : 0;
            var raw = count > 0 ? tiff.ReadAt(offsets[index], count) : [];
            var expected = info.TileLength * tileRowBytes;
            var data = Decompress(raw, info.Compression, expected);
            if (info.Predictor == 2)
                ApplyPredictor(data, info.TileWidth, info.TileLength, info.Samples, info.Bits, tiff.BigEndian);

            var copyWidth = Math.Min(info.TileWidth, info.Width - startX);
            var copyRows = Math.Min(info.TileLength, info.Height - startY);
            WriteBlock(data, info, target, values, outWidth, outHeight, scaleX, scaleY,
                startX, startY, copyWidth, copyRows, info.TileWidth, tiff.BigEndian);
        }
    }

    /// <summary>把一个条带/瓦片的像素按抽样比例写入输出缓冲。</summary>
    private static void WriteBlock(byte[] data, TiffInfo info, byte[] target, float[]? values,
        int outWidth, int outHeight, double scaleX, double scaleY,
        int startX, int startY, int blockWidth, int blockRows, int rowStride, bool bigEndian)
    {
        var bytesPerSample = info.Bits / 8;
        var rowBytes = rowStride * info.Samples * bytesPerSample;
        if (rowBytes <= 0 || data.Length < rowBytes * blockRows)
            return;

        var isRgb = !info.IsGray && !info.IsPalette;
        var isCmyk = info.IsCmyk;
        var hasAlpha = info.Samples >= 4 && !isCmyk;

        for (var y = 0; y < blockRows; y++)
        {
            var sourceY = startY + y;
            var outY = Math.Min(outHeight - 1, (int)(sourceY / scaleY));
            var sourceRow = y * rowBytes;

            for (var x = 0; x < blockWidth; x++)
            {
                var sourceX = startX + x;
                if (sourceX >= info.Width)
                    break;

                var outX = Math.Min(outWidth - 1, (int)(sourceX / scaleX));
                var targetIndex = outY * outWidth + outX;

                if (!isRgb)
                {
                    var sampleIndex = sourceRow + x * info.Samples * bytesPerSample;
                    if (sampleIndex + bytesPerSample > data.Length)
                        break;

                    float value = info.Bits == 8
                        ? data[sampleIndex]
                        : ReadUInt16Ordered(data, sampleIndex, bigEndian);
                    values![targetIndex] = value;
                    continue;
                }

                var offset = sourceRow + x * info.Samples * bytesPerSample;
                if (offset + info.Samples * bytesPerSample > data.Length)
                    break;

                var targetOffset = targetIndex * 4;
                if (isCmyk)
                {
                    var c = ReadSampleByte(data, offset, info.Bits, bigEndian);
                    var m = ReadSampleByte(data, offset + bytesPerSample, info.Bits, bigEndian);
                    var yy = ReadSampleByte(data, offset + 2 * bytesPerSample, info.Bits, bigEndian);
                    var k = ReadSampleByte(data, offset + 3 * bytesPerSample, info.Bits, bigEndian);
                    target[targetOffset] = (byte)Math.Clamp(255d * (1d - c / 255d) * (1d - k / 255d), 0d, 255d);
                    target[targetOffset + 1] = (byte)Math.Clamp(255d * (1d - m / 255d) * (1d - k / 255d), 0d, 255d);
                    target[targetOffset + 2] = (byte)Math.Clamp(255d * (1d - yy / 255d) * (1d - k / 255d), 0d, 255d);
                    target[targetOffset + 3] = 255;
                    continue;
                }

                target[targetOffset] = ReadSampleByte(data, offset, info.Bits, bigEndian);
                target[targetOffset + 1] = ReadSampleByte(data, offset + info.Samples * bytesPerSample,
                    info.Bits, bigEndian);
                target[targetOffset + 2] = ReadSampleByte(data, offset + info.Samples * 2 * bytesPerSample,
                    info.Bits, bigEndian);
                target[targetOffset + 3] = hasAlpha
                    ? ReadSampleByte(data, offset + info.Samples * 3 * bytesPerSample, info.Bits, bigEndian)
                    : (byte)255;
            }
        }
    }

    private static byte ReadSampleByte(byte[] data, int offset, int bits, bool bigEndian)
    {
        if (bits == 8)
            return offset < data.Length ? data[offset] : (byte)0;
        return (byte)(ReadUInt16Ordered(data, offset, bigEndian) >> 8);
    }

    /// <summary>按指定字节序读取 UInt16；命名为 Ordered 以区别于 TiffFile 内部的实例读取方法。</summary>
    private static ushort ReadUInt16Ordered(byte[] data, int offset, bool isBigEndian)
    {
        if (offset + 1 >= data.Length)
            return 0;
        return isBigEndian
            ? (ushort)((data[offset] << 8) | data[offset + 1])
            : (ushort)((data[offset + 1] << 8) | data[offset]);
    }

    private static uint ReadUInt32Ordered(byte[] data, int offset, bool isBigEndian)
    {
        if (offset + 3 >= data.Length)
            return 0;
        return isBigEndian
            ? (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3])
            : (uint)((data[offset + 3] << 24) | (data[offset + 2] << 16) | (data[offset + 1] << 8) | data[offset]);
    }

    private static byte[] Decompress(byte[] raw, int compression, int expectedLength)
    {
        if (raw.Length == 0)
            return new byte[expectedLength];

        switch (compression)
        {
            case 1:
                return raw;

            case 5:
                return DecodeLzw(raw, expectedLength);

            case 8 or 32946:
                return Inflate(raw, expectedLength);

            case 32773:
                return DecodePackBits(raw, expectedLength);

            default:
                throw new NotSupportedException($"暂不支持压缩方式 {compression} 的 GeoTIFF（支持无压缩/Deflate/LZW/PackBits）");
        }
    }

    private static byte[] Inflate(byte[] raw, int expectedLength)
    {
        try
        {
            using var input = new MemoryStream(raw, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(Math.Max(expectedLength, raw.Length * 2));
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            // 少数文件使用无 zlib 头的 raw deflate
            using var input = new MemoryStream(raw, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(Math.Max(expectedLength, raw.Length * 2));
            deflate.CopyTo(output);
            return output.ToArray();
        }
    }

    private static byte[] DecodeLzw(byte[] input, int expectedLength)
    {
        var output = new MemoryStream(Math.Max(expectedLength, 1024));
        var dictionary = new byte[4096][];
        for (var i = 0; i < 256; i++)
            dictionary[i] = [(byte)i];

        var codeSize = 9;
        var nextCode = 258;
        byte[]? previous = null;
        var bitPosition = 0;

        int ReadCode()
        {
            var code = 0;
            for (var i = 0; i < codeSize; i++, bitPosition++)
            {
                var byteIndex = bitPosition >> 3;
                if (byteIndex >= input.Length)
                    return -1;
                var bit = (input[byteIndex] >> (7 - (bitPosition & 7))) & 1;
                code = (code << 1) | bit;
            }

            return code;
        }

        while (true)
        {
            var code = ReadCode();
            if (code < 0 || code == 257)
                break;

            if (code == 256)
            {
                codeSize = 9;
                nextCode = 258;
                previous = null;
                continue;
            }

            byte[] entry;
            if (code < nextCode && dictionary[code] != null)
            {
                entry = dictionary[code];
            }
            else if (previous != null)
            {
                entry = new byte[previous.Length + 1];
                previous.CopyTo(entry, 0);
                entry[^1] = previous[0];
            }
            else
            {
                break;
            }

            output.Write(entry, 0, entry.Length);

            if (previous != null && nextCode < 4096)
            {
                var newEntry = new byte[previous.Length + 1];
                previous.CopyTo(newEntry, 0);
                newEntry[^1] = entry[0];
                dictionary[nextCode++] = newEntry;

                // TIFF LZW 使用 early change：码表满 (1<<codeSize)-1 时提前增宽
                if (nextCode == (1 << codeSize) - 1 && codeSize < 12)
                    codeSize++;
            }

            previous = entry;
        }

        return output.ToArray();
    }

    private static byte[] DecodePackBits(byte[] input, int expectedLength)
    {
        var output = new List<byte>(Math.Max(expectedLength, 1024));
        var i = 0;
        while (i < input.Length)
        {
            var n = (sbyte)input[i++];
            if (n >= 0)
            {
                for (var j = 0; j <= n && i < input.Length; j++)
                    output.Add(input[i++]);
            }
            else if (n >= -127)
            {
                if (i >= input.Length)
                    break;
                var value = input[i++];
                for (var j = 0; j < 1 - n; j++)
                    output.Add(value);
            }
        }

        return output.ToArray();
    }

    /// <summary>水平差分预测（Predictor=2）还原。</summary>
    private static void ApplyPredictor(byte[] data, int width, int rows, int samples, int bits, bool isBigEndian)
    {
        var bytesPerSample = bits / 8;
        var rowBytes = width * samples * bytesPerSample;
        var sampleBytes = samples * bytesPerSample;

        for (var row = 0; row < rows; row++)
        {
            var rowStart = row * rowBytes;
            if (rowStart + rowBytes > data.Length)
                break;

            if (bytesPerSample == 1)
            {
                for (var i = sampleBytes; i < rowBytes; i++)
                    data[rowStart + i] = (byte)(data[rowStart + i] + data[rowStart + i - sampleBytes]);
            }
            else
            {
                for (var i = sampleBytes; i + 1 < rowBytes; i += 2)
                {
                    var leftOffset = rowStart + i - sampleBytes;
                    var currentOffset = rowStart + i;

                    int left;
                    int current;
                    if (isBigEndian)
                    {
                        left = (data[leftOffset] << 8) | data[leftOffset + 1];
                        current = (data[currentOffset] << 8) | data[currentOffset + 1];
                    }
                    else
                    {
                        left = (data[leftOffset + 1] << 8) | data[leftOffset];
                        current = (data[currentOffset + 1] << 8) | data[currentOffset];
                    }

                    var value = (left + current) & 0xFFFF;
                    if (isBigEndian)
                    {
                        data[currentOffset] = (byte)(value >> 8);
                        data[currentOffset + 1] = (byte)value;
                    }
                    else
                    {
                        data[currentOffset + 1] = (byte)(value >> 8);
                        data[currentOffset] = (byte)value;
                    }
                }
            }
        }
    }

    #endregion

    #region 着色

    private static void Colorize(float[] values, byte[] target, TiffInfo info, double? noData,
        GeoRasterColorRamp ramp, GeoRasterStretch stretch)
    {
        // 调色板图像直接查表
        if (info.IsPalette && info.ColorMap.Length >= 3)
        {
            var paletteSize = info.ColorMap.Length / 3;
            for (var i = 0; i < values.Length; i++)
            {
                var value = values[i];
                if (!RasterColorizer.IsValidSample(value, noData))
                    continue;

                var offset = i * 4;
                var index = Math.Clamp((int)Math.Round(value), 0, paletteSize - 1);
                target[offset] = (byte)(info.ColorMap[index] / 257d);
                target[offset + 1] = (byte)(info.ColorMap[paletteSize + index] / 257d);
                target[offset + 2] = (byte)(info.ColorMap[paletteSize * 2 + index] / 257d);
                target[offset + 3] = 255;
            }

            return;
        }

        RasterColorizer.Colorize(values, target, noData, ramp, stretch, info.Photometric == 0,
            info.Bits == 16 ? 65535d : 255d);
    }

    #endregion

    #region 重投影

    /// <summary>把源投影栅格重投影为 WGS84 规则网格（最近邻/双线性采样）。</summary>
    private static GeoRaster Reproject(byte[] source, int width, int height, TiffInfo info,
        RasterReprojection reprojection)
    {
        double west = double.MaxValue, south = double.MaxValue, east = double.MinValue, north = double.MinValue;
        Span<(double X, double Y)> corners = stackalloc (double, double)[]
        {
            (0d, 0d), (width, 0d), (0d, height), (width, height)
        };

        foreach (var (px, py) in corners)
        {
            var x = info.OriginX + px * info.PixelWidth;
            var y = info.OriginY + py * info.PixelHeight;
            var geo = reprojection.ToWgs84(x, y);
            west = Math.Min(west, geo.Longitude);
            east = Math.Max(east, geo.Longitude);
            south = Math.Min(south, geo.Latitude);
            north = Math.Max(north, geo.Latitude);
        }

        if (east - west < 1e-9d || north - south < 1e-9d)
            throw new InvalidDataException("GeoTIFF 地理范围无效");

        var output = new byte[width * height * 4];
        var spanX = east - west;
        var spanY = north - south;

        for (var y = 0; y < height; y++)
        {
            var latitude = north - (y + 0.5d) / height * spanY;
            for (var x = 0; x < width; x++)
            {
                var longitude = west + (x + 0.5d) / width * spanX;
                var (sourceX, sourceY) = reprojection.FromWgs84(latitude, longitude);
                var pixelX = (sourceX - info.OriginX) / info.PixelWidth - 0.5d;
                var pixelY = (sourceY - info.OriginY) / info.PixelHeight - 0.5d;
                SampleBilinear(source, width, height, pixelX, pixelY, output, (y * width + x) * 4);
            }
        }

        return new GeoRaster(width, height, output,
            new GeoRasterTransform(west, north, spanX / width, -spanY / height, CoordinateSystem.Wgs84));
    }

    private static void SampleBilinear(byte[] source, int width, int height, double x, double y,
        byte[] target, int targetOffset)
    {
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        if (x0 < -1 || y0 < -1 || x0 > width || y0 > height)
            return;

        var tx = x - x0;
        var ty = y - y0;
        double red = 0d, green = 0d, blue = 0d, alpha = 0d, total = 0d;

        for (var dy = 0; dy <= 1; dy++)
        {
            for (var dx = 0; dx <= 1; dx++)
            {
                var px = x0 + dx;
                var py = y0 + dy;
                if (px < 0 || py < 0 || px >= width || py >= height)
                    continue;

                var weight = (dx == 0 ? 1d - tx : tx) * (dy == 0 ? 1d - ty : ty);
                if (weight <= 0d)
                    continue;

                var offset = (py * width + px) * 4;
                var a = source[offset + 3] / 255d;
                total += weight;
                red += source[offset] * weight * a;
                green += source[offset + 1] * weight * a;
                blue += source[offset + 2] * weight * a;
                alpha += a * weight;
            }
        }

        if (total <= 0d || alpha <= 0.0001d)
            return;

        target[targetOffset] = (byte)Math.Clamp(red / alpha, 0d, 255d);
        target[targetOffset + 1] = (byte)Math.Clamp(green / alpha, 0d, 255d);
        target[targetOffset + 2] = (byte)Math.Clamp(blue / alpha, 0d, 255d);
        target[targetOffset + 3] = (byte)Math.Clamp(alpha / total * 255d, 0d, 255d);
    }

    #endregion

    #region TIFF 文件结构

    private sealed class TiffEntry
    {
        public ushort Tag;
        public ushort Type;
        public uint Count;
        public uint ValueOffset;
        public ulong ValueOffset64;
        public byte[] Inline = [];
    }

    private sealed class TiffFile : IDisposable
    {
        private readonly FileStream _stream;

        public TiffFile(string path)
        {
            _stream = File.OpenRead(path);
            var header = new byte[16];
            if (_stream.Read(header, 0, header.Length) < 8)
                throw new InvalidDataException("文件过短，不是有效的 TIFF");

            if (header[0] == 'I' && header[1] == 'I')
                BigEndian = false;
            else if (header[0] == 'M' && header[1] == 'M')
                BigEndian = true;
            else
                throw new InvalidDataException("不是有效的 TIFF 文件（字节序标记错误）");

            var magic = ReadUInt16(header, 2);
            if (magic == 42)
            {
                BigTiff = false;
                FirstIfdOffset = ReadUInt32(header, 4);
                InlineSize = 4;
            }
            else if (magic == 43)
            {
                BigTiff = true;
                InlineSize = 8;
                FirstIfdOffset = (long)ReadUInt64(header, 8);
            }
            else
            {
                throw new InvalidDataException("不是有效的 TIFF 文件（魔数错误）");
            }
        }

        public bool BigEndian { get; }

        public bool BigTiff { get; }

        public int InlineSize { get; }

        public long FirstIfdOffset { get; }

        public Dictionary<ushort, TiffEntry> ReadIfd(long offset)
        {
            var entries = new Dictionary<ushort, TiffEntry>();
            if (offset <= 0 || offset >= _stream.Length)
                return entries;

            _stream.Position = offset;
            var count = BigTiff ? (long)ReadUInt64AtStream() : ReadUInt16AtStream();

            for (long i = 0; i < count; i++)
            {
                var tag = ReadUInt16AtStream();
                var type = ReadUInt16AtStream();
                var valueCount = BigTiff ? (uint)ReadUInt64AtStream() : ReadUInt32AtStream();

                // inline 值必须保留原始字节（含填充位），不能做数值→字节的往返
                var valueBytes = new byte[InlineSize];
                var read = 0;
                while (read < InlineSize)
                {
                    var chunk = _stream.Read(valueBytes, read, InlineSize - read);
                    if (chunk <= 0)
                        break;
                    read += chunk;
                }

                var entry = new TiffEntry { Tag = tag, Type = type, Count = valueCount, Inline = valueBytes };
                if (BigTiff)
                    entry.ValueOffset64 = ReadUInt64(valueBytes, 0);
                else
                    entry.ValueOffset = ReadUInt32(valueBytes, 0);

                entries[tag] = entry;
            }

            return entries;
        }

        public byte[] ReadAt(long offset, int count)
        {
            if (offset < 0 || count <= 0 || offset >= _stream.Length)
                return [];
            count = (int)Math.Min(count, _stream.Length - offset);
            var buffer = new byte[count];
            _stream.Position = offset;
            var read = 0;
            while (read < count)
            {
                var chunk = _stream.Read(buffer, read, count - read);
                if (chunk <= 0)
                    break;
                read += chunk;
            }

            if (read < count)
                Array.Resize(ref buffer, read);
            return buffer;
        }

        public double[] GetNumbers(Dictionary<ushort, TiffEntry> ifd, ushort tag) =>
            ifd.TryGetValue(tag, out var entry) ? ReadValues(entry) : [];

        public long[] GetLongs(Dictionary<ushort, TiffEntry> ifd, ushort tag) =>
            ifd.TryGetValue(tag, out var entry) ? ReadValues(entry).Select(v => (long)v).ToArray() : [];

        public long GetLong(Dictionary<ushort, TiffEntry> ifd, ushort tag, long fallback)
        {
            var values = GetNumbers(ifd, tag);
            return values.Length > 0 ? (long)values[0] : fallback;
        }

        public string GetAscii(Dictionary<ushort, TiffEntry> ifd, ushort tag)
        {
            if (!ifd.TryGetValue(tag, out var entry))
                return string.Empty;
            var data = ReadEntryBytes(entry, 1);
            return Encoding.ASCII.GetString(data).TrimEnd('\0');
        }

        private double[] ReadValues(TiffEntry entry)
        {
            var typeSize = TypeSize(entry.Type);
            var total = typeSize * (long)entry.Count;
            if (total <= 0 || total > 64 * 1024 * 1024)
                return [];

            var data = ReadEntryBytes(entry, typeSize);
            var values = new double[entry.Count];
            for (var i = 0; i < entry.Count; i++)
            {
                var offset = (int)(i * typeSize);
                values[i] = entry.Type switch
                {
                    1 or 7 => data[offset],
                    3 => ReadUInt16Ordered(data, offset, BigEndian),
                    4 => ReadUInt32Ordered(data, offset, BigEndian),
                    5 => ReadRational(data, offset, BigEndian, signed: false),
                    6 => (sbyte)data[offset],
                    8 => (short)ReadUInt16Ordered(data, offset, BigEndian),
                    9 => (int)ReadUInt32Ordered(data, offset, BigEndian),
                    10 => ReadRational(data, offset, BigEndian, signed: true),
                    11 => ReadSingle(data, offset, BigEndian),
                    12 => ReadDouble(data, offset, BigEndian),
                    _ => 0d
                };
            }

            return values;
        }

        private byte[] ReadEntryBytes(TiffEntry entry, int typeSize)
        {
            var total = typeSize * (long)entry.Count;
            if (total <= InlineSize)
                return entry.Inline;

            var offset = BigTiff ? (long)entry.ValueOffset64 : entry.ValueOffset;
            return ReadAt(offset, (int)Math.Min(total, int.MaxValue));
        }

        private static int TypeSize(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1,
            3 or 8 => 2,
            4 or 9 or 11 => 4,
            5 or 10 or 12 => 8,
            _ => 1
        };

        private static double ReadRational(byte[] data, int offset, bool bigEndian, bool signed)
        {
            if (offset + 8 > data.Length)
                return 0d;
            var numerator = signed
                ? (long)(int)ReadUInt32Ordered(data, offset, bigEndian)
                : ReadUInt32Ordered(data, offset, bigEndian);
            var denominator = signed
                ? (long)(int)ReadUInt32Ordered(data, offset + 4, bigEndian)
                : ReadUInt32Ordered(data, offset + 4, bigEndian);
            return denominator == 0 ? 0d : (double)numerator / denominator;
        }

        private static float ReadSingle(byte[] data, int offset, bool bigEndian)
        {
            if (offset + 4 > data.Length)
                return 0f;
            var bytes = new byte[4];
            Buffer.BlockCopy(data, offset, bytes, 0, 4);
            if (BitConverter.IsLittleEndian == bigEndian)
                Array.Reverse(bytes);
            return BitConverter.ToSingle(bytes, 0);
        }

        private static double ReadDouble(byte[] data, int offset, bool bigEndian)
        {
            if (offset + 8 > data.Length)
                return 0d;
            var bytes = new byte[8];
            Buffer.BlockCopy(data, offset, bytes, 0, 8);
            if (BitConverter.IsLittleEndian == bigEndian)
                Array.Reverse(bytes);
            return BitConverter.ToDouble(bytes, 0);
        }

        private ushort ReadUInt16(byte[] data, int offset)
        {
            if (offset + 1 >= data.Length)
                return 0;
            return BigEndian
                ? (ushort)((data[offset] << 8) | data[offset + 1])
                : (ushort)((data[offset + 1] << 8) | data[offset]);
        }

        private uint ReadUInt32(byte[] data, int offset)
        {
            if (offset + 3 >= data.Length)
                return 0;
            return BigEndian
                ? (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3])
                : (uint)((data[offset + 3] << 24) | (data[offset + 2] << 16) | (data[offset + 1] << 8) | data[offset]);
        }

        private ulong ReadUInt64(byte[] data, int offset)
        {
            if (offset + 7 >= data.Length)
                return 0;
            ulong value = 0;
            if (BigEndian)
            {
                for (var i = 0; i < 8; i++)
                    value = (value << 8) | data[offset + i];
            }
            else
            {
                for (var i = 7; i >= 0; i--)
                    value = (value << 8) | data[offset + i];
            }

            return value;
        }

        private ushort ReadUInt16AtStream()
        {
            var bytes = new byte[2];
            _stream.ReadExactly(bytes, 0, 2);
            return BigEndian ? (ushort)((bytes[0] << 8) | bytes[1]) : (ushort)((bytes[1] << 8) | bytes[0]);
        }

        private uint ReadUInt32AtStream()
        {
            var bytes = new byte[4];
            _stream.ReadExactly(bytes, 0, 4);
            return BigEndian
                ? (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3])
                : (uint)((bytes[3] << 24) | (bytes[2] << 16) | (bytes[1] << 8) | bytes[0]);
        }

        private ulong ReadUInt64AtStream()
        {
            var bytes = new byte[8];
            _stream.ReadExactly(bytes, 0, 8);
            ulong value = 0;
            if (BigEndian)
            {
                for (var i = 0; i < 8; i++)
                    value = (value << 8) | bytes[i];
            }
            else
            {
                for (var i = 7; i >= 0; i--)
                    value = (value << 8) | bytes[i];
            }

            return value;
        }

        public void Dispose() => _stream.Dispose();
    }

    #endregion
}
