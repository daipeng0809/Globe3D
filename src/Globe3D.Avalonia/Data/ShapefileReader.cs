// 格式规范：ESRI Shapefile Technical Description (1998)；属性表为 dBASE III/IV 格式。独立实现。
using System.Text;

namespace Globe3D.Avalonia;

/// <summary>
/// ESRI Shapefile 读取器。支持 Point / MultiPoint / PolyLine / Polygon 及其 Z、M 变体
/// （Z/M 只取平面坐标），属性来自同名 .dbf，坐标系来自 .prj。
/// </summary>
internal static class ShapefileReader
{
    /// <summary>单条记录允许的最大顶点数，防止损坏文件造成超大分配。</summary>
    private const int MaxPointsPerRecord = 4_000_000;

    static ShapefileReader()
    {
        // 注册 GBK / GB2312 等代码页：国内 Shapefile 的 .cpg 常写 GBK/936，
        // 未注册时 Encoding.GetEncoding 会抛异常并回退，导致属性乱码
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static IReadOnlyList<GisFeature> ReadFile(string path, int maxFeatures, CoordinateSystem source,
        Encoding? encoding)
    {
        var projection = ShapefileProjection.Parse(
            TryReadText(Path.ChangeExtension(path, ".prj")));

        // 投影无法识别时显式失败：静默按经纬度处理会把米制坐标显示到错误位置
        if (source == CoordinateSystem.Unknown && projection.Kind == ProjectionKind.Unknown)
            throw new NotSupportedException(
                "Shapefile 的 .prj 使用了暂不支持的投影；请先用 GDAL/QGIS 重投影为 WGS84，" +
                "或通过 GlobeLayerLoadOptions.SourceCoordinateSystem 显式指定坐标系");

        Func<double, double, GeoPoint> convert = source switch
        {
            CoordinateSystem.Gcj02 or CoordinateSystem.Bd09 or CoordinateSystem.Wgs84 =>
                (x, y) => GisCoordinateTransform.ToWgs84(x, y, 0d, source),
            CoordinateSystem.WebMercator => (x, y) => CoordinateConverter.WebMercatorToWgs84(x, y),
            _ => (x, y) => projection.ToWgs84(x, y)
        };

        var table = DbfTable.TryRead(Path.ChangeExtension(path, ".dbf"), encoding);
        var features = new List<GisFeature>();

        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);

        if (stream.Length < 100)
            throw new InvalidDataException("Shapefile 文件过短，缺少 100 字节文件头");

        var fileCode = ReadInt32BigEndian(reader);
        if (fileCode != 9994)
            throw new InvalidDataException("不是有效的 Shapefile（文件码应为 9994）");

        stream.Position = 100;

        while (stream.Position + 8 <= stream.Length && features.Count < maxFeatures)
        {
            var recordNumber = ReadInt32BigEndian(reader);
            var contentBytes = ReadInt32BigEndian(reader) * 2;
            if (contentBytes <= 0)
                break;

            var contentEnd = stream.Position + contentBytes;
            if (contentEnd > stream.Length)
                break;

            var geometry = ReadRecord(reader, contentEnd, convert);
            stream.Position = contentEnd;

            if (geometry == null)
                continue;

            IReadOnlyDictionary<string, string?> properties = table?.GetRecord(recordNumber - 1)
                                                               ?? new Dictionary<string, string?>();
            var name = GeoJsonReader.TryGetName(properties);
            features.Add(new GisFeature(geometry, properties, name));
        }

        return features;
    }

    private static GisGeometry? ReadRecord(BinaryReader reader, long contentEnd,
        Func<double, double, GeoPoint> convert)
    {
        if (reader.BaseStream.Position + 4 > contentEnd)
            return null;

        var shapeType = reader.ReadInt32();
        switch (shapeType)
        {
            case 0:
                return null;

            case 1: // Point
            case 11: // PointZ
            case 21: // PointM
            {
                if (reader.BaseStream.Position + 16 > contentEnd)
                    return null;
                var x = reader.ReadDouble();
                var y = reader.ReadDouble();
                return new GisPointGeometry([convert(x, y)]);
            }

            case 8: // MultiPoint
            case 18: // MultiPointZ
            case 28: // MultiPointM
            {
                if (reader.BaseStream.Position + 36 > contentEnd)
                    return null;
                reader.ReadDouble(); // Xmin
                reader.ReadDouble(); // Ymin
                reader.ReadDouble(); // Xmax
                reader.ReadDouble(); // Ymax
                var count = reader.ReadInt32();
                if (count is < 0 or > MaxPointsPerRecord)
                    return null;
                var points = new List<GeoPoint>(count);
                for (var i = 0; i < count && reader.BaseStream.Position + 16 <= contentEnd; i++)
                {
                    var px = reader.ReadDouble();
                    var py = reader.ReadDouble();
                    points.Add(convert(px, py));
                }

                return points.Count == 0 ? null : new GisPointGeometry(points);
            }

            case 3: // PolyLine
            case 13: // PolyLineZ
            case 23: // PolyLineM
            case 5: // Polygon
            case 15: // PolygonZ
            case 25: // PolygonM
            {
                var parts = ReadParts(reader, contentEnd, convert);
                if (parts.Count == 0)
                    return null;

                if (shapeType is 3 or 13 or 23)
                    return new GisLineStringGeometry(parts);

                return new GisPolygonGeometry(GroupPolygonRings(parts));
            }

            default:
                return null;
        }
    }

    /// <summary>读取 PolyLine / Polygon 的多段结构（每段一条路径或一个环）。</summary>
    private static List<IReadOnlyList<GeoPoint>> ReadParts(BinaryReader reader, long contentEnd,
        Func<double, double, GeoPoint> convert)
    {
        var parts = new List<IReadOnlyList<GeoPoint>>();

        // 跳过 box（4 个 double）
        if (reader.BaseStream.Position + 32 > contentEnd)
            return parts;
        for (var i = 0; i < 4; i++)
            reader.ReadDouble();

        if (reader.BaseStream.Position + 8 > contentEnd)
            return parts;

        var numParts = reader.ReadInt32();
        var numPoints = reader.ReadInt32();
        if (numParts is <= 0 or > 1_000_000 || numPoints is <= 0 or > MaxPointsPerRecord)
            return parts;

        if (reader.BaseStream.Position + numParts * 4L > contentEnd)
            return parts;

        var partStarts = new int[numParts];
        for (var i = 0; i < numParts; i++)
            partStarts[i] = reader.ReadInt32();

        if (reader.BaseStream.Position + numPoints * 16L > contentEnd)
            return parts;

        var points = new GeoPoint[numPoints];
        for (var i = 0; i < numPoints; i++)
        {
            var x = reader.ReadDouble();
            var y = reader.ReadDouble();
            points[i] = convert(x, y);
        }

        for (var part = 0; part < numParts; part++)
        {
            var start = partStarts[part];
            var end = part == numParts - 1 ? numPoints : partStarts[part + 1];
            if (start < 0 || end > numPoints || end - start < 2)
                continue;

            var line = new List<GeoPoint>(end - start);
            for (var i = start; i < end; i++)
                line.Add(points[i]);
            parts.Add(line);
        }

        return parts;
    }

    /// <summary>
    /// 将 Polygon 的环分组为多边形：外环与内环按环方向区分（ESRI 外环顺时针、内环逆时针），
    /// 若数据方向不规范，则把第一个环视为外环、方向相同的环视为新多边形。
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<IReadOnlyList<GeoPoint>>> GroupPolygonRings(
        List<IReadOnlyList<GeoPoint>> rings)
    {
        var polygons = new List<List<IReadOnlyList<GeoPoint>>>();
        List<IReadOnlyList<GeoPoint>>? current = null;
        var currentDirection = 0;

        foreach (var ring in rings)
        {
            var direction = Math.Sign(SignedArea(ring));
            if (current == null || direction == currentDirection)
            {
                current = [ring];
                currentDirection = direction;
                polygons.Add(current);
            }
            else
            {
                current.Add(ring);
            }
        }

        return polygons;
    }

    private static double SignedArea(IReadOnlyList<GeoPoint> ring)
    {
        var area = 0d;
        for (var i = 0; i < ring.Count; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Count];
            area += a.Longitude * b.Latitude - b.Longitude * a.Latitude;
        }

        return area * 0.5d;
    }

    private static int ReadInt32BigEndian(BinaryReader reader)
    {
        var bytes = reader.ReadBytes(4);
        if (bytes.Length < 4)
            return 0;
        return (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
    }

    private static string? TryReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>dBASE 属性表（.dbf）。</summary>
    private sealed class DbfTable
    {
        private readonly List<IReadOnlyDictionary<string, string?>> _records = new();

        public static DbfTable? TryRead(string? path, Encoding? requestedEncoding)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;

            try
            {
                var encoding = ResolveEncoding(path, requestedEncoding);
                var table = new DbfTable();
                using var stream = File.OpenRead(path);
                using var reader = new BinaryReader(stream);

                if (stream.Length < 32)
                    return null;

                var header = reader.ReadBytes(32);
                var recordCount = BitConverter.ToInt32(header, 4);
                var headerLength = BitConverter.ToInt16(header, 8);
                var recordLength = BitConverter.ToInt16(header, 10);
                if (recordCount <= 0 || headerLength < 33 || recordLength <= 0)
                    return null;

                // 字段描述：32 字节/个，直到 0x0D
                var fields = new List<(string Name, char Type, int Length)>();
                var fieldStart = 32;
                while (fieldStart + 32 <= headerLength && stream.Position + 32 <= stream.Length)
                {
                    var descriptor = reader.ReadBytes(32);
                    if (descriptor[0] == 0x0D)
                        break;

                    var name = ReadCString(descriptor, 0, 11);
                    if (string.IsNullOrEmpty(name))
                        break;
                    fields.Add((name, (char)descriptor[11], descriptor[16]));
                    fieldStart += 32;
                }

                if (fields.Count == 0)
                    return null;

                stream.Position = headerLength;
                var records = new List<IReadOnlyDictionary<string, string?>>(Math.Min(recordCount, 100_000));
                for (var record = 0; record < recordCount && stream.Position + recordLength <= stream.Length; record++)
                {
                    var row = reader.ReadBytes(recordLength);
                    if (row.Length < recordLength)
                        break;

                    // 已删除记录必须占位：.shp 的 recordNumber 是包含删除行在内的 1 基序号，
                    // 直接跳过会让后续所有要素的属性整体错位
                    if (row[0] == 0x2A)
                    {
                        records.Add(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
                        continue;
                    }

                    var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    var offset = 1;
                    foreach (var (fieldName, _, length) in fields)
                    {
                        if (offset + length > row.Length)
                            break;
                        var raw = new byte[length];
                        Array.Copy(row, offset, raw, 0, length);
                        offset += length;
                        values[fieldName] = DecodeField(raw, encoding);
                    }

                    records.Add(values);
                }

                table._records.AddRange(records);
                return table;
            }
            catch
            {
                return null;
            }
        }

        public IReadOnlyDictionary<string, string?> GetRecord(int index) =>
            index >= 0 && index < _records.Count
                ? _records[index]
                : new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        private static Encoding ResolveEncoding(string dbfPath, Encoding? requested)
        {
            if (requested != null)
                return requested;

            var cpgPath = Path.ChangeExtension(dbfPath, ".cpg");
            if (File.Exists(cpgPath))
            {
                try
                {
                    var name = File.ReadAllText(cpgPath).Trim();
                    if (name.Length > 0)
                        return Encoding.GetEncoding(name);
                }
                catch
                {
                    // 代码页提供程序缺失时回退
                }
            }

            return new UTF8Encoding(false, throwOnInvalidBytes: false);
        }

        private static string? DecodeField(byte[] raw, Encoding encoding)
        {
            var text = encoding.GetString(raw).Trim();
            if (text.Contains('\uFFFD', StringComparison.Ordinal))
            {
                // UTF-8 解码失败（老数据多为 GBK / Latin1），退回单字节映射
                text = Encoding.Latin1.GetString(raw).Trim();
            }

            return text.Length == 0 ? null : text;
        }

        private static string ReadCString(byte[] buffer, int offset, int maxLength)
        {
            var length = 0;
            while (length < maxLength && offset + length < buffer.Length && buffer[offset + length] != 0)
                length++;
            return Encoding.ASCII.GetString(buffer, offset, length).Trim();
        }
    }
}
