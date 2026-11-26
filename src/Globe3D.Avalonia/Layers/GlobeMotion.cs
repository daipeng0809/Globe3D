using Avalonia.Media;

namespace Globe3D.Avalonia;

/// <summary>运动图标的朝向模式。</summary>
public enum GlobeMotionOrientation
{
    /// <summary>图标上方对齐线路在屏幕上的走势（三维倾斜、航向旋转时自动跟随）。</summary>
    ScreenTangent,

    /// <summary>图标保持屏幕正上方（不随线路转动，适合帆船/箭头等弱朝向图标）。</summary>
    NorthUp,

    /// <summary>固定角度，使用 <see cref="GlobeMotionElement.FixedRotationDegrees"/>。</summary>
    Fixed
}

/// <summary>运动播放到终点后的行为。</summary>
public enum GlobeMotionLoop
{
    /// <summary>停在终点。</summary>
    None,

    /// <summary>回到起点重新播放。</summary>
    Loop,

    /// <summary>往返播放。</summary>
    PingPong
}

/// <summary>运动图标的渲染后端。</summary>
public enum GlobeMotionRenderMode
{
    /// <summary>按可见运动元素数量自动选择：低于 BillboardThreshold 用叠加层，达到阈值后用 GL billboard。</summary>
    Auto,

    /// <summary>使用 Avalonia 叠加层绘制（任意数量、文字/样式一致性好）。</summary>
    Overlay,

    /// <summary>使用 GL 实例化 billboard（适合大量图标）；平面模式或 GL 未就绪时回退到叠加层。</summary>
    Billboard
}

/// <summary>
/// 沿大圆分段插值的运动路径。点集不可变访问，修改通过 AddPoint/AddPoints/Clear；
/// 累计长度按需重算，可在运行中替换给 <see cref="GlobeMotionElement.Path"/>。
/// </summary>
public sealed class GlobeMotionPath
{
    private const double DegreesToRadians = Math.PI / 180d;
    private const double RadiansToDegrees = 180d / Math.PI;

    private readonly List<GeoPoint> _points = new();
    private double[] _cumulative = [0d];
    private double[] _bearings = [];
    private Vec3[] _unitPoints = [];
    private double _length;
    private bool _dirty = true;

    /// <summary>路径顶点（首尾不重复；Closed 时自动补上闭合段）。</summary>
    public IReadOnlyList<GeoPoint> Points => _points;

    /// <summary>是否闭合（末点回到首点）。</summary>
    public bool Closed
    {
        get => _closed;
        set
        {
            if (_closed == value)
                return;
            _closed = value;
            _dirty = true;
        }
    }

    private bool _closed;

    /// <summary>路径总长度（米），沿大圆分段累加。</summary>
    public double LengthMeters
    {
        get
        {
            EnsureMetrics();
            return _length;
        }
    }

    /// <summary>追加一个顶点。</summary>
    public GlobeMotionPath AddPoint(double latitude, double longitude, double altitude = 0d)
    {
        _points.Add(new GeoPoint(latitude, longitude, altitude));
        _dirty = true;
        return this;
    }

    /// <summary>追加一个顶点。</summary>
    public GlobeMotionPath AddPoint(GeoPoint point)
    {
        _points.Add(point);
        _dirty = true;
        return this;
    }

    /// <summary>批量追加顶点。</summary>
    public GlobeMotionPath AddPoints(IEnumerable<GeoPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        foreach (var point in points)
            _points.Add(point);
        _dirty = true;
        return this;
    }

    /// <summary>清空所有顶点。</summary>
    public void Clear()
    {
        _points.Clear();
        _dirty = true;
    }

    /// <summary>
    /// 按已走距离取位置与当前段的前进方位角（0-360°，正北为 0）。
    /// 距离超出范围时夹到 [0, LengthMeters]；空路径返回 (0,0) 与 0。
    /// </summary>
    public GeoPoint GetPosition(double distanceMeters, out double bearingDegrees)
    {
        EnsureMetrics();

        bearingDegrees = 0d;
        if (_points.Count == 0)
            return default;
        if (_points.Count == 1 || _length <= 1e-9d)
            return _points[0];

        var distance = Math.Clamp(distanceMeters, 0d, _length);
        var segmentCount = _cumulative.Length - 1;

        // 二分定位所在段（段数一般不大，但长轨迹可能有上万点）
        var low = 0;
        var high = segmentCount - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_cumulative[mid] <= distance)
                low = mid;
            else
                high = mid - 1;
        }

        var start = _points[low];
        var end = _points[(low + 1) % _points.Count];
        var segmentLength = _cumulative[low + 1] - _cumulative[low];
        var bearing = _bearings[low];
        bearingDegrees = bearing;

        if (segmentLength <= 1e-9d)
            return start;

        var t = (distance - _cumulative[low]) / segmentLength;
        if (t <= 0d)
            return start;
        if (t >= 1d)
            return end;

        var position = Geodesy.Destination(start, distance - _cumulative[low], bearing);
        var altitude = start.Altitude + (end.Altitude - start.Altitude) * t;
        return new GeoPoint(position.Latitude, position.Longitude, altitude);
    }

    /// <summary>
    /// GL billboard 用的快速采样：沿线段做单位向量归一化线性插值，
    /// 不生成经纬度也不做三角函数，适合大量图标的每帧世界坐标更新。
    /// 到达路径端点时前向点改用反方向的点反射，避免切线退化成零向量。
    /// </summary>
    internal bool TryGetUnitFrame(double distanceMeters, double lookAheadMeters, int direction,
        out Vec3 position, out Vec3 forward, out double altitude)
    {
        EnsureMetrics();

        position = default;
        forward = default;
        altitude = 0d;

        if (_points.Count == 0)
            return false;
        if (_points.Count == 1 || _length <= 1e-9d)
        {
            position = _unitPoints[0];
            forward = position;
            altitude = _points[0].Altitude;
            return true;
        }

        var distance = Math.Clamp(distanceMeters, 0d, _length);
        position = SampleUnit(distance, out var segment, out var t);

        var start = _points[segment];
        var end = _points[(segment + 1) % _points.Count];
        altitude = start.Altitude + (end.Altitude - start.Altitude) * t;

        var lookAhead = Math.Max(0d, lookAheadMeters);
        var aheadDistance = direction >= 0
            ? Math.Min(_length, distance + lookAhead)
            : Math.Max(0d, distance - lookAhead);
        forward = SampleUnit(aheadDistance, out _, out _);

        // 端点处无法再向前采样（Loop=None 播完后进度永久为 1）：前向点与当前位置重合，
        // 顶点着色器会把切线退化成固定角。改用另一侧的点关于当前点反射，保持线路切线方向
        if (lookAhead > 0d && Math.Abs(aheadDistance - distance) < 1e-6d)
        {
            var oppositeDistance = direction >= 0
                ? Math.Max(0d, distance - lookAhead)
                : Math.Min(_length, distance + lookAhead);
            var opposite = SampleUnit(oppositeDistance, out _, out _);
            var reflected = position * 2f - opposite;
            forward = reflected.LengthSquared > 1e-12f ? Vec3.Normalize(reflected) : forward;
        }

        return true;
    }

    private Vec3 SampleUnit(double distance, out int segment, out double t)
    {
        var segmentCount = _cumulative.Length - 1;
        var low = 0;
        var high = segmentCount - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (_cumulative[mid] <= distance)
                low = mid;
            else
                high = mid - 1;
        }

        segment = low;
        var segmentLength = _cumulative[low + 1] - _cumulative[low];
        t = segmentLength <= 1e-9d ? 0d : Math.Clamp((distance - _cumulative[low]) / segmentLength, 0d, 1d);

        var a = _unitPoints[low];
        var b = _unitPoints[(low + 1) % _unitPoints.Length];
        var blended = a * (float)(1d - t) + b * (float)t;
        return blended.LengthSquared > 1e-12f ? Vec3.Normalize(blended) : a;
    }

    private void EnsureMetrics()
    {
        if (!_dirty)
            return;

        var segmentCount = _points.Count < 2
            ? 0
            : _closed ? _points.Count : _points.Count - 1;

        _cumulative = new double[segmentCount + 1];
        _bearings = new double[segmentCount];
        _unitPoints = new Vec3[_points.Count];
        for (var i = 0; i < _points.Count; i++)
        {
            var point = _points[i];
            _unitPoints[i] = GeoMath.LonLatToUnitVector(point.Longitude, point.Latitude);
        }

        var total = 0d;
        for (var i = 0; i < segmentCount; i++)
        {
            var start = _points[i];
            var end = _points[(i + 1) % _points.Count];
            total += Geodesy.Distance(start, end);
            _cumulative[i + 1] = total;
            _bearings[i] = InitialBearing(start, end);
        }

        _length = total;
        _dirty = false;
    }

    /// <summary>大圆初始方位角（度，0-360）。</summary>
    private static double InitialBearing(GeoPoint start, GeoPoint end)
    {
        var lat1 = start.Latitude * DegreesToRadians;
        var lat2 = end.Latitude * DegreesToRadians;
        var deltaLon = MathUtil.NormalizeLongitudeDelta(end.Longitude - start.Longitude) * DegreesToRadians;

        var y = Math.Sin(deltaLon) * Math.Cos(lat2);
        var x = Math.Cos(lat1) * Math.Sin(lat2) -
                Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(deltaLon);
        if (Math.Abs(x) < 1e-12d && Math.Abs(y) < 1e-12d)
            return 0d;

        var degrees = Math.Atan2(y, x) * RadiansToDegrees;
        return (degrees % 360d + 360d) % 360d;
    }
}

/// <summary>
/// 运动元素：路径 + 图标 + 播放状态。进度推进由 <see cref="GlobeView"/> 的动画时钟驱动；
/// 渲染由 <see cref="GlobeView.MotionRenderMode"/> 选择 Avalonia 叠加层或 GL billboard，
/// 元素本身不感知后端。
/// </summary>
/// <remarks>
/// 修改 <see cref="Path"/>、<see cref="Image"/>、<see cref="ImagePath"/>、<see cref="Size"/>、
/// <see cref="Opacity"/>、<see cref="IsVisible"/>、<see cref="Orientation"/> 等样式/路径属性后
/// 需调用 <see cref="GlobeView.Refresh"/>；<see cref="Play"/>/<see cref="Pause"/>/
/// <see cref="Stop"/>/<see cref="Seek"/> 会自动触发重绘与动画时钟。
/// </remarks>
public sealed class GlobeMotionElement
{
    private readonly object _imageLock = new();
    private string? _imagePath;
    private IImage? _loadedImage;
    private bool _imageLoaded;
    private bool _isPlaying;
    private double _progress;
    private int _direction = 1;

    private IImage? _iconCacheImage;
    private double _iconCacheSize = double.NaN;
    private MotionIconBitmap? _iconCacheBitmap;
    private double _iconCacheWidth;
    private double _iconCacheHeight;

    /// <summary>名称（用于调试/诊断）。</summary>
    public string? Name { get; set; }

    /// <summary>运动路径，不能为 null。</summary>
    public GlobeMotionPath Path
    {
        get => _path;
        set => _path = value ?? throw new ArgumentNullException(nameof(value));
    }

    private GlobeMotionPath _path = new();

    /// <summary>自定义图标（优先级高于 <see cref="ImagePath"/>）。</summary>
    public IImage? Image { get; set; }

    /// <summary>
    /// 图标文件路径（png/jpg/jpeg/gif/bmp/webp/svg），首次绘制时按需加载并缓存。
    /// </summary>
    public string? ImagePath
    {
        get => _imagePath;
        set
        {
            if (string.Equals(_imagePath, value, StringComparison.Ordinal))
                return;
            lock (_imageLock)
            {
                _imagePath = value;
                _loadedImage = null;
                _imageLoaded = false;
                ImageError = null;
            }
        }
    }

    /// <summary>图标加载失败的原因（成功时为 null）。</summary>
    public string? ImageError { get; private set; }

    /// <summary>图标最长边的屏幕像素尺寸（等比缩放），默认 32。</summary>
    public double Size { get; set; } = 32d;

    /// <summary>整体不透明度（0-1）。</summary>
    public double Opacity { get; set; } = 1d;

    /// <summary>是否可见。</summary>
    public bool IsVisible { get; set; } = true;

    /// <summary>播放时长（<see cref="SpeedMetersPerSecond"/> 大于 0 时被覆盖）。</summary>
    public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>按速度计算时长（米/秒），大于 0 时覆盖 <see cref="Duration"/>。</summary>
    public double SpeedMetersPerSecond { get; set; }

    /// <summary>播放到终点后的行为。</summary>
    public GlobeMotionLoop Loop { get; set; } = GlobeMotionLoop.None;

    /// <summary>图标朝向模式。</summary>
    public GlobeMotionOrientation Orientation { get; set; } = GlobeMotionOrientation.ScreenTangent;

    /// <summary><see cref="GlobeMotionOrientation.Fixed"/> 使用的屏幕角度（度，顺时针）。</summary>
    public double FixedRotationDegrees { get; set; }

    /// <summary>素材朝向补偿：图标默认“上方”为前进方向，车头朝右的素材设 -90。</summary>
    public double IconForwardOffsetDegrees { get; set; }

    /// <summary>当前进度（0-1）；通过 <see cref="Seek"/> 修改。</summary>
    public double Progress => _progress;

    /// <summary>是否正在播放。</summary>
    public bool IsPlaying => _isPlaying;

    /// <summary>播放进度变化（播放中约每帧一次，回调内不要做重活）。</summary>
    public event EventHandler? ProgressChanged;

    /// <summary>播放到终点（Loop/PingPong 每段结束各触发一次）。</summary>
    public event EventHandler? Completed;

    /// <summary>播放状态变化：Play/Pause/Stop/Seek 或自然结束，用于让控件启停时钟。</summary>
    internal event EventHandler? PlaybackChanged;

    /// <summary>最近一次有效的屏幕旋转角（地平线附近前向投影不可用时沿用）。</summary>
    internal double LastScreenRotationRadians { get; set; }

    /// <summary>是否已有可用的屏幕旋转角。</summary>
    internal bool HasScreenRotation { get; set; }

    /// <summary>开始或继续播放；已到终点且不循环时从头开始。</summary>
    public void Play()
    {
        if (Loop == GlobeMotionLoop.None && _progress >= 1d)
            _progress = 0d;

        if (Loop == GlobeMotionLoop.PingPong)
        {
            if (_progress >= 1d)
                _direction = -1;
            else if (_progress <= 0d)
                _direction = 1;
        }
        else
        {
            _direction = 1;
        }

        _isPlaying = true;
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>暂停在当前进度。</summary>
    public void Pause()
    {
        if (!_isPlaying)
            return;
        _isPlaying = false;
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>停止并回到起点。</summary>
    public void Stop()
    {
        _isPlaying = false;
        _direction = 1;
        _progress = 0d;
        ProgressChanged?.Invoke(this, EventArgs.Empty);
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>跳转到指定进度（0-1），不改变播放状态。</summary>
    public void Seek(double progress)
    {
        _progress = Math.Clamp(progress, 0d, 1d);
        ProgressChanged?.Invoke(this, EventArgs.Empty);
        PlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>加载图标；失败只尝试一次并记录到 <see cref="ImageError"/>。</summary>
    public IImage? ResolveImage()
    {
        if (Image != null)
            return Image;
        if (string.IsNullOrWhiteSpace(_imagePath))
            return null;

        lock (_imageLock)
        {
            if (_imageLoaded)
                return _loadedImage;

            _imageLoaded = true;
            _loadedImage = MarkerImage.TryLoad(_imagePath!, out var error);
            ImageError = error;
            return _loadedImage;
        }
    }

    /// <summary>
    /// 取得 billboard 使用的栅格图标与屏幕绘制尺寸；按（Image, Size）缓存，
    /// 避免大量运动元素每帧重复查表与计算宽高比。
    /// </summary>
    internal MotionIconBitmap ResolveMotionIcon(out double width, out double height)
    {
        var image = ResolveImage();
        if (_iconCacheBitmap != null &&
            ReferenceEquals(_iconCacheImage, image) &&
            _iconCacheSize.Equals(Size))
        {
            width = _iconCacheWidth;
            height = _iconCacheHeight;
            return _iconCacheBitmap;
        }

        double drawWidth, drawHeight;
        if (image != null && image.Size.Width > 0d && image.Size.Height > 0d)
        {
            var scale = Size / Math.Max(image.Size.Width, image.Size.Height);
            drawWidth = image.Size.Width * scale;
            drawHeight = image.Size.Height * scale;
        }
        else
        {
            drawWidth = drawHeight = Math.Max(6d, Size * 0.6d);
        }

        var pixelSize = (int)Math.Ceiling(Math.Max(drawWidth, drawHeight) * 2d);
        var bitmap = MotionIconRasterizer.Resolve(image, pixelSize);

        _iconCacheImage = image;
        _iconCacheSize = Size;
        _iconCacheBitmap = bitmap;
        _iconCacheWidth = drawWidth;
        _iconCacheHeight = drawHeight;

        width = drawWidth;
        height = drawHeight;
        return bitmap;
    }

    /// <summary>
    /// 取当前帧的地理位置与前方参考点。前方点用于把线路走势换算成屏幕角度，
    /// 靠近终点时同样保持“向前”方向。
    /// </summary>
    internal bool TryGetFrame(out GeoPoint position, out GeoPoint forward)
    {
        position = default;
        forward = default;

        var length = Path.LengthMeters;
        if (Path.Points.Count == 0)
            return false;

        if (length <= 1e-9d)
        {
            position = Path.Points[0];
            forward = position;
            return true;
        }

        var distance = Math.Clamp(_progress, 0d, 1d) * length;
        position = Path.GetPosition(distance, out var bearing);

        // PingPong 回程按实际行进方向取朝向；其他模式方向始终为 +1
        var direction = Loop == GlobeMotionLoop.PingPong ? _direction : 1;
        var travelBearing = direction < 0 ? (bearing + 180d) % 360d : bearing;

        // 前方 1% 路径（夹在 25-500 m）用于计算屏幕切线。两点路径直接取终点，
        // 避免每帧额外做一次大圆推算；多点路径仍按当前段方位角采样
        var lookAhead = Math.Clamp(length * 0.01d, 25d, 500d);
        GeoPoint ahead;
        if (Path.Points.Count == 2 && !Path.Closed)
        {
            ahead = direction < 0 ? Path.Points[0] : Path.Points[1];
        }
        else
        {
            ahead = Geodesy.Destination(position, lookAhead, travelBearing);
        }

        forward = new GeoPoint(ahead.Latitude, ahead.Longitude, position.Altitude);
        return true;
    }

    /// <summary>
    /// GL billboard 用的世界帧：单位向量快速采样后乘高度半径，
    /// 屏幕投影与朝向由顶点着色器完成。
    /// </summary>
    internal bool TryGetBillboardFrame(out Vec3 world, out Vec3 forwardWorld)
    {
        world = default;
        forwardWorld = default;

        var length = Path.LengthMeters;
        if (Path.Points.Count == 0)
            return false;

        var distance = Math.Clamp(_progress, 0d, 1d) * length;
        var lookAhead = Math.Clamp(length * 0.01d, 25d, 500d);
        var direction = Loop == GlobeMotionLoop.PingPong ? _direction : 1;

        if (!Path.TryGetUnitFrame(distance, lookAhead, direction, out var unit, out var forwardUnit,
                out var altitude))
            return false;

        var radius = GeoMath.AltitudeToRadius(altitude);
        world = unit * radius;
        forwardWorld = forwardUnit * radius;
        return true;
    }

    /// <summary>推进播放进度；返回是否有变化。</summary>
    internal bool Advance(double dt)
    {
        if (!_isPlaying)
            return false;

        // 路径长度与时长只取一次：10k 目标下每帧重复读取属性会累积成可见开销
        var path = Path;
        var length = path.LengthMeters;
        if (path.Points.Count == 0 || length <= 1e-9d)
        {
            _isPlaying = false;
            PlaybackChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        // 播放中从 PingPong 切到其他模式时，回程方向必须复位，否则会反向续播或卡在起点
        if (Loop != GlobeMotionLoop.PingPong && _direction < 0)
            _direction = 1;

        var duration = SpeedMetersPerSecond > 0d
            ? length / SpeedMetersPerSecond
            : SanitizedDurationSeconds;
        var next = _progress + dt / duration * _direction;
        var completed = false;

        switch (Loop)
        {
            case GlobeMotionLoop.None:
                if (next >= 1d)
                {
                    next = 1d;
                    _isPlaying = false;
                    completed = true;
                }

                break;

            case GlobeMotionLoop.Loop:
                if (next >= 1d || next < 0d)
                {
                    next -= Math.Floor(next);
                    completed = true;
                }

                break;

            case GlobeMotionLoop.PingPong:
                if (next >= 1d)
                {
                    next = 1d;
                    _direction = -1;
                    completed = true;
                }
                else if (next <= 0d)
                {
                    next = 0d;
                    _direction = 1;
                    completed = true;
                }

                break;
        }

        _progress = Math.Clamp(next, 0d, 1d);
        ProgressChanged?.Invoke(this, EventArgs.Empty);
        if (completed)
            Completed?.Invoke(this, EventArgs.Empty);
        if (!_isPlaying)
            PlaybackChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private double SanitizedDurationSeconds
    {
        get
        {
            var seconds = Duration.TotalSeconds;
            return double.IsFinite(seconds) && seconds > 0.001d ? seconds : 0.001d;
        }
    }
}

/// <summary>
/// 运动图层性能快照：后端、可见/提交实例数、本帧重采样数、批次与纹理数、UI 构建与 GL 上传/绘制耗时。
/// 错帧刷新下 <see cref="SampledMotions"/> 约为 <see cref="BillboardInstances"/> 的 1/3。
/// </summary>
public readonly record struct GlobeMotionPerformanceSnapshot(
    GlobeMotionRenderMode Backend,
    int VisibleMotions,
    int BillboardInstances,
    int SampledMotions,
    int Batches,
    int Textures,
    double BuildMilliseconds,
    double UploadMilliseconds,
    double DrawMilliseconds,
    long InstanceBufferBytes);

/// <summary>运动元素被点击。</summary>
public sealed class GlobeMotionEventArgs : EventArgs
{
    public GlobeMotionEventArgs(GlobeMotionElement element)
    {
        Element = element;
    }

    /// <summary>被点击的运动元素。</summary>
    public GlobeMotionElement Element { get; }
}
