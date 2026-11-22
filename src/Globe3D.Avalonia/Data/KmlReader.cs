// 格式规范：OGC KML 2.2 (OGC 12-007r2)；gx 扩展命名空间
// http://www.google.com/kml/ext/2.2 为规范要求的事实性引用。独立实现。
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace Globe3D.Avalonia;

/// <summary>KML / KMZ 读取器。按元素本地名匹配，兼容 2.0 / 2.1 / 2.2 各版本命名空间与 gx:Track。</summary>
internal static class KmlReader
{
    private static readonly XNamespace GxNamespace = "http://www.google.com/kml/ext/2.2";

    public static IReadOnlyList<GisFeature> ReadFile(string path, int maxFeatures, CoordinateSystem source,
        bool compressed)
    {
        if (compressed)
        {
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.Entries.FirstOrDefault(e =>
                            string.Equals(Path.GetFileName(e.FullName), "doc.kml", StringComparison.OrdinalIgnoreCase))
                        ?? archive.Entries.FirstOrDefault(e =>
                            e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidDataException("KMZ 压缩包内没有 KML 文件");

            using var stream = entry.Open();
            return Read(XDocument.Load(stream), maxFeatures, source);
        }

        using var file = File.OpenRead(path);
        return Read(XDocument.Load(file), maxFeatures, source);
    }

    public static IReadOnlyList<GisFeature> Read(XDocument document, int maxFeatures, CoordinateSystem source)
    {
        var features = new List<GisFeature>();

        foreach (var placemark in document.Descendants().Where(e => e.Name.LocalName == "Placemark"))
        {
            if (features.Count >= maxFeatures)
                break;

            var name = ChildValue(placemark, "name");
            var properties = ReadExtendedData(placemark);
            var geometry = ReadGeometryContainer(placemark, source);
            if (geometry == null)
                continue;

            features.Add(new GisFeature(geometry, properties, name));
        }

        return features;
    }

    /// <summary>读取一个容器（Placemark / MultiGeometry）下的所有几何并合并为集合。</summary>
    private static GisGeometry? ReadGeometryContainer(XElement container, CoordinateSystem source)
    {
        var geometries = new List<GisGeometry>();

        foreach (var element in container.Elements())
        {
            switch (element.Name.LocalName)
            {
                case "Point":
                {
                    var points = ParseCoordinates(ChildValue(element, "coordinates"), source);
                    if (points.Count > 0)
                        geometries.Add(new GisPointGeometry([points[0]]));
                    break;
                }

                case "LineString":
                {
                    var line = ParseCoordinates(ChildValue(element, "coordinates"), source);
                    if (line.Count >= 2)
                        geometries.Add(new GisLineStringGeometry([line]));
                    break;
                }

                case "LinearRing":
                {
                    // 不在 Polygon 内的孤立环按折线处理
                    var ring = ParseCoordinates(ChildValue(element, "coordinates"), source);
                    if (ring.Count >= 2)
                        geometries.Add(new GisLineStringGeometry([ring]));
                    break;
                }

                case "Polygon":
                {
                    var polygon = ReadPolygon(element, source);
                    if (polygon != null)
                        geometries.Add(polygon);
                    break;
                }

                case "MultiGeometry":
                {
                    var nested = ReadGeometryContainer(element, source);
                    if (nested != null)
                        geometries.Add(nested);
                    break;
                }

                case "Track" or "MultiTrack":
                {
                    var lines = ReadTrack(element, source);
                    if (lines.Count > 0)
                        geometries.Add(new GisLineStringGeometry(lines));
                    break;
                }

                default:
                    // Placemark 内可能嵌套 Document / Folder 等容器
                    if (element.Name.LocalName is "Document" or "Folder")
                    {
                        var nested = ReadGeometryContainer(element, source);
                        if (nested != null)
                            geometries.Add(nested);
                    }

                    break;
            }
        }

        return geometries.Count switch
        {
            0 => null,
            1 => geometries[0],
            _ => new GisCompoundGeometry(geometries)
        };
    }

    private static GisPolygonGeometry? ReadPolygon(XElement polygon, CoordinateSystem source)
    {
        var rings = new List<IReadOnlyList<GeoPoint>>();

        foreach (var boundary in polygon.Elements())
        {
            if (boundary.Name.LocalName is not ("outerBoundaryIs" or "innerBoundaryIs"))
                continue;

            var ringElement = boundary.Descendants().FirstOrDefault(e => e.Name.LocalName == "LinearRing");
            if (ringElement == null)
                continue;

            var ring = ParseCoordinates(ChildValue(ringElement, "coordinates"), source);
            if (ring.Count >= 3)
                rings.Add(ring);
        }

        return rings.Count == 0 ? null : new GisPolygonGeometry([rings]);
    }

    /// <summary>读取 gx:Track 中的 gx:coord（格式为 "lon lat alt"，空格分隔）或 KML coordinates。</summary>
    private static IReadOnlyList<IReadOnlyList<GeoPoint>> ReadTrack(XElement track, CoordinateSystem source)
    {
        var lines = new List<IReadOnlyList<GeoPoint>>();

        // Descendants() 不包含自身：单条 gx:Track 必须先处理自己，
        // 否则最常见的“一个 Track 一条轨迹”会被静默丢弃
        if (string.Equals(track.Name.LocalName, "Track", StringComparison.Ordinal))
            AddCoordLine(track, source, lines);

        foreach (var element in track.Descendants())
        {
            if (element.Name.LocalName == "Track")
            {
                AddCoordLine(element, source, lines);
            }
            else if (element.Name.LocalName == "coordinates")
            {
                var line = ParseCoordinates(element.Value, source);
                if (line.Count >= 2)
                    lines.Add(line);
            }
        }

        return lines;
    }

    private static void AddCoordLine(XElement track, CoordinateSystem source,
        List<IReadOnlyList<GeoPoint>> lines)
    {
        var line = new List<GeoPoint>();
        foreach (var coord in track.Elements().Where(e => e.Name.LocalName == "coord"))
        {
            var parts = coord.Value.Split([' ', '\t', '\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
                continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat))
                continue;
            var altitude = parts.Length >= 3 &&
                           double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture,
                               out var alt)
                ? alt
                : 0d;
            line.Add(GisCoordinateTransform.ToWgs84(lon, lat, altitude, source));
        }

        if (line.Count >= 2)
            lines.Add(line);
    }

    /// <summary>KML coordinates 格式："lon,lat[,alt]" 以空白分隔。</summary>
    internal static List<GeoPoint> ParseCoordinates(string? text, CoordinateSystem source)
    {
        var points = new List<GeoPoint>();
        if (string.IsNullOrWhiteSpace(text))
            return points;

        foreach (var token in text.Split((char[]?)null,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = token.Split(',');
            if (parts.Length < 2)
                continue;

            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat))
                continue;

            var altitude = parts.Length >= 3 &&
                           double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture,
                               out var alt)
                ? alt
                : 0d;

            points.Add(GisCoordinateTransform.ToWgs84(lon, lat, altitude, source));
        }

        return points;
    }

    private static IReadOnlyDictionary<string, string?> ReadExtendedData(XElement placemark)
    {
        var properties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // 标准 <Data name="x"><value>v</value></Data>
        foreach (var data in placemark.Descendants().Where(e => e.Name.LocalName == "Data"))
        {
            var key = data.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(key))
                continue;
            var value = data.Elements().FirstOrDefault(e => e.Name.LocalName == "value")?.Value
                        ?? data.Value;
            properties[key] = value;
        }

        // 扩展 <SimpleData name="x">v</SimpleData>
        foreach (var simple in placemark.Descendants().Where(e => e.Name.LocalName == "SimpleData"))
        {
            var key = simple.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(key))
                continue;
            properties[key] = simple.Value;
        }

        return properties;
    }

    private static string? ChildValue(XElement element, string localName) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value?.Trim();
}
