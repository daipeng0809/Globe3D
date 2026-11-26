namespace Globe3D.Avalonia;

/// <summary>
/// 栅格地理变换：描述像素坐标与地理坐标之间的对应关系。
/// 支持 WGS84 经纬度与 Web 墨卡托两种坐标体系（其它投影在读取阶段已重投影为 WGS84）。
/// </summary>
public sealed class GeoRasterTransform
{
    public GeoRasterTransform(double originX, double originY, double pixelWidth, double pixelHeight,
        CoordinateSystem coordinateSystem)
    {
        if (pixelWidth == 0d || pixelHeight == 0d)
            throw new ArgumentException("像素大小不能为 0");

        OriginX = originX;
        OriginY = originY;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        CoordinateSystem = coordinateSystem is CoordinateSystem.WebMercator
            ? CoordinateSystem.WebMercator
            : CoordinateSystem.Wgs84;
    }

    /// <summary>图像左上角外边界在源坐标系中的 X（经纬度为经度，墨卡托为米）。</summary>
    public double OriginX { get; }

    /// <summary>图像左上角外边界在源坐标系中的 Y（经纬度为纬度，墨卡托为米）。</summary>
    public double OriginY { get; }

    /// <summary>单个像素在 X 方向的跨度（源坐标系单位）。</summary>
    public double PixelWidth { get; }

    /// <summary>单个像素在 Y 方向的跨度，通常为负值（图像行号向下增长）。</summary>
    public double PixelHeight { get; }

    /// <summary>源坐标系。</summary>
    public CoordinateSystem CoordinateSystem { get; }

    /// <summary>把经纬度换算为连续像素坐标（0.5 为第一个像素中心）；超出范围时返回 false。</summary>
    public bool TryToPixel(double longitude, double latitude, int width, int height,
        out double pixelX, out double pixelY)
    {
        if (CoordinateSystem == CoordinateSystem.WebMercator)
        {
            var (mx, my) = CoordinateConverter.Wgs84ToWebMercator(latitude, longitude);
            pixelY = (my - OriginY) / PixelHeight;
            if (pixelY < -0.5d || pixelY > height + 0.5d)
            {
                pixelX = 0d;
                return false;
            }

            // 跨 ±180° 的墨卡托栅格原点可能被展开到 170..190 这类区间：
            // 与 WGS84 分支一样依次尝试经度、经度 +360、经度 −360
            pixelX = (mx - OriginX) / PixelWidth;
            if (pixelX >= -0.5d && pixelX <= width + 0.5d)
                return true;

            var worldWidth = 2d * Math.PI * GeoMath.EarthRadius;
            pixelX = (mx + worldWidth - OriginX) / PixelWidth;
            if (pixelX >= -0.5d && pixelX <= width + 0.5d)
                return true;

            pixelX = (mx - worldWidth - OriginX) / PixelWidth;
            return pixelX >= -0.5d && pixelX <= width + 0.5d;
        }

        pixelY = (latitude - OriginY) / PixelHeight;
        if (pixelY < -0.5d || pixelY > height + 0.5d)
        {
            pixelX = 0d;
            return false;
        }

        // 跨 ±180° 的栅格原点可能被展开到 170..190 这类区间：采样时依次尝试 lon、lon+360、lon-360
        pixelX = (longitude - OriginX) / PixelWidth;
        if (pixelX >= -0.5d && pixelX <= width + 0.5d)
            return true;

        pixelX = (longitude + 360d - OriginX) / PixelWidth;
        if (pixelX >= -0.5d && pixelX <= width + 0.5d)
            return true;

        pixelX = (longitude - 360d - OriginX) / PixelWidth;
        return pixelX >= -0.5d && pixelX <= width + 0.5d;
    }

    /// <summary>把连续像素坐标换算为经纬度。</summary>
    public GeoPoint PixelToGeo(double pixelX, double pixelY)
    {
        var x = OriginX + pixelX * PixelWidth;
        var y = OriginY + pixelY * PixelHeight;
        if (CoordinateSystem == CoordinateSystem.WebMercator)
        {
            var point = CoordinateConverter.WebMercatorToWgs84(x, y);
            return new GeoPoint(point.Latitude, point.Longitude);
        }

        return new GeoPoint(y, x);
    }
}

/// <summary>
/// 已解码的地理栅格：RGBA8888 像素（非预乘 alpha，NODATA 区域 alpha 为 0）+ 地理范围。
/// </summary>
public sealed class GeoRaster
{
    public GeoRaster(int width, int height, byte[] pixels, GeoRasterTransform transform)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "栅格尺寸必须大于 0");

        var requiredBytes = (long)width * height * 4;
        if (pixels == null || pixels.Length < requiredBytes)
            throw new ArgumentException("像素缓冲区长度不足", nameof(pixels));

        Width = width;
        Height = height;
        Pixels = pixels;
        Transform = transform ?? throw new ArgumentNullException(nameof(transform));
        Bounds = ComputeBounds();
        HasAlpha = ComputeHasAlpha();
    }

    /// <summary>像素宽度。</summary>
    public int Width { get; }

    /// <summary>像素高度。</summary>
    public int Height { get; }

    /// <summary>RGBA8888 像素数据，长度 = Width × Height × 4。</summary>
    public byte[] Pixels { get; }

    /// <summary>地理变换。</summary>
    public GeoRasterTransform Transform { get; }

    /// <summary>栅格覆盖的 WGS84 经纬度范围。</summary>
    public GeoBounds Bounds { get; }

    /// <summary>是否包含非全不透明像素（含 NODATA/透明区域）。</summary>
    public bool HasAlpha { get; }

    /// <summary>读取指定像素的 RGBA。越界返回全透明。</summary>
    public (byte R, byte G, byte B, byte A) GetPixel(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height)
            return (0, 0, 0, 0);
        var offset = (y * Width + x) * 4;
        return (Pixels[offset], Pixels[offset + 1], Pixels[offset + 2], Pixels[offset + 3]);
    }

    /// <summary>
    /// 按经纬度双线性采样。坐标落在栅格外或 alpha 为 0 时返回 false。
    /// </summary>
    public bool TrySample(double longitude, double latitude, out byte r, out byte g, out byte b, out byte a)
    {
        r = g = b = a = 0;
        if (!Transform.TryToPixel(longitude, latitude, Width, Height, out var fx, out var fy))
            return false;

        // 连续坐标 → 像素索引（减 0.5 后取整为最近像素，交错为四个邻点）
        var x0 = (int)Math.Floor(fx - 0.5d);
        var y0 = (int)Math.Floor(fy - 0.5d);
        var tx = fx - 0.5d - x0;
        var ty = fy - 0.5d - y0;

        double totalWeight = 0d, red = 0d, green = 0d, blue = 0d, alpha = 0d;
        for (var dy = 0; dy <= 1; dy++)
        {
            for (var dx = 0; dx <= 1; dx++)
            {
                var px = x0 + dx;
                var py = y0 + dy;
                if (px < 0 || py < 0 || px >= Width || py >= Height)
                    continue;

                var weight = (dx == 0 ? 1d - tx : tx) * (dy == 0 ? 1d - ty : ty);
                if (weight <= 0d)
                    continue;

                var offset = (py * Width + px) * 4;
                var sampleAlpha = Pixels[offset + 3] / 255d;
                totalWeight += weight;
                red += Pixels[offset] * weight * sampleAlpha;
                green += Pixels[offset + 1] * weight * sampleAlpha;
                blue += Pixels[offset + 2] * weight * sampleAlpha;
                alpha += sampleAlpha * weight;
            }
        }

        if (totalWeight <= 0d || alpha <= 0.0001d)
            return false;

        // 颜色通道按 alpha 加权还原为非预乘值
        r = (byte)Math.Clamp(red / alpha, 0d, 255d);
        g = (byte)Math.Clamp(green / alpha, 0d, 255d);
        b = (byte)Math.Clamp(blue / alpha, 0d, 255d);
        a = (byte)Math.Clamp(alpha / totalWeight * 255d, 0d, 255d);
        return true;
    }

    private GeoBounds ComputeBounds()
    {
        Span<(double X, double Y)> corners = stackalloc (double, double)[]
        {
            (0d, 0d), (Width, 0d), (0d, Height), (Width, Height)
        };

        double west = double.MaxValue, east = double.MinValue;
        double south = double.MaxValue, north = double.MinValue;

        foreach (var (x, y) in corners)
        {
            var geo = Transform.PixelToGeo(x, y);

            // PixelToGeo 返回连续经度（跨 ±180° 的栅格会得到 170..190 这类区间），
            // 直接取极值即可。不能再按 ±180° 折叠：经度跨度超过 180° 时会把矩形
            // 折成数据区的补集，瓦片交集判断全部失败，底图也会被误剔除
            west = Math.Min(west, geo.Longitude);
            east = Math.Max(east, geo.Longitude);
            south = Math.Min(south, geo.Latitude);
            north = Math.Max(north, geo.Latitude);
        }

        return new GeoBounds(west, MathUtil.Clamp(south, -90d, 90d),
            east, MathUtil.Clamp(north, -90d, 90d));
    }

    private bool ComputeHasAlpha()
    {
        for (var i = 3; i < Pixels.Length; i += 4)
        {
            if (Pixels[i] != 255)
                return true;
        }

        return false;
    }
}

/// <summary>
/// 栅格图层：叠加在影像底图之上的地理栅格（GeoTIFF / 配准图像 / ASCII Grid）。
/// 支持整体显示隐藏与透明度，NODATA 区域自动透明以露出底图。
/// </summary>
public sealed class GlobeRasterLayer : System.ComponentModel.INotifyPropertyChanged
{
    private string _name = string.Empty;
    private bool _isVisible = true;
    private double _opacity = 1d;
    private GeoRaster? _raster;

    public GlobeRasterLayer()
    {
    }

    public GlobeRasterLayer(GeoRaster raster, string? name = null)
    {
        _raster = raster;
        _name = name ?? "Raster";
    }

    /// <summary>图层名称。</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (string.Equals(_name, value, StringComparison.Ordinal))
                return;
            _name = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Name)));
        }
    }

    /// <summary>是否可见。</summary>
    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value)
                return;
            _isVisible = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsVisible)));
        }
    }

    /// <summary>叠加不透明度（0-1），1 表示按栅格自身 alpha 完全覆盖底图。</summary>
    public double Opacity
    {
        get => _opacity;
        set
        {
            var clamped = Math.Clamp(value, 0d, 1d);
            if (Math.Abs(_opacity - clamped) < 1e-6d)
                return;
            _opacity = clamped;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Opacity)));
        }
    }

    /// <summary>栅格数据。</summary>
    public GeoRaster? Raster
    {
        get => _raster;
        set
        {
            if (ReferenceEquals(_raster, value))
                return;
            _raster = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Raster)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public override string ToString() => string.IsNullOrEmpty(Name) ? "RasterLayer" : Name;
}
