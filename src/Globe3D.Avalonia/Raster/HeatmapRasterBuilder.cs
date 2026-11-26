// 热力图密度场与色带映射为本项目自有实现，不依赖第三方地图或热力图库。
namespace Globe3D.Avalonia;

/// <summary>热力图数据点：地理位置 + 权重（权重越大，密度贡献越高）。</summary>
public readonly struct HeatmapPoint
{
    public HeatmapPoint(GeoPoint position, double weight = 1d)
    {
        Position = position;
        Weight = weight;
    }

    /// <summary>地理位置（只使用经纬度，海拔不参与计算）。</summary>
    public GeoPoint Position { get; }

    /// <summary>权重，默认 1；非有限值或非正数的点在生成时被忽略。</summary>
    public double Weight { get; }
}

/// <summary>热力图栅格生成选项。</summary>
public sealed class HeatmapRasterOptions
{
    /// <summary>
    /// 单点影响半径（Web 墨卡托米，默认 20 km）。地面距离约为该值乘 cos(纬度)，
    /// 高纬度地区热力范围在地面上会更小。
    /// </summary>
    public double RadiusMeters { get; set; } = 20_000d;

    /// <summary>
    /// 密度网格像元边长（Web 墨卡托米，默认 1 km）。数据范围很大时实际像元会被
    /// <see cref="MaxDimension"/> 与总像元数上限自动放大，避免生成超大位图。
    /// </summary>
    public double CellSizeMeters { get; set; } = 1_000d;

    /// <summary>
    /// 输出栅格长边上限（像素），默认 2048，取值会被限制在 32-4096；
    /// 总像元数另有 800 万上限，超出时像元自动放大。
    /// </summary>
    public int MaxDimension { get; set; } = 2_048;

    /// <summary>密度场平滑次数（3×3 高斯核，水平/垂直各一遍），默认 2；0 表示不平滑。</summary>
    public int SmoothPasses { get; set; } = 2;

    /// <summary>
    /// 密度归一化上限（原始权重累加值）。null 或非正数表示按数据峰值自动归一化，
    /// 需要跨图层/跨时间对比时显式指定。
    /// </summary>
    public double? MaxDensity { get; set; }

    /// <summary>最低显示密度（归一化 0-1），低于该值的像元保持透明，默认 0.02。</summary>
    public double MinDensity { get; set; } = 0.02d;

    /// <summary>密度峰值处的最大不透明度（0-1），默认 0.85。</summary>
    public double Opacity { get; set; } = 0.85d;

    /// <summary>色带，默认 <see cref="GeoRasterColorRamp.Jet"/>（蓝→青→绿→黄→红）。</summary>
    public GeoRasterColorRamp ColorRamp { get; set; } = GeoRasterColorRamp.Jet;
}

/// <summary>
/// 点数据热力图栅格生成器：把带权重的点按影响半径栅格化为 Web 墨卡托密度场，
/// 平滑后经色带映射为 RGBA 栅格，包装成 <see cref="GlobeRasterLayer"/> 加入
/// <see cref="GlobeView.RasterLayers"/>（或直接调用 <c>GlobeView.AddHeatmapLayer</c>）叠加显示。
/// </summary>
/// <remarks>
/// 纯 CPU 实现：数据或参数变化时重新生成并赋给 <see cref="GlobeRasterLayer.Raster"/> 即可刷新，
/// 显隐与不透明度沿用 <see cref="GlobeRasterLayer"/> 的能力。大数据量建议在线程池调用
/// <see cref="Build(System.Collections.Generic.IEnumerable{HeatmapPoint},HeatmapRasterOptions?)"/>。
/// 数据跨 ±180° 经线时按第一个有效点的经度展开为连续区间（如 170..190），
/// 栅格采样与瓦片剔除都支持 ±360° 平移，因此两侧都能正常显示。
/// </remarks>
public static class HeatmapRasterBuilder
{
    /// <summary>栅格总像元数上限，约束密度场与平滑缓冲的内存占用。</summary>
    private const int MaxCells = 8_000_000;

    /// <summary>
    /// 单点核的像元覆盖面积上限（约 256×256 个像元）：超过时自动放大像元，
    /// 避免大半径 + 小像元时内核循环（半径² 量级）爆炸。
    /// </summary>
    private const int MaxKernelCellsPerPoint = 65_536;

    /// <summary>由覆盖面积上限推导出的半径方向像元上限：√65536 / 2 = 128。</summary>
    private const int MaxKernelRadiusCells = 128;

    /// <summary>由带权重的点生成热力图栅格。</summary>
    /// <exception cref="ArgumentException">没有有效数据点。</exception>
    /// <exception cref="ArgumentOutOfRangeException">半径或像元大小不是正数。</exception>
    public static GeoRaster Build(IEnumerable<HeatmapPoint> points, HeatmapRasterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        options ??= new HeatmapRasterOptions();

        var radius = options.RadiusMeters;
        if (!double.IsFinite(radius) || radius <= 0d)
            throw new ArgumentOutOfRangeException(nameof(options),
                "HeatmapRasterOptions.RadiusMeters 必须为正数。");

        var requestedCellSize = options.CellSizeMeters;
        if (!double.IsFinite(requestedCellSize) || requestedCellSize <= 0d)
            throw new ArgumentOutOfRangeException(nameof(options),
                "HeatmapRasterOptions.CellSizeMeters 必须为正数。");

        var maxDimension = Math.Clamp(options.MaxDimension, 32, 4096);
        var opacity = Math.Clamp(options.Opacity, 0d, 1d);
        var minDensity = Math.Clamp(options.MinDensity, 0d, 0.99d);

        // 1. 投影到 Web 墨卡托。经度围绕第一个有效点展开为连续区间，
        //    避免数据跨 ±180° 时被拉成“整世界”宽度的栅格。
        var projected = new List<(double X, double Y, double Weight)>();
        var referenceLongitude = double.NaN;
        foreach (var point in points)
        {
            var latitude = point.Position.Latitude;
            var longitude = point.Position.Longitude;
            var weight = point.Weight;
            if (!double.IsFinite(latitude) || !double.IsFinite(longitude) ||
                !double.IsFinite(weight) || weight <= 0d)
                continue;

            latitude = MathUtil.Clamp(latitude, -GeoMath.MaxMercatorLatitude, GeoMath.MaxMercatorLatitude);

            // 经度先归一化到 [-180,180)：兼容 0..360 约定与异常大值（% 对 double 是精确的），
            // 并把后续 NormalizeLongitudeDelta 的 while 循环限制在 1 次以内
            longitude %= 360d;
            if (longitude >= 180d)
                longitude -= 360d;
            else if (longitude < -180d)
                longitude += 360d;

            if (double.IsNaN(referenceLongitude))
                referenceLongitude = longitude;
            longitude = referenceLongitude + MathUtil.NormalizeLongitudeDelta(longitude - referenceLongitude);

            var (x, y) = CoordinateConverter.Wgs84ToWebMercator(latitude, longitude);
            projected.Add((x, y, weight));
        }

        if (projected.Count == 0)
            throw new ArgumentException(
                "没有可用的热力图数据点（经纬度与权重必须为有限值，权重需大于 0）。", nameof(points));

        // 2. 数据范围（Web 墨卡托米）。核半径与像元都可能被自动放大，因此按两遍估算：
        //    先粗略估一次像元，再用最终像元重算外扩量
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var (x, y, _) in projected)
        {
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }

        // 3. 数据范围按核半径外扩。核半径取 max(radius, 0.75 像元)，而像元会因 MaxDimension、
        //    总像元数上限与单点核覆盖上限自动放大：先估一次像元再定外扩量，避免边缘的
        //    热力核被栅格边界裁成直边（外扩仅影响显示范围，不影响数据采样）
        var padding = Math.Max(radius, requestedCellSize * 0.75d);
        var (west, east, south, north) = ExpandBounds(minX, maxX, minY, maxY, padding);
        var cellSize = EstimateCellSize(east - west, north - south, requestedCellSize, maxDimension, radius);
        padding = Math.Max(radius, cellSize * 0.75d);
        (west, east, south, north) = ExpandBounds(minX, maxX, minY, maxY, padding);
        cellSize = EstimateCellSize(east - west, north - south, requestedCellSize, maxDimension, radius);

        // 4. 网格尺寸：像元不小于配置值；长边上限、总像元数上限与单点核覆盖上限都会放大像元。
        //    总像元数约束密度场与平滑缓冲的内存（默认 800 万，双精度约 160 MB 峰值）
        var spanX = east - west;
        var spanY = north - south;
        var cellsX = Math.Clamp((int)Math.Ceiling(spanX / cellSize), 2, maxDimension);
        var cellsY = Math.Clamp((int)Math.Ceiling(spanY / cellSize), 2, maxDimension);

        // 5. 把每个点的权重按紧支撑四次核散布到邻近像元
        var kernelRadius = Math.Max(radius, cellSize * 0.75d);
        var kernelRadiusCells = kernelRadius / cellSize;
        if (kernelRadiusCells > MaxKernelRadiusCells + 0.5d)
        {
            // 自动放大后理论上不可达；保留兜底，防止极端浮点参数把单点循环撑到上亿次
            throw new ArgumentOutOfRangeException(nameof(options),
                $"RadiusMeters 相对于 CellSizeMeters 过大：单点核将覆盖超过 {MaxKernelCellsPerPoint} 个像元，请增大 CellSizeMeters。");
        }

        var density = new double[cellsX * cellsY];
        var kernelRadiusSq = kernelRadius * kernelRadius;

        foreach (var (x, y, weight) in projected)
        {
            var gx = (x - west) / cellSize;
            var gy = (north - y) / cellSize; // 栅格第 0 行在北侧，与 GeoRaster 行序一致

            var x0 = Math.Max(0, (int)Math.Floor(gx - kernelRadiusCells) - 1);
            var x1 = Math.Min(cellsX - 1, (int)Math.Ceiling(gx + kernelRadiusCells) + 1);
            var y0 = Math.Max(0, (int)Math.Floor(gy - kernelRadiusCells) - 1);
            var y1 = Math.Min(cellsY - 1, (int)Math.Ceiling(gy + kernelRadiusCells) + 1);

            for (var iy = y0; iy <= y1; iy++)
            {
                var dy = north - (iy + 0.5d) * cellSize - y;
                var row = iy * cellsX;
                for (var ix = x0; ix <= x1; ix++)
                {
                    var dx = west + (ix + 0.5d) * cellSize - x;
                    var distanceSq = dx * dx + dy * dy;
                    if (distanceSq >= kernelRadiusSq)
                        continue;

                    // （1 - (d/r)²)²：中心为 1，边缘平滑收敛到 0
                    var falloff = 1d - distanceSq / kernelRadiusSq;
                    density[row + ix] += weight * falloff * falloff;
                }
            }
        }

        Smooth(density, cellsX, cellsY, Math.Clamp(options.SmoothPasses, 0, 8));

        // 6. 归一化 + 色带映射。峰值以下按比例透明，避免整幅栅格蒙住底图
        var peak = 0d;
        foreach (var value in density)
            peak = Math.Max(peak, value);
        if (options.MaxDensity is > 0d)
            peak = options.MaxDensity.Value;

        var pixels = new byte[density.Length * 4];
        if (peak > 0d)
        {
            for (var i = 0; i < density.Length; i++)
            {
                var t = Math.Clamp(density[i] / peak, 0d, 1d);
                if (t <= minDensity)
                    continue;

                var (r, g, b) = RasterColorizer.RampColor(options.ColorRamp, t);
                var offset = i * 4;
                pixels[offset] = r;
                pixels[offset + 1] = g;
                pixels[offset + 2] = b;
                pixels[offset + 3] = (byte)Math.Round(t * opacity * 255d);
            }
        }

        var transform = new GeoRasterTransform(west, north, cellSize, -cellSize,
            CoordinateSystem.WebMercator);
        return new GeoRaster(cellsX, cellsY, pixels, transform);
    }

    /// <summary>由经纬度点生成热力图栅格，所有点权重为 1。</summary>
    public static GeoRaster Build(IEnumerable<GeoPoint> points, HeatmapRasterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        return Build(ToWeighted(points), options);
    }

    private static IEnumerable<HeatmapPoint> ToWeighted(IEnumerable<GeoPoint> points)
    {
        foreach (var point in points)
            yield return new HeatmapPoint(point);
    }

    /// <summary>由数据范围与核半径得到栅格外边界。</summary>
    private static (double West, double East, double South, double North) ExpandBounds(
        double minX, double maxX, double minY, double maxY, double padding) =>
        (minX - padding, maxX + padding, minY - padding, maxY + padding);

    /// <summary>
    /// 估算像元边长：不小于请求值，并受长边像元数上限、总像元数上限与
    /// 单点核覆盖面积上限（约 256×256）约束。
    /// </summary>
    private static double EstimateCellSize(double spanX, double spanY, double requestedCellSize,
        int maxDimension, double radius)
    {
        var cellSize = Math.Max(requestedCellSize, Math.Max(spanX, spanY) / maxDimension);
        cellSize = Math.Max(cellSize, Math.Sqrt(spanX * spanY / MaxCells));
        cellSize = Math.Max(cellSize, 2d * radius / Math.Sqrt(MaxKernelCellsPerPoint));
        return cellSize;
    }

    /// <summary>可分离 3×3 高斯平滑（水平 + 垂直各一遍算一次）。</summary>
    private static void Smooth(double[] density, int width, int height, int passes)
    {
        if (passes <= 0 || width < 3 || height < 3)
            return;

        var temp = new double[density.Length];
        for (var pass = 0; pass < passes; pass++)
        {
            for (var y = 0; y < height; y++)
            {
                var row = y * width;
                for (var x = 0; x < width; x++)
                {
                    var left = density[row + Math.Max(0, x - 1)];
                    var right = density[row + Math.Min(width - 1, x + 1)];
                    temp[row + x] = (left + 2d * density[row + x] + right) * 0.25d;
                }
            }

            for (var y = 0; y < height; y++)
            {
                var row = y * width;
                var up = Math.Max(0, y - 1) * width;
                var down = Math.Min(height - 1, y + 1) * width;
                for (var x = 0; x < width; x++)
                    density[row + x] = (temp[up + x] + 2d * temp[row + x] + temp[down + x]) * 0.25d;
            }
        }
    }
}
