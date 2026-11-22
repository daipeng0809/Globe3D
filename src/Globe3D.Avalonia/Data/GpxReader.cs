// 格式规范：GPX 1.1 schema (TopoGrafix)。独立实现，未使用第三方解析库。
using System.Globalization;
using System.Xml.Linq;

namespace Globe3D.Avalonia;

/// <summary>GPX 读取器：航点（wpt）转为点要素，航线（rte）与轨迹（trk）转为线要素。</summary>
internal static class GpxReader
{
    public static IReadOnlyList<GisFeature> ReadFile(string path, int maxFeatures, CoordinateSystem source)
    {
        using var stream = File.OpenRead(path);
        return Read(XDocument.Load(stream), maxFeatures, source);
    }

    public static IReadOnlyList<GisFeature> Read(XDocument document, int maxFeatures, CoordinateSystem source)
    {
        var features = new List<GisFeature>();
        var root = document.Root;
        if (root == null)
            return features;

        foreach (var element in root.Elements())
        {
            if (features.Count >= maxFeatures)
                break;

            switch (element.Name.LocalName)
            {
                case "wpt":
                {
                    if (TryReadPoint(element, source) is not { } point)
                        break;
                    var properties = ReadProperties(element);
                    features.Add(new GisFeature(new GisPointGeometry([point]), properties,
                        ChildValue(element, "name")));
                    break;
                }

                case "rte":
                {
                    var line = element.Elements()
                        .Where(e => e.Name.LocalName == "rtept")
                        .Select(e => TryReadPoint(e, source))
                        .Where(p => p.HasValue)
                        .Select(p => p!.Value)
                        .ToList();
                    if (line.Count >= 2)
                    {
                        features.Add(new GisFeature(new GisLineStringGeometry([line]),
                            ReadProperties(element), ChildValue(element, "name")));
                    }

                    break;
                }

                case "trk":
                {
                    var lines = new List<IReadOnlyList<GeoPoint>>();
                    foreach (var segment in element.Elements().Where(e => e.Name.LocalName == "trkseg"))
                    {
                        var line = segment.Elements()
                            .Where(e => e.Name.LocalName == "trkpt")
                            .Select(e => TryReadPoint(e, source))
                            .Where(p => p.HasValue)
                            .Select(p => p!.Value)
                            .ToList();
                        if (line.Count >= 2)
                            lines.Add(line);
                    }

                    if (lines.Count > 0)
                    {
                        features.Add(new GisFeature(new GisLineStringGeometry(lines),
                            ReadProperties(element), ChildValue(element, "name")));
                    }

                    break;
                }
            }
        }

        return features;
    }

    private static GeoPoint? TryReadPoint(XElement element, CoordinateSystem source)
    {
        var latitudeText = element.Attribute("lat")?.Value;
        var longitudeText = element.Attribute("lon")?.Value;
        if (latitudeText == null || longitudeText == null)
            return null;

        if (!double.TryParse(latitudeText, NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude) ||
            !double.TryParse(longitudeText, NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude))
            return null;

        var altitude = 0d;
        if (double.TryParse(ChildValue(element, "ele"), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var elevation))
            altitude = elevation;

        return GisCoordinateTransform.ToWgs84(longitude, latitude, altitude, source);
    }

    private static IReadOnlyDictionary<string, string?> ReadProperties(XElement element)
    {
        var properties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName is "trkseg" or "rtept" or "trkpt")
                continue;
            properties[child.Name.LocalName] = child.Value;
        }

        return properties;
    }

    private static string? ChildValue(XElement element, string localName) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value?.Trim();
}
