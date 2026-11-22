// 格式规范：OGC WKT（.prj）；横轴墨卡托正反算公式来源为
// USGS Professional Paper 1395 (Snyder, 1987)，美国政府出版物（公共领域）。独立实现。
using System.Globalization;
using System.Text.RegularExpressions;

namespace Globe3D.Avalonia;

/// <summary>Shapefile 坐标投影类型。</summary>
internal enum ProjectionKind
{
    /// <summary>地理坐标（经纬度）。</summary>
    Geographic,

    /// <summary>Web 墨卡托（EPSG:3857 / 900913）。</summary>
    WebMercator,

    /// <summary>横轴墨卡托（UTM / 高斯-克吕格）。</summary>
    TransverseMercator,

    /// <summary>暂不支持的投影（兰伯特、阿尔伯斯等），读取时显式报错而不是静默按经纬度处理。</summary>
    Unknown
}

/// <summary>
/// Shapefile 的 .prj（WKT）解析结果。支持地理坐标、Web 墨卡托与横轴墨卡托
/// （UTM、CGCS2000 / 北京54 / 西安80 高斯-克吕格），其余投影参考按 WGS84 经纬度容错。
/// </summary>
internal sealed class ShapefileProjection
{
    private const double DegToRad = Math.PI / 180d;
    private const double RadToDeg = 180d / Math.PI;

    public ProjectionKind Kind { get; private set; } = ProjectionKind.Geographic;

    public double CentralMeridianDeg { get; private set; }

    public double ScaleFactor { get; private set; } = 0.9996d;

    public double FalseEasting { get; private set; }

    public double FalseNorthing { get; private set; }

    public double SemiMajor { get; private set; } = 6378137d;

    public double InverseFlattening { get; private set; } = 298.257223563d;

    /// <summary>原始 WKT 文本（未提供时为 null）。</summary>
    public string? Wkt { get; private set; }

    /// <summary>解析 .prj 文件内容；为空或无法识别时返回 WGS84 地理坐标投影。</summary>
    public static ShapefileProjection Parse(string? wkt)
    {
        var projection = new ShapefileProjection { Wkt = wkt };
        if (string.IsNullOrWhiteSpace(wkt))
            return projection;

        var text = wkt.Trim();

        // 椭球参数：SPHEROID["WGS 84",6378137,298.257223563]
        var spheroid = Regex.Match(text,
            "(?i)SPHEROID\\s*\\[\\s*\"[^\"]*\"\\s*,\\s*([-+0-9.eE]+)\\s*,\\s*([-+0-9.eE]+)");
        if (spheroid.Success &&
            double.TryParse(spheroid.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                out var a) &&
            double.TryParse(spheroid.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                out var inverseFlattening) && a > 6_000_000d && inverseFlattening > 1d)
        {
            projection.SemiMajor = a;
            projection.InverseFlattening = inverseFlattening;
        }

        if (!text.Contains("PROJCS", StringComparison.OrdinalIgnoreCase))
        {
            projection.Kind = ProjectionKind.Geographic;
            return projection;
        }

        // 投影方式
        var projectionName = Regex.Match(text, "(?i)PROJECTION\\s*\\[\\s*\"([^\"]*)\"").Groups[1].Value;
        var projCsName = Regex.Match(text, "(?i)PROJCS\\s*\\[\\s*\"([^\"]*)\"").Groups[1].Value;
        var both = projectionName + " " + projCsName;

        var isWebMercator = both.Contains("Web_Mercator", StringComparison.OrdinalIgnoreCase)
                            || both.Contains("Mercator_Auxiliary_Sphere", StringComparison.OrdinalIgnoreCase)
                            || both.Contains("Pseudo-Mercator", StringComparison.OrdinalIgnoreCase)
                            || both.Contains("3857", StringComparison.OrdinalIgnoreCase)
                            || both.Contains("900913", StringComparison.OrdinalIgnoreCase);

        var isTransverseMercator = both.Contains("Transverse_Mercator", StringComparison.OrdinalIgnoreCase)
                                   || both.Contains("Gauss_Kruger", StringComparison.OrdinalIgnoreCase)
                                   || both.Contains("Gauss-Kruger", StringComparison.OrdinalIgnoreCase)
                                   || both.Contains("UTM", StringComparison.OrdinalIgnoreCase);
        var isUtm = both.Contains("UTM", StringComparison.OrdinalIgnoreCase);

        if (isWebMercator && !isTransverseMercator)
        {
            projection.Kind = ProjectionKind.WebMercator;
            return projection;
        }

        if (!isTransverseMercator)
        {
            // 兰伯特、阿尔伯斯、摩尔威德等未实现的投影：标记为 Unknown，
            // 由读取器抛出说明性异常，避免米制坐标被当作经纬度静默显示到错误位置
            projection.Kind = ProjectionKind.Unknown;
            return projection;
        }

        projection.Kind = ProjectionKind.TransverseMercator;
        // UTM 的默认比例因子为 0.9996；高斯-克吕格（中国）通常为 1.0
        projection.ScaleFactor = GetParameter(text, "Scale_Factor", isUtm ? 0.9996d : 1d);
        projection.FalseEasting = GetParameter(text, "False_Easting", 500000d);
        projection.FalseNorthing = GetParameter(text, "False_Northing", 0d);

        var central = GetParameter(text, "Central_Meridian", double.NaN);
        if (double.IsNaN(central))
            central = InferCentralMeridian(both, isUtm);
        projection.CentralMeridianDeg = central;

        // 无法确定中央经线时按 Unknown 处理，避免坐标被错误解读
        if (double.IsNaN(central))
            projection.Kind = ProjectionKind.Unknown;
        return projection;
    }

    /// <summary>把源坐标（X=东向、Y=北向）转换为 WGS84 经纬度。</summary>
    public GeoPoint ToWgs84(double x, double y)
    {
        switch (Kind)
        {
            case ProjectionKind.WebMercator:
                return CoordinateConverter.WebMercatorToWgs84(x, y);

            case ProjectionKind.TransverseMercator:
                return InverseTransverseMercator(x, y);

            case ProjectionKind.Unknown:
                throw new NotSupportedException(
                    "Shapefile 的 .prj 使用了暂不支持的投影；请先用 GDAL/QGIS 重投影为 WGS84，" +
                    "或通过 GlobeLayerLoadOptions.SourceCoordinateSystem 显式指定坐标系");

            default:
            {
                // 地理坐标：绝大多数 Shapefile 为 X=经度、Y=纬度
                var latitude = y;
                var longitude = x;
                if (Math.Abs(latitude) > 90d && Math.Abs(longitude) <= 90d)
                    (latitude, longitude) = (longitude, latitude);
                return new GeoPoint(MathUtil.Clamp(latitude, -90d, 90d),
                    MathUtil.NormalizeLongitude(longitude));
            }
        }
    }

    /// <summary>创建一个横轴墨卡托投影配置（用于 GeoTIFF 的 UTM / 高斯-克吕格 GeoKey）。</summary>
    internal static ShapefileProjection CreateTransverseMercator(double centralMeridian, double scaleFactor,
        double falseEasting, double falseNorthing, double semiMajor = 6378137d,
        double inverseFlattening = 298.257223563d) => new()
    {
        Kind = ProjectionKind.TransverseMercator,
        CentralMeridianDeg = centralMeridian,
        ScaleFactor = scaleFactor,
        FalseEasting = falseEasting,
        FalseNorthing = falseNorthing,
        SemiMajor = semiMajor,
        InverseFlattening = inverseFlattening
    };

    /// <summary>把 WGS84 经纬度正投影为源坐标（X=东向、Y=北向），用于栅格重投影采样。</summary>
    public (double X, double Y) FromWgs84(double latitude, double longitude)
    {
        switch (Kind)
        {
            case ProjectionKind.WebMercator:
                return CoordinateConverter.Wgs84ToWebMercator(latitude, longitude);

            case ProjectionKind.TransverseMercator:
                return ForwardTransverseMercator(latitude, longitude);

            default:
                return (longitude, latitude);
        }
    }

    /// <summary>横轴墨卡托正算（Snyder 级数）。</summary>
    private (double X, double Y) ForwardTransverseMercator(double latitude, double longitude)
    {
        if (double.IsNaN(CentralMeridianDeg))
            return (longitude, latitude);

        var a = SemiMajor;
        var f = 1d / InverseFlattening;
        var e2 = 2d * f - f * f;
        var ePrime2 = e2 / (1d - e2);
        var phi = latitude * DegToRad;
        var lambda = longitude * DegToRad;
        var lambda0 = CentralMeridianDeg * DegToRad;
        var sinPhi = Math.Sin(phi);
        var cosPhi = Math.Cos(phi);
        var tanPhi = Math.Tan(phi);
        var k0 = ScaleFactor <= 0d ? 1d : ScaleFactor;

        var n = a / Math.Sqrt(1d - e2 * sinPhi * sinPhi);
        var t = tanPhi * tanPhi;
        var c = ePrime2 * cosPhi * cosPhi;
        var aTerm = (lambda - lambda0) * cosPhi;

        var m = a * ((1d - e2 / 4d - 3d * e2 * e2 / 64d - 5d * e2 * e2 * e2 / 256d) * phi
                     - (3d * e2 / 8d + 3d * e2 * e2 / 32d + 45d * e2 * e2 * e2 / 1024d) * Math.Sin(2d * phi)
                     + (15d * e2 * e2 / 256d + 45d * e2 * e2 * e2 / 1024d) * Math.Sin(4d * phi)
                     - (35d * e2 * e2 * e2 / 3072d) * Math.Sin(6d * phi));

        var x = k0 * n * (aTerm
                          + (1d - t + c) * Math.Pow(aTerm, 3) / 6d
                          + (5d - 18d * t + t * t + 72d * c - 58d * ePrime2) * Math.Pow(aTerm, 5) / 120d)
                + FalseEasting;

        var y = k0 * (m + n * tanPhi * (aTerm * aTerm / 2d
                                        + (5d - t + 9d * c + 4d * c * c) * Math.Pow(aTerm, 4) / 24d
                                        + (61d - 58d * t + t * t + 600d * c - 330d * ePrime2) *
                                        Math.Pow(aTerm, 6) / 720d))
                + FalseNorthing;

        return (x, y);
    }

    /// <summary>从 UTM / Gauss-Kruger 名称推断中央经线。</summary>
    private static double InferCentralMeridian(string name, bool isUtm)
    {
        var match = Regex.Match(name, "(?i)zone[_\\s-]*(\\d{1,2})");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var zone))
            return double.NaN;

        if (isUtm)
            return zone * 6d - 183d;

        // 中国高斯-克吕格 6 度带（13-23）与 3 度带（25-45）的带号同样写作 Zone NN，
        // 通过名称中的 6 degree 标记区分：6 度带中央经线 = 带号 × 6 - 3，3 度带 = 带号 × 3
        if (name.Contains("6_Degree", StringComparison.OrdinalIgnoreCase)
            || name.Contains("6-degree", StringComparison.OrdinalIgnoreCase)
            || name.Contains("6 degree", StringComparison.OrdinalIgnoreCase)
            || name.Contains("6度带", StringComparison.OrdinalIgnoreCase))
            return zone * 6d - 3d;

        return zone * 3d;
    }

    /// <summary>从 WKT 读取 PARAMETER["name",value]。</summary>
    private static double GetParameter(string wkt, string name, double fallback)
    {
        var match = Regex.Match(wkt,
            "(?i)PARAMETER\\s*\\[\\s*\"" + Regex.Escape(name) + "\"\\s*,\\s*([-+0-9.eE]+)");
        if (!match.Success)
            return fallback;
        return double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
            out var value)
            ? value
            : fallback;
    }

    /// <summary>横轴墨卡托反算（Snyder 级数），适用于 UTM 与高斯-克吕格。</summary>
    /// <remarks>公式来源：USGS Professional Paper 1395 (Snyder, 1987)，美国政府出版物（公共领域）。</remarks>
    private GeoPoint InverseTransverseMercator(double easting, double northing)
    {
        if (double.IsNaN(CentralMeridianDeg))
            throw new NotSupportedException("投影缺少中央经线，无法反算坐标；请重投影或显式指定坐标系");

        var a = SemiMajor;
        var f = 1d / InverseFlattening;
        var e2 = 2d * f - f * f;
        var ePrime2 = e2 / (1d - e2);

        var x = easting - FalseEasting;
        var y = northing - FalseNorthing;
        var k0 = ScaleFactor <= 0d ? 1d : ScaleFactor;

        var m = y / k0;
        var mu = m / (a * (1d - e2 / 4d - 3d * e2 * e2 / 64d - 5d * e2 * e2 * e2 / 256d));

        var e1 = (1d - Math.Sqrt(1d - e2)) / (1d + Math.Sqrt(1d - e2));
        var phi1 = mu
                   + (3d * e1 / 2d - 27d * e1 * e1 * e1 / 32d) * Math.Sin(2d * mu)
                   + (21d * e1 * e1 / 16d - 55d * e1 * e1 * e1 * e1 / 32d) * Math.Sin(4d * mu)
                   + (151d * e1 * e1 * e1 / 96d) * Math.Sin(6d * mu)
                   + (1097d * e1 * e1 * e1 * e1 / 512d) * Math.Sin(8d * mu);

        var sinPhi1 = Math.Sin(phi1);
        var cosPhi1 = Math.Cos(phi1);
        var tanPhi1 = Math.Tan(phi1);

        var c1 = ePrime2 * cosPhi1 * cosPhi1;
        var t1 = tanPhi1 * tanPhi1;
        var n1 = a / Math.Sqrt(1d - e2 * sinPhi1 * sinPhi1);
        var r1 = a * (1d - e2) / Math.Pow(1d - e2 * sinPhi1 * sinPhi1, 1.5d);
        var d = x / (n1 * k0);

        var latitude = phi1 - (n1 * tanPhi1 / r1) *
            (d * d / 2d
             - (5d + 3d * t1 + 10d * c1 - 4d * c1 * c1 - 9d * ePrime2) * Math.Pow(d, 4) / 24d
             + (61d + 90d * t1 + 298d * c1 + 45d * t1 * t1 - 252d * ePrime2 - 3d * c1 * c1) *
             Math.Pow(d, 6) / 720d);

        var longitude = CentralMeridianDeg * DegToRad +
            (d
             - (1d + 2d * t1 + c1) * Math.Pow(d, 3) / 6d
             + (5d - 2d * c1 + 28d * t1 - 3d * c1 * c1 + 8d * ePrime2 + 24d * t1 * t1) *
             Math.Pow(d, 5) / 120d) / cosPhi1;

        return new GeoPoint(MathUtil.Clamp(latitude * RadToDeg, -90d, 90d),
            MathUtil.NormalizeLongitude(longitude * RadToDeg));
    }
}
