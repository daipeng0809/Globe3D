// 格式规范：RFC 7946 (The GeoJSON Format)。独立实现，未使用第三方解析库。
using System.Globalization;
using System.Text.Json;

namespace Globe3D.Avalonia;

/// <summary>GeoJSON（RFC 7946）读取器。支持 FeatureCollection、Feature、裸几何与 GeometryCollection。</summary>
internal static class GeoJsonReader
{
    public static IReadOnlyList<GisFeature> ReadFile(string path, int maxFeatures, CoordinateSystem source)
    {
        var text = File.ReadAllText(path);
        return Parse(text, maxFeatures, source);
    }

    public static IReadOnlyList<GisFeature> Parse(string text, int maxFeatures, CoordinateSystem source)
    {
        var features = new List<GisFeature>();
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        ReadRoot(document.RootElement, features, maxFeatures, source);
        return features;
    }

    private static void ReadRoot(JsonElement root, List<GisFeature> features, int maxFeatures,
        CoordinateSystem source)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        var type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
        switch (type)
        {
            case "FeatureCollection":
                if (root.TryGetProperty("features", out var array) && array.ValueKind == JsonValueKind.Array)
                {
                    foreach (var feature in array.EnumerateArray())
                    {
                        if (features.Count >= maxFeatures)
                            return;
                        AddFeature(feature, features, source);
                    }
                }

                return;

            case "Feature":
                AddFeature(root, features, source);
                return;

            default:
                // 裸几何
                if (ReadGeometry(root, source) is { } geometry)
                    features.Add(new GisFeature(geometry));
                return;
        }
    }

    private static void AddFeature(JsonElement element, List<GisFeature> features, CoordinateSystem source)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return;

        if (!element.TryGetProperty("geometry", out var geometryElement) ||
            geometryElement.ValueKind != JsonValueKind.Object)
            return;

        var geometry = ReadGeometry(geometryElement, source);
        if (geometry == null)
            return;

        IReadOnlyDictionary<string, string?> properties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (element.TryGetProperty("properties", out var propertiesElement) &&
            propertiesElement.ValueKind == JsonValueKind.Object)
        {
            properties = ReadProperties(propertiesElement);
        }

        var name = TryGetName(properties);
        features.Add(new GisFeature(geometry, properties, name));
    }

    private static GisGeometry? ReadGeometry(JsonElement element, CoordinateSystem source)
    {
        var type = element.TryGetProperty("type", out var typeElement) ? typeElement.GetString() : null;
        if (type == null || !element.TryGetProperty("coordinates", out var coordinates))
            return null;

        switch (type)
        {
            case "Point":
                return TryReadPosition(coordinates, source) is { } point
                    ? new GisPointGeometry([point])
                    : null;

            case "MultiPoint":
                return new GisPointGeometry(ReadPositions(coordinates, source));

            case "LineString":
                return new GisLineStringGeometry([ReadLineString(coordinates, source)]);

            case "MultiLineString":
                return new GisLineStringGeometry(ReadLines(coordinates, source));

            case "Polygon":
                return new GisPolygonGeometry([ReadPolygon(coordinates, source)]);

            case "MultiPolygon":
                return new GisPolygonGeometry(ReadPolygons(coordinates, source));

            case "GeometryCollection":
            {
                if (!element.TryGetProperty("geometries", out var geometries) ||
                    geometries.ValueKind != JsonValueKind.Array)
                    return null;

                var children = new List<GisGeometry>();
                foreach (var child in geometries.EnumerateArray())
                {
                    if (ReadGeometry(child, source) is { } nested)
                        children.Add(nested);
                }

                return children.Count == 0 ? null : new GisCompoundGeometry(children);
            }

            default:
                return null;
        }
    }

    private static IReadOnlyList<GeoPoint> ReadPositions(JsonElement array, CoordinateSystem source)
    {
        var points = new List<GeoPoint>();
        if (array.ValueKind != JsonValueKind.Array)
            return points;

        foreach (var item in array.EnumerateArray())
        {
            if (TryReadPosition(item, source) is { } point)
                points.Add(point);
        }

        return points;
    }

    private static List<GeoPoint> ReadLineString(JsonElement array, CoordinateSystem source)
    {
        var points = new List<GeoPoint>();
        if (array.ValueKind != JsonValueKind.Array)
            return points;

        foreach (var item in array.EnumerateArray())
        {
            if (TryReadPosition(item, source) is { } point)
                points.Add(point);
        }

        return points;
    }

    private static IReadOnlyList<IReadOnlyList<GeoPoint>> ReadLines(JsonElement array, CoordinateSystem source)
    {
        var lines = new List<IReadOnlyList<GeoPoint>>();
        if (array.ValueKind != JsonValueKind.Array)
            return lines;

        foreach (var item in array.EnumerateArray())
        {
            var line = ReadLineString(item, source);
            if (line.Count >= 2)
                lines.Add(line);
        }

        return lines;
    }

    private static IReadOnlyList<IReadOnlyList<GeoPoint>> ReadPolygon(JsonElement array, CoordinateSystem source)
    {
        var rings = new List<IReadOnlyList<GeoPoint>>();
        if (array.ValueKind != JsonValueKind.Array)
            return rings;

        foreach (var ringElement in array.EnumerateArray())
        {
            var ring = ReadLineString(ringElement, source);
            if (ring.Count >= 3)
                rings.Add(ring);
        }

        return rings;
    }

    private static IReadOnlyList<IReadOnlyList<IReadOnlyList<GeoPoint>>> ReadPolygons(JsonElement array,
        CoordinateSystem source)
    {
        var polygons = new List<IReadOnlyList<IReadOnlyList<GeoPoint>>>();
        if (array.ValueKind != JsonValueKind.Array)
            return polygons;

        foreach (var polygonElement in array.EnumerateArray())
        {
            var rings = ReadPolygon(polygonElement, source);
            if (rings.Count > 0)
                polygons.Add(rings);
        }

        return polygons;
    }

    private static GeoPoint? TryReadPosition(JsonElement element, CoordinateSystem source)
    {
        if (element.ValueKind != JsonValueKind.Array)
            return null;

        var values = new double[3];
        var count = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (count >= values.Length)
                break;
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var value))
                return null;
            values[count++] = value;
        }

        if (count < 2)
            return null;

        var altitude = count >= 3 && double.IsFinite(values[2]) ? values[2] : 0d;
        return GisCoordinateTransform.ToWgs84(values[0], values[1], altitude, source);
    }

    internal static IReadOnlyDictionary<string, string?> ReadProperties(JsonElement properties)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties.EnumerateObject())
            result[property.Name] = ValueToString(property.Value);
        return result;
    }

    internal static string? ValueToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var integer)
            ? integer.ToString(CultureInfo.InvariantCulture)
            : value.GetDouble().ToString("R", CultureInfo.InvariantCulture),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    /// <summary>从属性表推断要素名称。</summary>
    internal static string? TryGetName(IReadOnlyDictionary<string, string?> properties)
    {
        foreach (var key in GisNames.CommonNameKeys)
        {
            if (properties.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }
}

/// <summary>WGS84 坐标转换辅助：把经纬度 / 投影坐标统一转成 WGS84。</summary>
internal static class GisCoordinateTransform
{
    public static GeoPoint ToWgs84(double x, double y, double altitude, CoordinateSystem source)
    {
        switch (source)
        {
            case CoordinateSystem.WebMercator:
            {
                var point = CoordinateConverter.WebMercatorToWgs84(x, y);
                return new GeoPoint(point.Latitude, point.Longitude, altitude);
            }

            case CoordinateSystem.Gcj02:
            case CoordinateSystem.Bd09:
            {
                // 对少数按 y,x 顺序给出的数据也做一次判断：纬度绝对值不会超过 90
                var latitude = y;
                var longitude = x;
                if (Math.Abs(latitude) > 90d && Math.Abs(longitude) <= 90d)
                    (latitude, longitude) = (longitude, latitude);

                var wgs = CoordinateConverter.ToWgs84(latitude, longitude, source);
                return new GeoPoint(wgs.Latitude, wgs.Longitude, altitude);
            }

            default:
            {
                // WGS84：兼容 lon,lat 顺序；若明显颠倒则交换
                var latitude = y;
                var longitude = x;
                if (Math.Abs(latitude) > 90d && Math.Abs(longitude) <= 90d)
                    (latitude, longitude) = (longitude, latitude);

                return new GeoPoint(
                    MathUtil.Clamp(latitude, -90d, 90d),
                    MathUtil.NormalizeLongitude(longitude),
                    altitude);
            }
        }
    }
}

/// <summary>各读取器共用的名称字段。</summary>
internal static class GisNames
{
    public static readonly string[] CommonNameKeys =
        ["name", "NAME", "Name", "title", "TITLE", "Title", "label", "LABEL", "名称"];
}
