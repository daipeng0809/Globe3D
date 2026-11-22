using System.Text;

namespace Globe3D.Avalonia;

/// <summary>
/// GIS 数据加载入口：按扩展名识别格式，把矢量数据转换为 <see cref="GlobeLayer"/>，
/// 或把栅格数据读取为 <see cref="GeoRaster"/>（见 <see cref="GeoRasterLoader"/>）。
/// </summary>
/// <remarks>
/// 支持的矢量格式：GeoJSON、KML、KMZ、GPX、Shapefile（.shp + .dbf / .prj）、CSV / TXT 点表、JSON 点表。
/// 所有坐标统一转换为控件使用的 WGS84；Shapefile 会读取 .prj 做投影反算。
/// </remarks>
public static class GlobeLayerLoader
{
    /// <summary>单要素允许的最大顶点数，超出时按步长抽样，避免超大几何阻塞渲染。</summary>
    private const int MaxPointsPerFeature = 200_000;

    /// <summary>矢量文件体积上限（256 MB）：整文件解析通常需要数倍于文件大小的内存。</summary>
    private const long MaxVectorFileBytes = 256L * 1024 * 1024;

    /// <summary>根据扩展名识别数据格式；无法识别时返回 <see cref="GlobeDataFormat.Auto"/>。</summary>
    public static GlobeDataFormat DetectFormat(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.ToLowerInvariant() switch
        {
            ".geojson" => GlobeDataFormat.GeoJson,
            ".json" => GlobeDataFormat.GeoJson,
            ".kml" => GlobeDataFormat.Kml,
            ".kmz" => GlobeDataFormat.Kmz,
            ".gpx" => GlobeDataFormat.Gpx,
            ".shp" => GlobeDataFormat.Shapefile,
            ".csv" or ".txt" or ".tsv" or ".tab" => GlobeDataFormat.Csv,
            ".tif" or ".tiff" => GlobeDataFormat.GeoTiff,
            ".asc" or ".grd" => GlobeDataFormat.AsciiGrid,
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" => GlobeDataFormat.WorldFileImage,
            _ => GlobeDataFormat.Auto
        };
    }

    /// <summary>判断文件是否是已支持的矢量格式。</summary>
    public static bool IsVectorFormat(GlobeDataFormat format) => format is
        GlobeDataFormat.GeoJson or GlobeDataFormat.Kml or GlobeDataFormat.Kmz or GlobeDataFormat.Gpx or
        GlobeDataFormat.Shapefile or GlobeDataFormat.Csv or GlobeDataFormat.JsonPoints;

    /// <summary>判断文件是否是已支持的栅格格式。</summary>
    public static bool IsRasterFormat(GlobeDataFormat format) => format is
        GlobeDataFormat.GeoTiff or GlobeDataFormat.WorldFileImage or GlobeDataFormat.AsciiGrid;

    /// <summary>
    /// 读取矢量要素（不创建图层）。用于只需要原始几何/属性的场景。
    /// </summary>
    public static IReadOnlyList<GisFeature> ReadFeatures(string path, GlobeDataFormat format = GlobeDataFormat.Auto,
        GlobeLayerLoadOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("文件路径不能为空", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到 GIS 数据文件", path);

        var fileLength = new FileInfo(path).Length;
        if (fileLength > MaxVectorFileBytes)
        {
            throw new InvalidDataException(
                $"矢量文件过大（{fileLength / (1024d * 1024d):0} MB），请先切分或过滤；" +
                $"上限为 {MaxVectorFileBytes / (1024 * 1024)} MB");
        }

        options ??= new GlobeLayerLoadOptions();
        var resolved = ResolveFormat(path, format);
        if (!IsVectorFormat(resolved))
            throw new NotSupportedException($"格式 {resolved} 不是矢量格式，请使用 GeoRasterLoader 读取栅格数据");

        var source = options.SourceCoordinateSystem;
        var maxFeatures = Math.Max(1, options.MaxFeatures);

        return resolved switch
        {
            GlobeDataFormat.GeoJson => IsJsonPointTable(path, options)
                ? PointTableReader.ReadJsonPoints(path, maxFeatures, source, options.Encoding)
                : GeoJsonReader.ReadFile(path, maxFeatures, source),
            GlobeDataFormat.JsonPoints => PointTableReader.ReadJsonPoints(path, maxFeatures, source, options.Encoding),
            GlobeDataFormat.Kml => KmlReader.ReadFile(path, maxFeatures, source, compressed: false),
            GlobeDataFormat.Kmz => KmlReader.ReadFile(path, maxFeatures, source, compressed: true),
            GlobeDataFormat.Gpx => GpxReader.ReadFile(path, maxFeatures, source),
            GlobeDataFormat.Shapefile => ShapefileReader.ReadFile(path, maxFeatures, source, options.Encoding),
            GlobeDataFormat.Csv => PointTableReader.ReadCsv(path, maxFeatures, source, options.Encoding),
            _ => throw new NotSupportedException($"不支持的矢量格式：{resolved}")
        };
    }

    /// <summary>读取矢量文件并创建可直接加入 <see cref="GlobeView.Layers"/> 的图层。</summary>
    public static GlobeLayer Load(string path, GlobeLayerLoadOptions? options = null,
        GlobeDataFormat format = GlobeDataFormat.Auto)
    {
        options ??= new GlobeLayerLoadOptions();
        var features = ReadFeatures(path, format, options);

        var layer = new GlobeLayer(options.Name ?? Path.GetFileNameWithoutExtension(path));
        foreach (var feature in features)
            AddFeature(layer, feature, options);

        return layer;
    }

    /// <summary>异步读取矢量文件并创建图层（文件解析在线程池执行）。</summary>
    public static Task<GlobeLayer> LoadAsync(string path, GlobeLayerLoadOptions? options = null,
        GlobeDataFormat format = GlobeDataFormat.Auto) =>
        Task.Run(() => Load(path, options, format));

    /// <summary>把一个要素的几何写入图层（点→标记点，线→折线，面→多边形）。</summary>
    private static void AddFeature(GlobeLayer layer, GisFeature feature, GlobeLayerLoadOptions options)
    {
        var style = options.Style;
        var label = ResolveLabel(feature, style);
        var tag = options.KeepAttributes ? feature.Properties : null;
        AddGeometry(layer, feature.Geometry, style, label, tag);
    }

    private static void AddGeometry(GlobeLayer layer, GisGeometry geometry, GlobeLayerStyle style,
        string? label, object? tag)
    {
        switch (geometry)
        {
            case GisPointGeometry points:
            {
                if (style.PointFill == null)
                    return;

                foreach (var position in points.Points)
                {
                    layer.Markers.Add(new GlobeMarker
                    {
                        Position = position,
                        Label = style.ShowPointLabels ? label : null,
                        Fill = style.PointFill,
                        Stroke = style.PointStroke,
                        Size = style.PointSize,
                        Shape = style.PointShape,
                        Tag = tag
                    });
                }

                break;
            }

            case GisLineStringGeometry lines:
            {
                if (style.LineStroke == null)
                    return;

                foreach (var line in lines.Lines)
                {
                    if (line.Count < 2)
                        continue;

                    var vector = new GlobePolylineVector
                    {
                        Stroke = style.LineStroke,
                        StrokeThickness = style.LineThickness,
                        DashStyle = style.LineDashStyle,
                        Label = label,
                        ShowLabel = !string.IsNullOrEmpty(label),
                        Tag = tag
                    };

                    AppendPoints(vector.Points, line);
                    layer.Vectors.Add(vector);
                }

                break;
            }

            case GisPolygonGeometry polygons:
            {
                if (style.PolygonFill == null && style.PolygonStroke == null)
                    return;

                foreach (var polygon in polygons.Polygons)
                {
                    if (polygon.Count == 0 || polygon[0].Count < 3)
                        continue;

                    var vector = new GlobePolygonVector
                    {
                        Fill = style.PolygonFill,
                        Stroke = style.PolygonStroke,
                        StrokeThickness = style.PolygonThickness,
                        DashStyle = style.PolygonDashStyle,
                        Label = label,
                        ShowLabel = !string.IsNullOrEmpty(label),
                        Tag = tag
                    };

                    AppendPoints(vector.Points, polygon[0]);
                    for (var i = 1; i < polygon.Count; i++)
                    {
                        if (polygon[i].Count < 3)
                            continue;
                        var hole = new List<GeoPoint>();
                        AppendPoints(hole, polygon[i]);
                        vector.Holes.Add(hole);
                    }

                    layer.Vectors.Add(vector);
                }

                break;
            }

            case GisCompoundGeometry compound:
                foreach (var child in compound.Geometries)
                    AddGeometry(layer, child, style, label, tag);
                break;
        }
    }

    /// <summary>写入顶点；超过单要素上限时按步长抽样，保留首尾点。</summary>
    private static void AppendPoints(IList<GeoPoint> target, IReadOnlyList<GeoPoint> source)
    {
        if (source.Count <= MaxPointsPerFeature)
        {
            foreach (var point in source)
                target.Add(point);
            return;
        }

        var step = (double)source.Count / (MaxPointsPerFeature - 1);
        for (var i = 0; i < MaxPointsPerFeature - 1; i++)
            target.Add(source[(int)Math.Min(source.Count - 1, Math.Round(i * step))]);
        target.Add(source[^1]);
    }

    private static string? ResolveLabel(GisFeature feature, GlobeLayerStyle style)
    {
        if (!string.IsNullOrWhiteSpace(style.LabelProperty) &&
            feature.Properties.TryGetValue(style.LabelProperty, out var value) &&
            !string.IsNullOrWhiteSpace(value))
            return value;

        return feature.Name;
    }

    private static GlobeDataFormat ResolveFormat(string path, GlobeDataFormat format)
    {
        if (format != GlobeDataFormat.Auto)
            return format;

        var detected = DetectFormat(path);
        if (detected == GlobeDataFormat.Auto)
            throw new NotSupportedException($"无法识别文件格式：{Path.GetExtension(path)}");
        return detected;
    }

    /// <summary>
    /// .json 既可能是 GeoJSON 也可能是点数组：按内容嗅探，包含 Feature/geometry/coordinates 时按 GeoJSON。
    /// </summary>
    private static bool IsJsonPointTable(string path, GlobeLayerLoadOptions options)
    {
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new StreamReader(stream, options.Encoding ?? Encoding.UTF8, true);
            var buffer = new char[4096];
            var read = reader.Read(buffer, 0, buffer.Length);
            var head = new string(buffer, 0, read);
            return !head.Contains("\"Feature", StringComparison.OrdinalIgnoreCase) &&
                   !head.Contains("\"geometry\"", StringComparison.OrdinalIgnoreCase) &&
                   !head.Contains("\"coordinates\"", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
