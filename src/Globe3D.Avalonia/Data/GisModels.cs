using System.Text;
using Avalonia.Media;

namespace Globe3D.Avalonia;

/// <summary>图层可加载的数据格式。</summary>
public enum GlobeDataFormat
{
    /// <summary>按扩展名自动识别。</summary>
    Auto = 0,

    /// <summary>GeoJSON（RFC 7946，.geojson / .json）。</summary>
    GeoJson = 1,

    /// <summary>Google KML（.kml）。</summary>
    Kml = 2,

    /// <summary>Google KMZ（.kmz，压缩包内的 KML）。</summary>
    Kmz = 3,

    /// <summary>GPS 交换格式（.gpx）：航点、航线、轨迹。</summary>
    Gpx = 4,

    /// <summary>ESRI Shapefile（.shp，可配套 .dbf / .prj / .cpg）。</summary>
    Shapefile = 5,

    /// <summary>经纬度点表（.csv / .txt）：lon,lat[,name] 列。</summary>
    Csv = 6,

    /// <summary>经纬度点表 JSON 数组：<c>[{"lon":116,"lat":39,"name":"北京"}]</c>。</summary>
    JsonPoints = 7,

    /// <summary>GeoTIFF 栅格（.tif / .tiff）。</summary>
    GeoTiff = 8,

    /// <summary>带坐标配准文件的普通图像（.png / .jpg / .bmp + .pgw / .jgw / .wld 等）。</summary>
    WorldFileImage = 9,

    /// <summary>ESRI ASCII Grid 栅格（.asc）。</summary>
    AsciiGrid = 10
}

/// <summary>GIS 矢量几何基类（坐标为 WGS84 经纬度）。</summary>
public abstract class GisGeometry
{
    /// <summary>几何包含的顶点总数。</summary>
    public abstract int PointCount { get; }
}

/// <summary>点 / 多点几何。</summary>
public sealed class GisPointGeometry : GisGeometry
{
    public GisPointGeometry(IReadOnlyList<GeoPoint> points)
    {
        Points = points;
    }

    /// <summary>点集合（多点可能有多个）。</summary>
    public IReadOnlyList<GeoPoint> Points { get; }

    public override int PointCount => Points.Count;
}

/// <summary>线 / 多线几何。</summary>
public sealed class GisLineStringGeometry : GisGeometry
{
    public GisLineStringGeometry(IReadOnlyList<IReadOnlyList<GeoPoint>> lines)
    {
        Lines = lines;
    }

    /// <summary>路径集合，每个路径是一条折线。</summary>
    public IReadOnlyList<IReadOnlyList<GeoPoint>> Lines { get; }

    public override int PointCount
    {
        get
        {
            var total = 0;
            foreach (var line in Lines)
                total += line.Count;
            return total;
        }
    }
}

/// <summary>
/// 面 / 多面几何。<see cref="Polygons"/> 的每个元素是一个多边形，
/// 多边形内第一个环为外环，其余为内环（孔洞）。
/// </summary>
public sealed class GisPolygonGeometry : GisGeometry
{
    public GisPolygonGeometry(IReadOnlyList<IReadOnlyList<IReadOnlyList<GeoPoint>>> polygons)
    {
        Polygons = polygons;
    }

    /// <summary>[多边形][环][顶点] 三层结构。</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<GeoPoint>>> Polygons { get; }

    public override int PointCount
    {
        get
        {
            var total = 0;
            foreach (var polygon in Polygons)
            {
                foreach (var ring in polygon)
                    total += ring.Count;
            }

            return total;
        }
    }
}

/// <summary>几何集合（GeoJSON GeometryCollection / KML MultiGeometry）。</summary>
public sealed class GisCompoundGeometry : GisGeometry
{
    public GisCompoundGeometry(IReadOnlyList<GisGeometry> geometries)
    {
        Geometries = geometries;
    }

    public IReadOnlyList<GisGeometry> Geometries { get; }

    public override int PointCount
    {
        get
        {
            var total = 0;
            foreach (var geometry in Geometries)
                total += geometry.PointCount;
            return total;
        }
    }
}

/// <summary>一个 GIS 要素：几何 + 属性。</summary>
public sealed class GisFeature
{
    public GisFeature(GisGeometry geometry, IReadOnlyDictionary<string, string?>? properties = null,
        string? name = null)
    {
        Geometry = geometry;
        Properties = properties ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Name = name;
    }

    /// <summary>几何。</summary>
    public GisGeometry Geometry { get; }

    /// <summary>属性表（键不区分大小写）。</summary>
    public IReadOnlyDictionary<string, string?> Properties { get; }

    /// <summary>要素名称（KML/GPX 的 name、属性表中的 name 字段等）。</summary>
    public string? Name { get; }
}

/// <summary>
/// 矢量数据加载样式。点要素生成标记点，线与面生成矢量图形；
/// 属性为 null 的类型不参与绘制（例如只想显示面时把 <see cref="PointFill"/> 设为 null）。
/// </summary>
public sealed class GlobeLayerStyle
{
    /// <summary>点要素的填充画刷；null 时不绘制点。</summary>
    public IBrush? PointFill { get; set; } = new SolidColorBrush(Color.FromRgb(255, 111, 51));

    /// <summary>点要素的描边画刷。</summary>
    public IBrush PointStroke { get; set; } = Brushes.White;

    /// <summary>点要素尺寸（像素）。</summary>
    public double PointSize { get; set; } = 9d;

    /// <summary>点要素形状。</summary>
    public MarkerShape PointShape { get; set; } = MarkerShape.Circle;

    /// <summary>点要素是否显示名称标签。</summary>
    public bool ShowPointLabels { get; set; } = true;

    /// <summary>线要素描边画刷；null 时不绘制线。</summary>
    public IBrush? LineStroke { get; set; } = new SolidColorBrush(Color.FromRgb(64, 196, 255));

    /// <summary>线要素线宽（像素）。</summary>
    public double LineThickness { get; set; } = 1.5d;

    /// <summary>线要素虚线样式；null 为实线。</summary>
    public IDashStyle? LineDashStyle { get; set; }

    /// <summary>面要素填充画刷；null 表示镂空（只画面轮廓）。</summary>
    public IBrush? PolygonFill { get; set; } = new SolidColorBrush(Color.FromArgb(64, 64, 196, 255));

    /// <summary>面要素外环描边画刷；null 表示不描边。</summary>
    public IBrush? PolygonStroke { get; set; } = new SolidColorBrush(Color.FromRgb(64, 196, 255));

    /// <summary>面要素线宽（像素）。</summary>
    public double PolygonThickness { get; set; } = 1.5d;

    /// <summary>面要素虚线样式；null 为实线。</summary>
    public IDashStyle? PolygonDashStyle { get; set; }

    /// <summary>
    /// 用于显示标签/名称的属性名；为空时依次尝试 name/NAME/Name/title/TITLE 字段。
    /// 找到的文本会写入标记点 Label 与矢量图形 Label。
    /// </summary>
    public string? LabelProperty { get; set; }
}

/// <summary>矢量数据加载选项。</summary>
public sealed class GlobeLayerLoadOptions
{
    /// <summary>图层名称；为空时使用文件名。</summary>
    public string? Name { get; set; }

    /// <summary>
    /// 源数据坐标系。默认 <see cref="CoordinateSystem.Unknown"/> 表示自动识别
    /// （Shapefile 读取 .prj，其余格式按 WGS84；可在需要时显式指定 GCJ-02 / BD-09）。
    /// </summary>
    public CoordinateSystem SourceCoordinateSystem { get; set; } = CoordinateSystem.Unknown;

    /// <summary>是否把属性表保存到元素的 <c>Tag</c>（类型为字典）。</summary>
    public bool KeepAttributes { get; set; } = true;

    /// <summary>最多加载的要素数量，超过后截断，防止超大文件耗尽内存。</summary>
    public int MaxFeatures { get; set; } = 50_000;

    /// <summary>绘制样式。</summary>
    public GlobeLayerStyle Style { get; set; } = new();

    /// <summary>文本编码（CSV 等无声明文件格式使用）；为空时按 UTF-8 读取，失败则回退系统默认编码。</summary>
    public Encoding? Encoding { get; set; }
}

/// <summary>栅格数据加载选项。</summary>
public sealed class GeoRasterLoadOptions
{
    /// <summary>源数据坐标系；默认自动识别（GeoTIFF 根据 GeoKeys / .prj 推断，一般为 WGS84）。</summary>
    public CoordinateSystem SourceCoordinateSystem { get; set; } = CoordinateSystem.Unknown;

    /// <summary>
    /// 单波段/灰度数据的最大显示像素数（长边）。原始栅格更大时按面积采样缩小，
    /// 避免一次性载入数亿像素；0 表示不限制。
    /// </summary>
    public int MaxSize { get; set; } = 4096;

    /// <summary>波段映射：把灰度或单波段数值拉伸为颜色时使用的色带。</summary>
    public GeoRasterColorRamp ColorRamp { get; set; } = GeoRasterColorRamp.Gray;

    /// <summary>数值拉伸方式。</summary>
    public GeoRasterStretch Stretch { get; set; } = GeoRasterStretch.MinMax;
}

/// <summary>栅格色带。</summary>
public enum GeoRasterColorRamp
{
    /// <summary>灰度。</summary>
    Gray,

    /// <summary>地形色带（低→绿→黄→棕→白）。</summary>
    Terrain,

    /// <summary>蓝→青→绿→黄→红。</summary>
    Jet,

    /// <summary>深蓝→蓝→白→红。</summary>
    CoolWarm
}

/// <summary>栅格数值拉伸方式。</summary>
public enum GeoRasterStretch
{
    /// <summary>按有效值的最小/最大值线性拉伸。</summary>
    MinMax,

    /// <summary>按 2%-98% 分位数拉伸，抑制极值影响。</summary>
    Percentile,

    /// <summary>不做拉伸（0-255 或 0-65535 直接归一化）。</summary>
    None
}
