using System.Collections.Specialized;
using System.Diagnostics;
using Avalonia;
using Avalonia.Threading;

namespace Globe3D.Avalonia;

/// <summary>GlobeView 的运动元素支持：播放时钟、图层集合订阅与命中测试。</summary>
public partial class GlobeView
{
    /// <summary>billboard 错帧刷新的默认周期：相机静止时每帧只重采样 1/N 的元素。</summary>
    private const int DefaultMotionStaggerFrames = 3;

    private readonly HashSet<GlobeMotionElement> _motionSubscriptions = new();
    private readonly HashSet<GlobeLayer> _attachedMotionLayers = new();
    private readonly List<GlobeLayer> _motionLayerBuffer = new();
    private readonly List<GlobeMotionElement> _motionTickBuffer = new();
    private readonly HashSet<GlobeMotionElement> _motionTickSet = new();
    private readonly List<MotionBillboardFrame> _motionFramePool = new();
    private readonly List<MotionIconBitmap> _motionIconList = new();
    private readonly HashSet<MotionIconBitmap> _motionIconSet = new();
    private const int MaxMotionFramePool = 4;

    // billboard 渲染项缓存：集合/样式变化（Refresh、集合变更、图层显隐）时重建，
    // 稳态每帧只做世界采样与实例写入，不再重复解析图标与计算绘制尺寸
    private MotionRenderItem[] _motionItems = [];
    private MotionBillboardInstance[] _motionInstances = [];
    private int _motionItemCount;
    private bool _motionItemsDirty = true;
    private int _motionVisibleCount;
    private bool _motionVisibleCountDirty = true;

    private MotionBackend _motionBackend = MotionBackend.Overlay;
    private GlobeMotionRenderMode _motionRenderMode = GlobeMotionRenderMode.Auto;
    private int _billboardThreshold = 256;
    private int _motionInstanceCount;
    private int _motionSampledCount;
    private int _motionPhase;
    private int _motionStaggerFrames = DefaultMotionStaggerFrames;
    private bool _motionFullRefresh = true;
    private bool _motionViewInitialized;
    private double _motionViewLatitude;
    private double _motionViewLongitude;
    private double _motionViewAltitude;
    private double _motionViewPitch;
    private double _motionViewHeading;
    private bool _motionViewFlat;
    private double _lastMotionViewportWidth = -1d;
    private double _lastMotionViewportHeight = -1d;
    private double _lastMotionBuildMilliseconds;
    private bool _motionFrameUpdatePosted;

    /// <summary>隐藏槽位的占位世界坐标：单位球面经度 0，尺寸置零后不产生片段。</summary>
    private static readonly Vec3 MotionHiddenWorld = Vec3.UnitX;

    /// <summary>billboard 槽位的静态渲染属性（图标、尺寸、不透明度与旋转参数）。</summary>
    private struct MotionRenderItem
    {
        public GlobeMotionElement Element;
        public MotionIconBitmap Icon;
        public float Width;
        public float Height;
        public float Opacity;
        public float RotationMode;
        public float FixedAngle;
    }

    private enum MotionBackend
    {
        Overlay,
        Billboard
    }

    /// <summary>
    /// 运动图标渲染后端：默认 <see cref="GlobeMotionRenderMode.Auto"/>，可见运动元素低于
    /// <see cref="BillboardThreshold"/> 时使用 2D 叠加层，达到阈值后使用 GL billboard。
    /// 平面模式或 GL 未就绪时始终回退到叠加层。
    /// </summary>
    public GlobeMotionRenderMode MotionRenderMode
    {
        get => _motionRenderMode;
        set
        {
            var normalized = value is GlobeMotionRenderMode.Overlay or GlobeMotionRenderMode.Billboard
                ? value
                : GlobeMotionRenderMode.Auto;
            if (_motionRenderMode == normalized)
                return;

            _motionRenderMode = normalized;
            RefreshMotionState();
        }
    }

    /// <summary>Auto 模式下切换到 GL billboard 的可见运动元素数量阈值，默认 256。</summary>
    public int BillboardThreshold
    {
        get => _billboardThreshold;
        set
        {
            var clamped = Math.Max(0, value);
            if (_billboardThreshold == clamped)
                return;

            _billboardThreshold = clamped;
            RefreshMotionState();
        }
    }

    /// <summary>
    /// 相机静止时 billboard 槽位的错帧刷新周期：默认 3（每帧只重采样 1/3 的元素）。
    /// 设为 1 关闭错帧（每帧全量重采样）；相机/视口/集合变化始终全量刷新。
    /// </summary>
    public int MotionStaggerFrames
    {
        get => _motionStaggerFrames;
        set
        {
            var clamped = Math.Clamp(value, 1, 8);
            if (_motionStaggerFrames == clamped)
                return;

            _motionStaggerFrames = clamped;
            _motionFullRefresh = true;
            UpdateMotionFrame();
        }
    }

    /// <summary>当前实际使用的运动渲染后端与数量（诊断用）。Overlay 返回可见元素总数，
    /// Billboard 返回提交的实例槽位数（含背面/视口外被隐藏的占位）。</summary>
    public (GlobeMotionRenderMode Backend, int Instances) GetMotionDiagnostics() =>
        (_motionBackend == MotionBackend.Billboard
            ? GlobeMotionRenderMode.Billboard
            : GlobeMotionRenderMode.Overlay, _motionInstanceCount);

    /// <summary>
    /// 运动图层性能快照：可见/实例/本帧重采样数量、draw 批次、纹理数、UI 构建耗时与 GL 上传/绘制耗时。
    /// 后端为叠加层时 GL 相关字段为 0；错帧刷新下采样数约为实例数的 1/3。
    /// </summary>
    public GlobeMotionPerformanceSnapshot GetMotionPerformanceSnapshot()
    {
        var backend = _motionBackend == MotionBackend.Billboard
            ? GlobeMotionRenderMode.Billboard
            : GlobeMotionRenderMode.Overlay;
        var stats = backend == GlobeMotionRenderMode.Billboard
            ? _surface.GetMotionRenderStats()
            : default;
        var instances = backend == GlobeMotionRenderMode.Billboard ? stats.Instances : 0;

        return new GlobeMotionPerformanceSnapshot(
            backend,
            CountVisibleMotions(),
            instances,
            backend == GlobeMotionRenderMode.Billboard ? _motionSampledCount : 0,
            stats.Batches,
            stats.Textures,
            _lastMotionBuildMilliseconds,
            stats.UploadMilliseconds,
            stats.DrawMilliseconds,
            (long)instances * GlobeMotionBillboardRenderer.FloatsPerInstance * sizeof(float));
    }

    private void RefreshMotionState()
    {
        InvalidateMotionItems();
        UpdateMotionFrame();
        _overlay.InvalidateVisual();
        _surface.Invalidate();
    }

    /// <summary>标记渲染项缓存失效：下一次 billboard 帧重建槽位并全量重采样。</summary>
    private void InvalidateMotionItems()
    {
        _motionItemsDirty = true;
        _motionVisibleCountDirty = true;
        _motionFullRefresh = true;
    }

    /// <summary>合并同一轮布局中的多次请求，布局完成后在 UI 线程重建快照。</summary>
    private void RequestMotionFrameUpdate()
    {
        if (_motionFrameUpdatePosted)
            return;

        _motionFrameUpdatePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _motionFrameUpdatePosted = false;
            UpdateMotionFrame();
            if (_motionBackend != MotionBackend.Billboard)
                _overlay.InvalidateVisual();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 按当前模式构建运动快照：叠加层模式清空 GL 帧并打开叠加层绘制；GL 模式把屏幕实例与栅格化图标交给 <see cref="GlobeSurface"/>。
    /// 相机与视口静止时按槽位错帧（每帧只重采样 1/<see cref="MotionStaggerFrames"/> 的元素），
    /// 相机/视口/集合变化时全量重采样。
    /// </summary>
    private void UpdateMotionFrame()
    {
        var backend = ResolveMotionBackend();
        _motionBackend = backend;

        var showOverlay = backend == MotionBackend.Overlay;
        if (_overlay.ShowMotionIcons != showOverlay)
        {
            // 切换后端时立即失效叠加层，避免旧图标残影与 GL 图标叠加显示
            _overlay.ShowMotionIcons = showOverlay;
            _overlay.InvalidateVisual();
        }

        if (backend != MotionBackend.Billboard)
        {
            _motionInstanceCount = CountVisibleMotions();
            _motionSampledCount = 0;
            _lastMotionBuildMilliseconds = 0d;
            _lastMotionViewportWidth = Bounds.Width;
            _lastMotionViewportHeight = Bounds.Height;
            _surface.SetMotionFrame(null);
            return;
        }

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 1d || height <= 1d)
        {
            _motionInstanceCount = 0;
            _motionSampledCount = 0;
            _lastMotionBuildMilliseconds = 0d;
            _surface.SetMotionFrame(null);
            return;
        }

        // 渲染线程还在消费上一帧时跳过本轮，避免无谓的采样与实例组装
        var frame = RentMotionFrame();
        if (frame == null)
            return;

        var buildStarted = Stopwatch.GetTimestamp();

        if (_motionItemsDirty)
            RebuildMotionItems();

        var count = _motionItemCount;
        if (count == 0)
        {
            _motionInstanceCount = 0;
            _motionSampledCount = 0;
            _lastMotionBuildMilliseconds = Stopwatch.GetElapsedTime(buildStarted).TotalMilliseconds;
            _surface.SetMotionFrame(null);
            return;
        }

        // 相机/视口变化时全量重采样；静止时错帧，每帧只重算一个槽位相位
        var fullRefresh = _motionFullRefresh || ViewChanged(width, height);
        if (fullRefresh)
            _motionPhase = 0;

        var sampled = 0;
        var instances = _motionInstances;
        if (fullRefresh)
        {
            for (var i = 0; i < count; i++)
                sampled += SampleMotionSlot(instances, i);
        }
        else
        {
            // 按相位等差推进：只重算本帧负责的 1/N 槽位
            for (var i = _motionPhase; i < count; i += _motionStaggerFrames)
                sampled += SampleMotionSlot(instances, i);
        }

        _motionFullRefresh = false;
        _motionPhase = (_motionPhase + 1) % _motionStaggerFrames;
        _motionInstanceCount = count;
        _motionSampledCount = sampled;

        var target = frame.Begin(count, (float)width, (float)height);
        Array.Copy(instances, 0, target, 0, count);
        _lastMotionBuildMilliseconds = Stopwatch.GetElapsedTime(buildStarted).TotalMilliseconds;
        frame.SetIcons(_motionIconList);
        _surface.SetMotionFrame(frame);
    }

    /// <summary>重采样单个槽位；返回 1 表示采到可见位置，0 表示剔除（槽位尺寸置零）。</summary>
    private int SampleMotionSlot(MotionBillboardInstance[] instances, int slot)
    {
        ref var item = ref _motionItems[slot];
        if (!MotionProjector.TrySampleBillboard(_camera, item.Element, out var world, out var forward))
        {
            // 背面/地平线外：保留槽位，只把尺寸置零，渲染端不产生片段
            instances[slot] = instances[slot] with { Width = 0f, Height = 0f };
            return 0;
        }

        instances[slot] = new MotionBillboardInstance(world, forward, item.Width, item.Height,
            item.Opacity, item.RotationMode, item.FixedAngle, item.Icon);
        return 1;
    }

    /// <summary>相机或视口相对上一帧是否变化（变化时错帧退化为全量刷新）。</summary>
    private bool ViewChanged(double width, double height)
    {
        var camera = _camera;
        var changed = !_motionViewInitialized ||
                      _lastMotionViewportWidth != width ||
                      _lastMotionViewportHeight != height ||
                      _motionViewLatitude != camera.CenterLatitude ||
                      _motionViewLongitude != camera.CenterLongitude ||
                      _motionViewAltitude != camera.AltitudeMeters ||
                      _motionViewPitch != camera.Pitch ||
                      _motionViewHeading != camera.Heading ||
                      _motionViewFlat != camera.IsFlat;
        if (!changed)
            return false;

        _motionViewInitialized = true;
        _lastMotionViewportWidth = width;
        _lastMotionViewportHeight = height;
        _motionViewLatitude = camera.CenterLatitude;
        _motionViewLongitude = camera.CenterLongitude;
        _motionViewAltitude = camera.AltitudeMeters;
        _motionViewPitch = camera.Pitch;
        _motionViewHeading = camera.Heading;
        _motionViewFlat = camera.IsFlat;
        return true;
    }

    /// <summary>
    /// 重建 billboard 槽位：按图层/元素顺序解析图标与静态属性，槽位初始化为隐藏占位；
    /// 只在集合、样式或图层显隐变化后调用（修改元素样式后需 <see cref="GlobeView.Refresh"/>）。
    /// </summary>
    private void RebuildMotionItems()
    {
        _motionItemsDirty = false;
        _motionVisibleCountDirty = true;

        var count = CountVisibleMotions();
        if (_motionItems.Length < count)
            _motionItems = new MotionRenderItem[Math.Max(count, 16)];
        if (_motionInstances.Length < count)
            _motionInstances = new MotionBillboardInstance[Math.Max(count, 16)];

        _motionIconList.Clear();
        _motionIconSet.Clear();

        var index = 0;
        foreach (var layer in Layers)
        {
            if (!layer.IsVisible)
                continue;

            foreach (var motion in layer.Motions)
            {
                if (!motion.IsVisible)
                    continue;

                var icon = motion.ResolveMotionIcon(out var drawWidth, out var drawHeight);
                var rotationMode = motion.Orientation == GlobeMotionOrientation.ScreenTangent ? 0f : 1f;
                var offsetRadians = motion.IconForwardOffsetDegrees * (Math.PI / 180d);
                var fixedAngle = motion.Orientation == GlobeMotionOrientation.Fixed
                    ? (motion.FixedRotationDegrees + motion.IconForwardOffsetDegrees) * (Math.PI / 180d)
                    : offsetRadians;
                var opacity = (float)Math.Clamp(motion.Opacity, 0d, 1d);

                _motionItems[index] = new MotionRenderItem
                {
                    Element = motion,
                    Icon = icon,
                    Width = (float)drawWidth,
                    Height = (float)drawHeight,
                    Opacity = opacity,
                    RotationMode = rotationMode,
                    FixedAngle = (float)fixedAngle
                };

                // 槽位先写成隐藏占位：错帧更新前不会显示出错误位置
                _motionInstances[index] = new MotionBillboardInstance(MotionHiddenWorld, MotionHiddenWorld,
                    0f, 0f, opacity, rotationMode, (float)fixedAngle, icon);

                if (_motionIconSet.Add(icon))
                    _motionIconList.Add(icon);

                index++;
            }
        }

        _motionItemCount = index;
        _motionFullRefresh = true;
    }

    private MotionBillboardFrame? RentMotionFrame()
    {
        foreach (var frame in _motionFramePool)
        {
            if (frame.Consumed)
                return frame;
        }

        if (_motionFramePool.Count >= MaxMotionFramePool)
            return null;

        var created = new MotionBillboardFrame();
        _motionFramePool.Add(created);
        return created;
    }

    private MotionBackend ResolveMotionBackend()
    {
        if (_motionRenderMode == GlobeMotionRenderMode.Overlay)
            return MotionBackend.Overlay;

        // 平面模式与 GL 未就绪时保持 2D 叠加回退
        if (IsFlatMode || !_surface.SupportsMotionBillboards)
            return MotionBackend.Overlay;

        if (_motionRenderMode == GlobeMotionRenderMode.Billboard)
            return MotionBackend.Billboard;

        return CountVisibleMotions() >= _billboardThreshold
            ? MotionBackend.Billboard
            : MotionBackend.Overlay;
    }

    private int CountVisibleMotions()
    {
        if (!_motionVisibleCountDirty)
            return _motionVisibleCount;

        var count = 0;
        foreach (var layer in Layers)
        {
            if (!layer.IsVisible)
                continue;

            foreach (var motion in layer.Motions)
            {
                if (motion.IsVisible)
                    count++;
            }
        }

        _motionVisibleCount = count;
        _motionVisibleCountDirty = false;
        return count;
    }

    /// <summary>是否有正在播放的运动元素（供动画时钟判断是否继续出帧）。</summary>
    private bool HasPlayingMotions
    {
        get
        {
            foreach (var layer in Layers)
            {
                foreach (var motion in layer.Motions)
                {
                    if (motion.IsPlaying)
                        return true;
                }
            }

            return false;
        }
    }

    /// <summary>推进所有运动元素；返回本帧是否有“可见”元素发生进度变化。</summary>
    private bool UpdateMotions(double dt)
    {
        var changed = false;

        // 快照集合后再推进：ProgressChanged/Completed 回调里可能增删图层或运动元素，
        // 直接遍历 AvaloniaList 会被修改检测打断
        _motionLayerBuffer.Clear();
        _motionLayerBuffer.AddRange(Layers);
        _motionTickSet.Clear();

        foreach (var layer in _motionLayerBuffer)
        {
            _motionTickBuffer.Clear();
            _motionTickBuffer.AddRange(layer.Motions);
            var layerVisible = layer.IsVisible;

            foreach (var motion in _motionTickBuffer)
            {
                // 同一元素被加入多个图层时只推进一次
                if (!_motionTickSet.Add(motion))
                    continue;

                // 隐藏的元素继续走时（保持仿真连续），但不触发叠加层重绘
                var visible = layerVisible && motion.IsVisible;
                if (motion.Advance(dt) && visible)
                    changed = true;
            }
        }

        return changed;
    }

    /// <summary>把图层里已有的运动元素纳入订阅（含后续集合变化）。</summary>
    private void AttachMotionsOfLayer(GlobeLayer layer)
    {
        if (_attachedMotionLayers.Add(layer))
            layer.Motions.CollectionChanged += OnLayerMotionsChanged;
        foreach (var motion in layer.Motions)
            AttachMotionElement(motion);
    }

    private void DetachMotionsOfLayer(GlobeLayer layer)
    {
        if (_attachedMotionLayers.Remove(layer))
            layer.Motions.CollectionChanged -= OnLayerMotionsChanged;
        foreach (var motion in layer.Motions)
            DetachMotionElement(motion);
    }

    private void AttachMotionElement(GlobeMotionElement motion)
    {
        if (_motionSubscriptions.Add(motion))
            motion.PlaybackChanged += OnMotionPlaybackChanged;
    }

    private void DetachMotionElement(GlobeMotionElement motion)
    {
        if (!_motionSubscriptions.Contains(motion))
            return;

        // 同一元素可能同时属于多个图层：仍被其他图层引用时保留订阅
        if (ContainsMotion(motion))
            return;

        _motionSubscriptions.Remove(motion);
        motion.PlaybackChanged -= OnMotionPlaybackChanged;
    }

    private bool ContainsMotion(GlobeMotionElement motion)
    {
        foreach (var layer in Layers)
        {
            foreach (var candidate in layer.Motions)
            {
                if (ReferenceEquals(candidate, motion))
                    return true;
            }
        }

        return false;
    }

    private void DetachAllMotionSubscriptions()
    {
        foreach (var motion in _motionSubscriptions)
            motion.PlaybackChanged -= OnMotionPlaybackChanged;
        _motionSubscriptions.Clear();
    }

    private void OnLayerMotionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // Clear() 不携带 OldItems：按当前图层集合重建订阅
            DetachAllMotionSubscriptions();
            foreach (var layer in Layers)
            {
                foreach (var motion in layer.Motions)
                    AttachMotionElement(motion);
            }
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (GlobeMotionElement motion in e.OldItems)
                    DetachMotionElement(motion);
            }

            if (e.NewItems != null)
            {
                foreach (GlobeMotionElement motion in e.NewItems)
                    AttachMotionElement(motion);
            }
        }

        // 合并批量 Add/Remove/Clear 的刷新请求，避免逐个元素触发全量投影
        InvalidateMotionItems();
        RequestMotionFrameUpdate();
        StartTicker();
    }

    private void OnMotionPlaybackChanged(object? sender, EventArgs e)
    {
        // Play/Pause/Seek 后按实际位置立即重建（不走错帧），避免操作后一两帧才落位
        _motionFullRefresh = true;
        RequestMotionFrameUpdate();
        StartTicker();
    }

    private void OnMotionBillboardsStateChanged() =>
        Dispatcher.UIThread.Post(UpdateMotionFrame, DispatcherPriority.Background);

    /// <summary>
    /// 命中测试运动图标（按图标外接圆），返回最上层的元素；未命中返回 null。
    /// 每次查询都按当前相机实时投影，暂停状态与 GL billboard 模式下同样有效。
    /// </summary>
    public GlobeMotionElement? HitTestMotion(Point position) => _overlay.HitTestMotion(position);
}
