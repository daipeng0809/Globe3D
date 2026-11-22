using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Globe3D.Avalonia;

/// <summary>经纬度点表读取器：CSV / 文本表格与 JSON 点数组。</summary>
internal static class PointTableReader
{
    private static readonly string[] LatitudeKeys = ["lat", "latitude", "y", "纬度"];
    private static readonly string[] LongitudeKeys = ["lon", "lng", "long", "longitude", "x", "经度"];
    private static readonly string[] AltitudeKeys = ["alt", "altitude", "elevation", "ele", "height", "高程"];
    private static readonly string[] NameKeys = ["name", "title", "label", "名称"];

    #region CSV

    public static IReadOnlyList<GisFeature> ReadCsv(string path, int maxFeatures, CoordinateSystem source,
        Encoding? encoding)
    {
        var text = ReadText(path, encoding);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return [];

        var delimiter = DetectDelimiter(lines[0]);
        var header = SplitLine(lines[0], delimiter);
        var headerHasCoordinates = header.Any(cell => MatchesAny(cell, LatitudeKeys) || MatchesAny(cell, LongitudeKeys));

        var latitudeIndex = -1;
        var longitudeIndex = -1;
        var altitudeIndex = -1;
        var nameIndex = -1;
        var startLine = 0;

        if (headerHasCoordinates)
        {
            for (var i = 0; i < header.Length; i++)
            {
                var cell = header[i].Trim();
                if (latitudeIndex < 0 && MatchesAny(cell, LatitudeKeys))
                    latitudeIndex = i;
                else if (longitudeIndex < 0 && MatchesAny(cell, LongitudeKeys))
                    longitudeIndex = i;
                else if (altitudeIndex < 0 && MatchesAny(cell, AltitudeKeys))
                    altitudeIndex = i;
                else if (nameIndex < 0 && MatchesAny(cell, NameKeys))
                    nameIndex = i;
            }

            startLine = 1;
        }
        else
        {
            // 无表头：默认 经度,纬度[,名称]
            longitudeIndex = 0;
            latitudeIndex = 1;
            nameIndex = header.Length >= 3 ? 2 : -1;
        }

        if (latitudeIndex < 0 || longitudeIndex < 0)
            throw new InvalidDataException("CSV 中找不到经纬度列（需要 lat/lon、latitude/longitude 或 x/y）");

        var features = new List<GisFeature>();
        for (var lineIndex = startLine; lineIndex < lines.Length && features.Count < maxFeatures; lineIndex++)
        {
            var cells = SplitLine(lines[lineIndex], delimiter);
            if (cells.Length <= Math.Max(latitudeIndex, longitudeIndex))
                continue;

            if (!TryParseDouble(cells[longitudeIndex], out var longitude) ||
                !TryParseDouble(cells[latitudeIndex], out var latitude))
                continue;

            var altitude = altitudeIndex >= 0 && altitudeIndex < cells.Length &&
                           TryParseDouble(cells[altitudeIndex], out var value)
                ? value
                : 0d;

            var name = nameIndex >= 0 && nameIndex < cells.Length ? cells[nameIndex].Trim() : null;
            if (string.IsNullOrWhiteSpace(name))
                name = null;

            var position = GisCoordinateTransform.ToWgs84(longitude, latitude, altitude, source);
            var properties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (headerHasCoordinates)
            {
                for (var i = 0; i < header.Length && i < cells.Length; i++)
                    properties[header[i].Trim()] = cells[i].Trim();
            }

            if (name != null)
                properties["name"] = name;

            features.Add(new GisFeature(new GisPointGeometry([position]), properties, name));
        }

        return features;
    }

    private static char DetectDelimiter(string line)
    {
        var counts = new (char Character, int Count)[]
        {
            (',', line.Count(c => c == ',')),
            (';', line.Count(c => c == ';')),
            ('\t', line.Count(c => c == '\t')),
            ('|', line.Count(c => c == '|'))
        };

        var best = counts.OrderByDescending(pair => pair.Count).First();
        return best.Count > 0 ? best.Character : ',';
    }

    private static string[] SplitLine(string line, char delimiter)
    {
        if (line.IndexOf('"') < 0)
            return line.Split(delimiter);

        var cells = new List<string>();
        var builder = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    builder.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == delimiter && !inQuotes)
            {
                cells.Add(builder.ToString());
                builder.Clear();
            }
            else
            {
                builder.Append(c);
            }
        }

        cells.Add(builder.ToString());
        return cells.ToArray();
    }

    private static bool MatchesAny(string text, string[] keys)
    {
        var trimmed = text.Trim();
        return keys.Any(key => string.Equals(trimmed, key, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryParseDouble(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value);

    #endregion

    #region JSON 点数组

    public static IReadOnlyList<GisFeature> ReadJsonPoints(string path, int maxFeatures, CoordinateSystem source,
        Encoding? encoding)
    {
        var text = ReadText(path, encoding);
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            // 允许 { "points": [...] } / { "features": [...] }
            if (root.ValueKind == JsonValueKind.Object)
            {
                var array = root.EnumerateObject()
                    .FirstOrDefault(p => p.Value.ValueKind == JsonValueKind.Array).Value;
                if (array.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("JSON 点表应为数组，或包含 points/features 数组的对象");
                root = array;
            }
            else
            {
                throw new InvalidDataException("JSON 点表应为数组");
            }
        }

        var features = new List<GisFeature>();
        foreach (var item in root.EnumerateArray())
        {
            if (features.Count >= maxFeatures)
                break;

            if (item.ValueKind == JsonValueKind.Array)
            {
                // [[lon, lat], ...]
                if (item.GetArrayLength() < 2)
                    continue;
                if (!item[0].TryGetDouble(out var lon) || !item[1].TryGetDouble(out var lat))
                    continue;
                var altitude = item.GetArrayLength() >= 3 && item[2].TryGetDouble(out var alt) ? alt : 0d;
                features.Add(new GisFeature(new GisPointGeometry(
                    [GisCoordinateTransform.ToWgs84(lon, lat, altitude, source)])));
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var latitude = GetDouble(item, LatitudeKeys);
            var longitude = GetDouble(item, LongitudeKeys);
            if (latitude == null || longitude == null)
                continue;

            var value = GetDouble(item, AltitudeKeys) ?? 0d;
            var name = GetString(item, NameKeys);
            var properties = GeoJsonReader.ReadProperties(item);
            if (string.IsNullOrWhiteSpace(name) && properties.TryGetValue("name", out var propertyName))
                name = propertyName;

            features.Add(new GisFeature(new GisPointGeometry(
                [GisCoordinateTransform.ToWgs84(longitude.Value, latitude.Value, value, source)]),
                properties, name));
        }

        return features;
    }

    private static double? GetDouble(JsonElement element, string[] keys)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!keys.Any(key => string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDouble(out var number))
                return number;
            if (property.Value.ValueKind == JsonValueKind.String &&
                TryParseDouble(property.Value.GetString() ?? string.Empty, out var parsed))
                return parsed;
        }

        return null;
    }

    private static string? GetString(JsonElement element, string[] keys)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!keys.Any(key => string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        }

        return null;
    }

    #endregion

    private static string ReadText(string path, Encoding? encoding)
    {
        if (encoding != null)
            return File.ReadAllText(path, encoding);

        try
        {
            return File.ReadAllText(path, new UTF8Encoding(false, throwOnInvalidBytes: true));
        }
        catch (DecoderFallbackException)
        {
            return File.ReadAllText(path, Encoding.Latin1);
        }
    }
}
