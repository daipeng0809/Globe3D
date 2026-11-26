using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Globe3D.Avalonia;
using System.Diagnostics;
using System.Globalization;

namespace Globe3D.Demo;

public partial class MainWindow : Window
{
    private const string MbTilesPath = @"D:\DMap\mapabc\data\satellite.mbtiles";

    private static readonly string TileCacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Globe3D", "TileCache");

    private readonly List<(string Name, Func<ITileSource> Create)> _basemaps = new();
    private ITileSource? _activeSource;
    private string _activeBasemapName = "无（未配置数据源）";
    private int _basemapIndex;
    private Border? _mouseTip;
    private TextBlock? _mouseTipTitle;
    private TextBlock? _mouseTipDetail;
    private GlobeLayer? _vectorLayer;
    private GlobeRasterLayer? _heatmapLayer;
    private GlobeMotionElement? _carMotion;
    private GlobeLayer? _stressLayer;
    private long _stressFrames;
    private long _stressFramesTimestamp;
    private readonly Dictionary<Button, GlobeTool> _toolButtons = new();

    public MainWindow()
    {
        InitializeComponent();

        SetupGlobe();
        HookEvents();
        StartStatusTimer();
        var autoClose = ParseAutoCloseSeconds();
        if (autoClose > 0)
        {
            Topmost = true;
            WindowState = WindowState.Maximized;
            Opened += (_, _) =>
            {
                Activate();
                Focus();
            };
            DispatcherTimer.RunOnce(() =>
            {
                Program.Log("[DEMO] auto close");
                Close();
            }, TimeSpan.FromSeconds(autoClose));
        }

        Program.Log("window created");
        Globe.RenderingError += (_, msg) => Program.Log("RENDER ERROR: " + msg);

        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--flat"))
        {
            Globe.IsFlatMode = true;
            var flatButton = this.FindControl<Button>("FlatButton");
            if (flatButton != null)
                flatButton.Content = "三维模式";
        }

        else if (args.Contains("--flat-toggle-test"))
        {
            // 平面/三维切换与平面平移回归
            DispatcherTimer.RunOnce(() => Globe.IsFlatMode = true, TimeSpan.FromSeconds(1.5));
            DispatcherTimer.RunOnce(() =>
            {
                Globe.Camera.CenterLongitude = 0d;
                Globe.Camera.CenterLatitude = 0d;
                Globe.Refresh();
            }, TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(() =>
            {
                var beforeLon = Globe.Camera.CenterLongitude;
                var beforeLat = Globe.Camera.CenterLatitude;
                var factorBefore = Globe.Camera.FlatScaleFactor;
                Globe.Camera.PanFlatByPixels(-240, 120, Globe.Bounds.Width, Globe.Bounds.Height);
                Globe.Refresh();
                Program.Log($"[FLAT] pan {beforeLon:0.00},{beforeLat:0.00} -> " +
                            $"{Globe.Camera.CenterLongitude:0.00},{Globe.Camera.CenterLatitude:0.00} " +
                            $"factor {factorBefore:0.###}->{Globe.Camera.FlatScaleFactor:0.###}");
            }, TimeSpan.FromSeconds(2.5));
            DispatcherTimer.RunOnce(() => Globe.IsFlatMode = false, TimeSpan.FromSeconds(4));
            DispatcherTimer.RunOnce(() =>
                Program.Log($"[FLAT] toggle final flat={Globe.IsFlatMode} lod={Globe.GetDrawnZoomRange()}"),
                TimeSpan.FromSeconds(5.5));
        }
        else if (args.Contains("--orientation-test"))
        {
            // 验证平面模式不应用 Heading/Pitch，且切回三维后仍保留原值
            DispatcherTimer.RunOnce(() => Globe.IsFlatMode = true, TimeSpan.FromSeconds(2));
            DispatcherTimer.RunOnce(() =>
            {
                Globe.Heading = 60d;
                Globe.Pitch = 50d;
            }, TimeSpan.FromSeconds(2.5));
            DispatcherTimer.RunOnce(() =>
                Program.Log($"[MODE] flat={Globe.IsFlatMode} heading={Globe.Heading:0} pitch={Globe.Pitch:0}"),
                TimeSpan.FromSeconds(3));
            DispatcherTimer.RunOnce(() => Globe.IsFlatMode = false, TimeSpan.FromSeconds(5));
            DispatcherTimer.RunOnce(() =>
                Program.Log($"[MODE] flat={Globe.IsFlatMode} heading={Globe.Heading:0} pitch={Globe.Pitch:0} " +
                            $"lod={Globe.GetDrawnZoomRange()}"),
                TimeSpan.FromSeconds(6));
        }
        else if (args.Contains("--coordinate-test"))
        {
            // 坐标转换与检测冒烟：GCJ-02/BD-09 往返误差、Web 墨卡托往返误差、URL 检测
            DispatcherTimer.RunOnce(() =>
            {
                var wgs = new GeoPoint(39.9042d, 116.4074d);
                var gcj = CoordinateConverter.FromWgs84(wgs, CoordinateSystem.Gcj02);
                var gcjBack = CoordinateConverter.ToWgs84(gcj, CoordinateSystem.Gcj02);
                var bd = CoordinateConverter.FromWgs84(wgs, CoordinateSystem.Bd09);
                var bdBack = CoordinateConverter.ToWgs84(bd, CoordinateSystem.Bd09);
                var (x, y) = CoordinateConverter.Wgs84ToWebMercator(wgs.Latitude, wgs.Longitude);
                var webMercator = CoordinateConverter.WebMercatorToWgs84(x, y);
                var detected = CoordinateSystemDetector.Detect(
                    "https://webrd01.is.autonavi.com/appmaptile?style=7&x={x}&y={y}&z={z}");
                var amapSource = new HttpTileSource(
                    "https://webrd01.is.autonavi.com/appmaptile?style=7&x={x}&y={y}&z={z}");
                var baiduSource = new HttpTileSource(
                    "https://maponline1.bdimg.com/tile/?qt=tile&x={x}&y={y}&z={z}");

                Program.Log($"[COORD] gcj={gcj.Latitude:0.######},{gcj.Longitude:0.######} " +
                            $"gcjDelta={gcjBack.Latitude - wgs.Latitude:0.000000},{gcjBack.Longitude - wgs.Longitude:0.000000} " +
                            $"bdDelta={bdBack.Latitude - wgs.Latitude:0.000000},{bdBack.Longitude - wgs.Longitude:0.000000} " +
                            $"webMercatorDelta={webMercator.Latitude - wgs.Latitude:0.000000},{webMercator.Longitude - wgs.Longitude:0.000000} " +
                            $"detected={detected} amapSource={amapSource.Info.CoordinateSystem} " +
                            $"baiduSource={baiduSource.Info.CoordinateSystem}");
            }, TimeSpan.FromSeconds(1));
        }
        else if (args.Contains("--zoom-test"))
        {
            DispatcherTimer.RunOnce(
                () => Globe.FlyTo(31.2304, 121.4737, 260_000d, TimeSpan.FromMilliseconds(1200)),
                TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--seam-test"))
        {
            // 飞到 180° 经线上空，检查跨经线区域与瓦片的拼接
            DispatcherTimer.RunOnce(
                () => Globe.FlyTo(14d, 180d, 4_500_000d, TimeSpan.FromMilliseconds(1200)),
                TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--horizon-test"))
        {
            // 倾斜到接近水平，检查同一帧内近景高层级、地平线低层级的分层效果
            DispatcherTimer.RunOnce(() =>
            {
                Globe.Pitch = 62d;
                Globe.FlyTo(30d, 110d, 850_000d, TimeSpan.FromMilliseconds(1200));
            }, TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--deep-test"))
        {
            // 贴地视角（低于大气层壳体），检查深层级瓦片与图层叠加
            DispatcherTimer.RunOnce(() =>
            {
                Globe.FlyTo(32.9d, 115.7d, 88_000d, TimeSpan.FromMilliseconds(1500));
            }, TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--street-test"))
        {
            // 街区级视角：四叉树深度大、屏幕只覆盖少量瓦片，用于回归“放大后出现条状空洞”
            DispatcherTimer.RunOnce(() =>
            {
                Globe.FlyTo(31.2304d, 121.4737d, 3_000d, TimeSpan.FromMilliseconds(1500));
            }, TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--pole-test"))
        {
            // 正对极点：墨卡托在极点附近退化，检查瓦片与区域填充是否仍能闭合
            DispatcherTimer.RunOnce(() =>
            {
                Globe.FlyTo(85d, 180d, 2_200_000d, TimeSpan.FromMilliseconds(1500));
            }, TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--seam-close"))
        {
            // 斜视让地平线进入画面，区域北边正好贴到球体轮廓：检查填充是否沿轮廓闭合
            DispatcherTimer.RunOnce(() =>
            {
                Globe.Pitch = 45d;
                Globe.FlyTo(35d, 180d, 1_000_000d, TimeSpan.FromMilliseconds(1500));
            }, TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--heatmap-test"))
        {
            // 热力图回归：点数据 → 密度场 → 色带栅格叠加，并飞近视察颜色过渡
            DispatcherTimer.RunOnce(() =>
            {
                var points = CreateHeatmapSamplePoints();
                _heatmapLayer = Globe.AddHeatmapLayer(points, CreateHeatmapSampleOptions(), "热力图测试");
                var raster = _heatmapLayer.Raster;
                Program.Log($"[HEATMAP] points={points.Count} " +
                            $"grid={raster?.Width}x{raster?.Height} bounds={raster?.Bounds}");
                Globe.FlyTo(32d, 112d, 4_000_000d, TimeSpan.FromMilliseconds(1200));
            }, TimeSpan.FromSeconds(2));
        }
        else if (args.Contains("--motion-test"))
        {
            // 运动图层回归：示例线路 + 小车，按线路屏幕走势转向
            DispatcherTimer.RunOnce(() =>
            {
                var motion = AddMotionDemo();
                motion.Play();
                Globe.FlyTo(31.236d, 121.494d, 24_000d, TimeSpan.FromMilliseconds(1200));
                Program.Log($"[MOTION] start length={motion.Path.LengthMeters:0} m");
            }, TimeSpan.FromSeconds(1.5));
            DispatcherTimer.RunOnce(() => LogMotionState("early"), TimeSpan.FromSeconds(5));
            DispatcherTimer.RunOnce(() => LogMotionState("middle"), TimeSpan.FromSeconds(8));
            DispatcherTimer.RunOnce(() => LogMotionState("late"), TimeSpan.FromSeconds(11));
        }
        else if (args.Contains("--motion-gl-test"))
        {
            // GL billboard 后端回归：强制 billboard，最后切平面模式验证叠加层回退
            DispatcherTimer.RunOnce(() =>
            {
                var motion = AddMotionDemo();
                Globe.MotionRenderMode = GlobeMotionRenderMode.Billboard;
                motion.Play();

                // 第二个图标使用不同纹理，覆盖多分批 billboard 路径
                var secondLayer = new GlobeLayer("运动图层 2");
                var second = new GlobeMotionElement
                {
                    Name = "副图标",
                    Path = new GlobeMotionPath()
                        .AddPoint(31.2050d, 121.5450d)
                        .AddPoint(31.2600d, 121.5600d),
                    ImagePath = Path.Combine(AssetsDir, "radar.svg"),
                    Size = 30d,
                    Duration = TimeSpan.FromSeconds(10d),
                    Loop = GlobeMotionLoop.Loop,
                    Orientation = GlobeMotionOrientation.ScreenTangent
                };
                secondLayer.Motions.Add(second);
                Globe.Layers.Add(secondLayer);
                second.Play();

                Globe.FlyTo(31.236d, 121.494d, 24_000d, TimeSpan.FromMilliseconds(1200));
                Program.Log($"[MOTION] gl start diag={Globe.GetMotionDiagnostics()}");
            }, TimeSpan.FromSeconds(1.5d));
            DispatcherTimer.RunOnce(() =>
            {
                var hitName = "null";
                if (_carMotion != null)
                {
                    var path = _carMotion.Path;
                    var position = path.GetPosition(_carMotion.Progress * path.LengthMeters, out _);
                    if (Globe.Camera.ProjectGeo(position, Globe.Bounds.Width, Globe.Bounds.Height,
                            out var sx, out var sy, out _))
                        hitName = Globe.HitTestMotion(new Point(sx, sy))?.Name ?? "null";
                }

                Program.Log($"[MOTION] gl diag={Globe.GetMotionDiagnostics()} " +
                            $"progress={_carMotion?.Progress:0.###} hit={hitName}");
            }, TimeSpan.FromSeconds(5d));
            DispatcherTimer.RunOnce(() =>
            {
                Globe.IsFlatMode = true;
                Program.Log($"[MOTION] flat diag={Globe.GetMotionDiagnostics()}");
            }, TimeSpan.FromSeconds(9d));
        }
        else if (args.Contains("--motion-stress-test"))
        {
            // 压力 Demo：先 1k，再 10k，输出运动渲染性能快照
            DispatcherTimer.RunOnce(() => RunMotionStressStage(1000), TimeSpan.FromSeconds(1.5d));
            DispatcherTimer.RunOnce(() => LogMotionStressSnapshot("1k-warm"), TimeSpan.FromSeconds(4d));
            DispatcherTimer.RunOnce(() => LogMotionStressSnapshot("1k-steady"), TimeSpan.FromSeconds(6d));
            DispatcherTimer.RunOnce(() => RunMotionStressStage(10000), TimeSpan.FromSeconds(8d));
            DispatcherTimer.RunOnce(() => LogMotionStressSnapshot("10k-warm"), TimeSpan.FromSeconds(12d));
            DispatcherTimer.RunOnce(() => LogMotionStressSnapshot("10k-steady"), TimeSpan.FromSeconds(15d));
        }
        else if (args.Contains("--motion-bench"))
        {
            // 60 Hz 基准：10k 目标稳定后按 20 ms 采样 240 次（约 5 秒），输出构建耗时分布与预算判定
            DispatcherTimer.RunOnce(() => RunMotionStressStage(10000), TimeSpan.FromSeconds(1.5d));
            DispatcherTimer.RunOnce(StartMotionBenchSampling, TimeSpan.FromSeconds(4d));
        }
        else if (args.Contains("--motion-bench-full"))
        {
            // 对照基准：关闭错帧（每帧全量重采样），验证 MotionStaggerFrames = 1 与错帧收益
            DispatcherTimer.RunOnce(() =>
            {
                RunMotionStressStage(10000);
                Globe.MotionStaggerFrames = 1;
            }, TimeSpan.FromSeconds(1.5d));
            DispatcherTimer.RunOnce(StartMotionBenchSampling, TimeSpan.FromSeconds(4d));
        }
        else if (args.Contains("--vector-test"))
        {
            // 矢量图形 / 测量 / 比例尺回归：程序化添加测量结果，开关图层与二维/三维切换
            DispatcherTimer.RunOnce(() =>
            {
                var distance = Globe.AddMeasurement(GlobeTool.Distance,
                    new GeoPoint(39.9042d, 116.4074d), new GeoPoint(31.2304d, 121.4737d));
                var polygon = Globe.AddMeasurement(GlobeTool.AreaPolygon,
                    new GeoPoint(30d, 100d), new GeoPoint(36d, 105d), new GeoPoint(32d, 112d));
                var circle = Globe.AddMeasurement(GlobeTool.AreaCircle,
                    new GeoPoint(30d, 110d), new GeoPoint(34.5d, 110d));
                var square = Globe.AddMeasurement(GlobeTool.AreaSquare,
                    new GeoPoint(35d, 110d), new GeoPoint(38d, 111d));

                var vectors = Globe.Layers.Sum(l => l.Vectors.Count);
                Program.Log($"[VECTOR] layers={Globe.Layers.Count} vectors={vectors} " +
                            $"distance={distance?.Text} polygon={polygon?.Text} " +
                            $"circle={circle?.Text} square={square?.Text}");

                if (_vectorLayer != null)
                {
                    _vectorLayer.IsVisible = false;
                    Program.Log($"[VECTOR] layer hidden visible={_vectorLayer.IsVisible}");
                }
            }, TimeSpan.FromSeconds(2));

            DispatcherTimer.RunOnce(() =>
            {
                if (_vectorLayer != null)
                {
                    _vectorLayer.IsVisible = true;
                    Program.Log($"[VECTOR] layer shown visible={_vectorLayer.IsVisible} " +
                                $"scaleBar={Globe.ShowScaleBar} measurements={Globe.Measurements.Count}");
                }

                Globe.IsFlatMode = true;
                Program.Log("[VECTOR] flat mode on, redraw vectors/measurements");
            }, TimeSpan.FromSeconds(3));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.IsFlatMode = false;
                Program.Log($"[VECTOR] flat mode off lod={Globe.GetDrawnZoomRange()} " +
                            $"measurements={Globe.Measurements.Count}");
            }, TimeSpan.FromSeconds(4.5));
        }
        else if (args.Contains("--zoom-level-test"))
        {
            // 缩放级别回归：级别 -> 镜头高度、上下限收敛、平面模式换算、布局前暂存
            Globe.ZoomToLevel(6);
            DispatcherTimer.RunOnce(() =>
            {
                Program.Log($"[ZOOM] pending level={Globe.GetZoomLevel():0.00} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(1));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.ZoomToLevel(8);
                Program.Log($"[ZOOM] level8 alt={Globe.Altitude / 1000d:0}km " +
                            $"level={Globe.GetZoomLevel():0.00} lod={Globe.GetDrawnZoomRange()}");
            }, TimeSpan.FromSeconds(1.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.MinZoomLevel = 5;
                Globe.MaxZoomLevel = 10;
                Globe.ZoomToLevel(15);
                Program.Log($"[ZOOM] clamp-high level={Globe.GetZoomLevel():0.00} " +
                            $"alt={Globe.Altitude / 1000d:0}km min={Globe.MinZoomLevel} max={Globe.MaxZoomLevel}");
            }, TimeSpan.FromSeconds(3));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.ZoomToLevel(1);
                Program.Log($"[ZOOM] clamp-low level={Globe.GetZoomLevel():0.00} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(4.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.IsFlatMode = true;
                Globe.ZoomToLevel(9);
                Program.Log($"[ZOOM] flat level={Globe.GetZoomLevel():0.00} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(6));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.IsFlatMode = false;
                Globe.MinZoomLevel = 0;
                Globe.MaxZoomLevel = 24;
                Program.Log($"[ZOOM] restore level={Globe.GetZoomLevel():0.00} " +
                            $"lod={Globe.GetDrawnZoomRange()}");
            }, TimeSpan.FromSeconds(7.5));

            DispatcherTimer.RunOnce(() =>
            {
                var (lodMin, lodMax) = Globe.GetDrawnZoomRange();
                Program.Log($"[ZOOM] final level={Globe.GetZoomLevel():0.00} " +
                            $"lod=z{lodMin}-z{lodMax} alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(9));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.Pitch = 55d;
                Globe.ZoomToLevel(8);
                Program.Log($"[ZOOM] pitch55 level={Globe.GetZoomLevel():0.00} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(9.5));
        }
        else if (args.Contains("--reset-test"))
        {
            // 视角复位回归：先制造非复位状态（航向、俯仰、缩放与进行中的飞行），
            // 再调用 ResetView，验证中心/缩放/方向全部复位，且旧飞行不会把镜头拉走
            DispatcherTimer.RunOnce(() =>
            {
                Globe.Pitch = 45d;
                Globe.Heading = 60d;
                Globe.ZoomToLevel(7d);
                Globe.FlyTo(10d, 10d, 2_000_000d, TimeSpan.FromSeconds(6));
                Program.Log($"[RESET] before lat={Globe.CenterLatitude:0.00} lon={Globe.CenterLongitude:0.00} " +
                            $"alt={Globe.Altitude:0} pitch={Globe.Pitch:0} heading={Globe.Heading:0} " +
                            $"zoom={Globe.GetZoomLevel():0.00}");
            }, TimeSpan.FromSeconds(2));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.ResetView(33d, 108d, 9_500_000d);
                Program.Log($"[RESET] after lat={Globe.CenterLatitude:0.00} lon={Globe.CenterLongitude:0.00} " +
                            $"alt={Globe.Altitude:0} pitch={Globe.Pitch:0} heading={Globe.Heading:0} " +
                            $"zoom={Globe.GetZoomLevel():0.00}");
            }, TimeSpan.FromSeconds(2.6));

            DispatcherTimer.RunOnce(() =>
            {
                Program.Log($"[RESET] settle lat={Globe.CenterLatitude:0.00} lon={Globe.CenterLongitude:0.00} " +
                            $"alt={Globe.Altitude:0} pitch={Globe.Pitch:0} heading={Globe.Heading:0} " +
                            $"zoom={Globe.GetZoomLevel():0.00}");
            }, TimeSpan.FromSeconds(4.2));
        }
        else if (args.Contains("--view-api-test"))
        {
            // 视图 API 回归：切换保持缩放级别、SetView 原子定位、
            // 平面视口夹取不回写中心、低空 Pitch 反解后视线仍命中中心点
            Globe.SetView(10d, 20d, 4d);
            DispatcherTimer.RunOnce(() =>
            {
                Program.Log($"[VIEW] pre-layout setview level={Globe.GetZoomLevel():0.000} " +
                            $"center={Globe.CenterLatitude:0.####},{Globe.CenterLongitude:0.####} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(1));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.SetView(32d, 108d, 5d);
                Program.Log($"[VIEW] 3d setview level={Globe.GetZoomLevel():0.000} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(1.5));

            DispatcherTimer.RunOnce(() =>
            {
                var before = Globe.GetZoomLevel();
                Globe.SetFlatMode(true);
                Program.Log($"[VIEW] flat on level {before:0.000}->{Globe.GetZoomLevel():0.000} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(2.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.SetView(80d, 179d, 10d);
                Program.Log($"[VIEW] flat setview level={Globe.GetZoomLevel():0.000} " +
                            $"requested={Globe.CenterLatitude:0.####},{Globe.CenterLongitude:0.####} " +
                            $"effective={Globe.Camera.EffectiveCenterLatitude:0.####}," +
                            $"{Globe.Camera.EffectiveCenterLongitude:0.####}");
            }, TimeSpan.FromSeconds(3.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.ZoomToLevel(6d);
                Program.Log($"[VIEW] flat zoom-out level={Globe.GetZoomLevel():0.000} " +
                            $"requested={Globe.CenterLatitude:0.####},{Globe.CenterLongitude:0.####} " +
                            $"effective={Globe.Camera.EffectiveCenterLatitude:0.####}," +
                            $"{Globe.Camera.EffectiveCenterLongitude:0.####}");
            }, TimeSpan.FromSeconds(4.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.ZoomToLevel(10d);
                Program.Log($"[VIEW] flat zoom-in level={Globe.GetZoomLevel():0.000} " +
                            $"requested={Globe.CenterLatitude:0.####},{Globe.CenterLongitude:0.####} " +
                            $"effective={Globe.Camera.EffectiveCenterLatitude:0.####}," +
                            $"{Globe.Camera.EffectiveCenterLongitude:0.####}");
            }, TimeSpan.FromSeconds(5.5));

            DispatcherTimer.RunOnce(() =>
            {
                var before = Globe.GetZoomLevel();
                Globe.SetFlatMode(false);
                Program.Log($"[VIEW] flat off level {before:0.000}->{Globe.GetZoomLevel():0.000} " +
                            $"alt={Globe.Altitude / 1000d:0}km");
            }, TimeSpan.FromSeconds(6.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.Pitch = 50d;
                var hit = Globe.Camera.ScreenToGround(Globe.Bounds.Width / 2d, Globe.Bounds.Height / 2d,
                    Globe.Bounds.Width, Globe.Bounds.Height, out var point);
                Program.Log($"[VIEW] pitch high-alt input=50 effective={Globe.GetEffectivePitch():0.00} " +
                            $"center={hit} {point}");
            }, TimeSpan.FromSeconds(7.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.JumpTo(0d, 0d, 10_000d);
                Globe.Pitch = 60d;
                var hit = Globe.Camera.ScreenToGround(Globe.Bounds.Width / 2d, Globe.Bounds.Height / 2d,
                    Globe.Bounds.Width, Globe.Bounds.Height, out var point);
                Program.Log($"[VIEW] pitch input=60 effective={Globe.GetEffectivePitch():0.00} " +
                            $"center={hit} {point}");
            }, TimeSpan.FromSeconds(8));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.Pitch = 88d;
                var hit = Globe.Camera.ScreenToGround(Globe.Bounds.Width / 2d, Globe.Bounds.Height / 2d,
                    Globe.Bounds.Width, Globe.Bounds.Height, out var point);
                Program.Log($"[VIEW] pitch input=88 effective={Globe.GetEffectivePitch():0.00} " +
                            $"center={hit} {point}");
            }, TimeSpan.FromSeconds(9.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.JumpTo(0d, 0d, 9_500_000d);
                Globe.Pitch = 88d;
                var hit = Globe.Camera.ScreenToGround(Globe.Bounds.Width / 2d, Globe.Bounds.Height / 2d,
                    Globe.Bounds.Width, Globe.Bounds.Height, out var point);
                Program.Log($"[VIEW] pitch orbit-88 effective={Globe.GetEffectivePitch():0.00} " +
                            $"center={hit} {point}");
            }, TimeSpan.FromSeconds(10.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.SetFlatMode(true);
                Globe.SetView(0d, 179d, 10d);
                Globe.AutoRotate = true;
            }, TimeSpan.FromSeconds(11.5));

            DispatcherTimer.RunOnce(() =>
            {
                Globe.AutoRotate = false;
                Program.Log($"[VIEW] flat auto-rotate requested={Globe.CenterLongitude:0.####} " +
                            $"effective={Globe.EffectiveCenterLongitude:0.####} flat={Globe.IsFlatMode}");
            }, TimeSpan.FromSeconds(13.5));
        }
        else if (args.Contains("--geodesy-test"))
        {
            // 测地线数学回归：已知距离/面积、极区多边形补集归一、球冠面积、方形边长
            DispatcherTimer.RunOnce(() =>
            {
                var distance = Geodesy.Distance(new GeoPoint(39.9042d, 116.4074d),
                    new GeoPoint(31.2304d, 121.4737d));
                var polygon = Geodesy.PolygonArea(new[]
                {
                    new GeoPoint(30d, 0d), new GeoPoint(30d, 1d),
                    new GeoPoint(31d, 1d), new GeoPoint(31d, 0d)
                });
                var polar = Geodesy.PolygonArea(new[]
                {
                    new GeoPoint(80d, 0d), new GeoPoint(80d, 90d),
                    new GeoPoint(80d, 180d), new GeoPoint(80d, 270d)
                });
                var polarExpected = 2d * Math.PI * Geodesy.EarthRadius * Geodesy.EarthRadius *
                                    (1d - Math.Cos(10d * Math.PI / 180d));
                var circle = Geodesy.CircleArea(500_000d);
                var squareSide = Geodesy.SquareSideFromCorner(new GeoPoint(0d, 0d), new GeoPoint(1d, 1d));

                Program.Log($"[GEODESY] distance={distance:0}m polygon={polygon:0}m2 " +
                            $"polar={polar:0}m2 polarExpected={polarExpected:0}m2 " +
                            $"circle={circle:0}m2 circleExpected={Math.PI * 500_000d * 500_000d:0}m2 " +
                            $"squareSide={squareSide:0}m");
            }, TimeSpan.FromSeconds(1));
        }
        else if (args.Contains("--vector-seam-test"))
        {
            // 平面模式跨 ±180° 矢量回归：折线与多边形应拆到地图左右两侧，不能横贯整张地图
            var seamLayer = new GlobeLayer("跨 180° 矢量");

            var seamLine = new GlobePolylineVector
            {
                Stroke = new SolidColorBrush(Color.Parse("#FFFFCC80")),
                StrokeThickness = 2d,
                Label = "跨经线折线"
            };
            seamLine.AddPoint(0d, 175.3d).AddPoint(0d, 185.7d);
            seamLayer.Vectors.Add(seamLine);

            var seamPolygon = new GlobePolygonVector
            {
                Fill = new SolidColorBrush(Color.Parse("#33FF8A65")),
                Stroke = new SolidColorBrush(Color.Parse("#FFFF8A65")),
                Label = "跨经线多边形"
            };
            seamPolygon.AddPoint(-2d, 176d)
                       .AddPoint(2d, 178d)
                       .AddPoint(2d, -178d)
                       .AddPoint(-2d, -176d);
            seamLayer.Vectors.Add(seamPolygon);
            Globe.Layers.Add(seamLayer);

            DispatcherTimer.RunOnce(() => Globe.IsFlatMode = true, TimeSpan.FromSeconds(1));
            DispatcherTimer.RunOnce(() =>
            {
                // 缩小到全球范围：±180° 位于视口左右边缘，能直接看出是否横贯整屏
                Globe.Altitude = 45_000_000d;
                Globe.Camera.CenterLatitude = 0d;
                Globe.Camera.CenterLongitude = 0d;
                Globe.Refresh();
                Program.Log($"[VECTOR-SEAM] flat={Globe.IsFlatMode} alt={Globe.Altitude:0} " +
                            $"vectors={seamLayer.Vectors.Count}");
            }, TimeSpan.FromSeconds(1.5));
        }
        else if (args.Contains("--hover-test"))
        {
            // 模拟鼠标停在标记点上：验证接近提示、鼠标旁自定义浮层、最近标记点查找
            DispatcherTimer.RunOnce(() =>
            {
                var target = Globe.Layers.SelectMany(l => l.Markers).FirstOrDefault(m => m.Tag is "北京");
                if (target == null)
                    return;

                if (!Globe.Camera.ProjectGeo(target.Position, Globe.Bounds.Width, Globe.Bounds.Height,
                        out var sx, out var sy, out _))
                    return;

                // 鼠标落在图标中心（地表点 + 像素偏移），这样命中到的是图片标记而不是下方的形状标记
                var point = new Point(sx + target.ImageOffset.X, sy + target.ImageOffset.Y);
                Globe.UpdateHoverMarker(point);
                var nearest = Globe.FindNearestMarker(point, out var distance);
                ShowMouseTip(point, nearest, distance, target.Position);
                Program.Log($"[DEMO] hover-test @{point.X:0},{point.Y:0} nearest={nearest?.Tag} " +
                            $"distance={distance:0.0} hover={Globe.HoverMarker?.Tag}");
            }, TimeSpan.FromSeconds(2.5));
        }
        else if (args.Contains("--stats-test"))
        {
            // 性能面板冒烟：自动旋转 + 飞近上海，制造连续渲染与新瓦片读取，再输出一次快照
            DispatcherTimer.RunOnce(() => Globe.AutoRotate = true, TimeSpan.FromSeconds(1.2));
            DispatcherTimer.RunOnce(
                () => Globe.FlyTo(31.2304d, 121.4737d, 300_000d, TimeSpan.FromMilliseconds(1200)),
                TimeSpan.FromSeconds(2d));
            DispatcherTimer.RunOnce(() =>
            {
                var s = Globe.GetPerformanceSnapshot();
                Globe.AutoRotate = false;
                Program.Log($"[PERF] score={s.SmoothnessScore} fps={s.FramesPerSecond:0.0} frames={s.RenderedFrames} " +
                            $"frame={s.FrameMilliseconds:0.00}ms max={s.MaxFrameMilliseconds:0.00}ms " +
                            $"refresh={s.RefreshRateHz:0}Hz tiles={s.DrawnTiles}/{s.CachedTextures} failed={s.FailedTiles} " +
                            $"lod=z{s.MinZoom}-z{s.MaxZoom} select={s.SelectionMilliseconds:0.00}ms " +
                            $"loader=q{s.QueuedTiles}/l{s.LoadingTiles}/f{s.FailedTiles} " +
                            $"disk={s.DiskReadBytesPerSecond:0}B/s ({s.DiskTilesPerSecond:0}t/s, {s.DiskReadMilliseconds:0.0}ms) " +
                            $"net={s.NetworkBytesPerSecond:0}B/s ({s.NetworkTilesPerSecond:0}t/s, {s.NetworkReadMilliseconds:0.0}ms)");
            }, TimeSpan.FromSeconds(5));
        }
        else if (args.Contains("--hit-test"))
        {
            // 背面遮挡回归：先用旧帧缓存的位置做命中测试，再确认重画后仍查不到
            DispatcherTimer.RunOnce(() =>
            {
                var target = Globe.Layers.SelectMany(l => l.Markers).FirstOrDefault(m => m.Tag is "北京");
                if (target == null)
                    return;

                var width = Globe.Bounds.Width;
                var height = Globe.Bounds.Height;
                if (!Globe.Camera.ProjectGeo(target.Position, width, height, out var sx, out var sy, out _))
                    return;

                var stale = new Point(sx + target.ImageOffset.X, sy + target.ImageOffset.Y);

                // 把北京转到球体背面：此时 overlay 尚未重画，_markerHits 还是前视图的缓存
                Globe.JumpTo(39.9d, 116.4d + 180d, 9_500_000d);

                var staleHit = Globe.FindNearestMarker(stale, out var staleDistance);
                Globe.UpdateHoverMarker(stale);
                Program.Log($"[DEMO] hit-test stale-frame @{stale.X:0},{stale.Y:0} " +
                            $"nearest={staleHit?.Tag ?? "null"} distance={staleDistance:0.0} " +
                            $"hover={Globe.HoverMarker?.Tag ?? "null"}");

                DispatcherTimer.RunOnce(() =>
                {
                    var nearest = Globe.FindNearestMarker(stale, out var distance);
                    Program.Log($"[DEMO] hit-test after-repaint nearest={nearest?.Tag ?? "null"} " +
                                $"distance={distance:0.0} hover={Globe.HoverMarker?.Tag ?? "null"}");
                }, TimeSpan.FromSeconds(1.5));
            }, TimeSpan.FromSeconds(2));
        }
    }

    private void SetupGlobe()
    {
        Globe.CenterLatitude = 33d;
        Globe.CenterLongitude = 108d;
        Globe.Altitude = 9_500_000d;
        Globe.Pitch = 0d;
        Globe.StarIntensity = 1.0d;
        Globe.AtmosphereIntensity = 0.95d;
        Globe.LightingIntensity = 0.25d;
        Globe.MinAltitude = 2_000d;

        // 地图密钥从本地 keys.local.json 读取（已加入 .gitignore，不随仓库发布）
        var mapKeys = LocalMapKeys.Load();
        if (mapKeys.LoadedFrom != null)
            Program.Log("[DEMO] 已加载本地地图密钥配置：" + mapKeys.LoadedFrom);
        if (mapKeys.Error != null)
            Program.Log("[DEMO] 地图密钥配置读取失败：" + mapKeys.Error);

        // 底图优先级：本地 MBTiles > 星图地球（JPEG，跨平台）> 天地图
        if (File.Exists(MbTilesPath))
            _basemaps.Add(("本地 MBTiles", () => new MbTilesTileSource(MbTilesPath)));
        else
            Program.Log("[DEMO] MBTiles 未找到：" + MbTilesPath);

        if (mapKeys.Geovis.Count > 0)
        {
            // HTTP 源是通用的；服务地址、key 轮换由示例自行处理（库不再提供服务商工厂）
            _basemaps.Add(("星图地球", () => OnlineTileSources.Create(
                "https://api.open.geovisearth.com/pj/base/v1/2025/{z}/{x}/{y}" +
                $"?format=jpeg&tmsIds=w&token={PickKey(mapKeys.Geovis)}",
                Path.Combine(TileCacheRoot, "geovis"), maxZoom: 18,
                name: "星图地球卫星影像", userAgent: "Globe3D.Avalonia/1.0")));
        }

        if (mapKeys.Tianditu.Count > 0)
        {
            _basemaps.Add(("天地图", () => OnlineTileSources.Create(
                BuildTiandituUrl(PickKey(mapKeys.Tianditu)),
                Path.Combine(TileCacheRoot, "tianditu"), maxZoom: 18,
                name: "天地图卫星影像", userAgent: "Globe3D.Avalonia/1.0")));
        }

        if (mapKeys.Tianditu.Count == 0 && mapKeys.Geovis.Count == 0)
        {
            Program.Log("[DEMO] 未配置地图密钥：请将 keys.sample.json 复制为 keys.local.json " +
                        "并填入自己的天地图 tk / 星图地球 token（详见 README）");
        }

        ApplyBasemap(FindBasemapIndex());

        var cityLayer = new GlobeLayer("城市");
        AddCity(cityLayer, "北京", 39.9042, 116.4074, MarkerShape.Pin, "#FF6B35");
        AddCity(cityLayer, "上海", 31.2304, 121.4737, MarkerShape.Circle, "#FFC857");
        AddCity(cityLayer, "广州", 23.1291, 113.2644, MarkerShape.Circle, "#5AD2A0");
        AddCity(cityLayer, "成都", 30.5728, 104.0668, MarkerShape.Circle, "#7BB8FF");
        AddCity(cityLayer, "乌鲁木齐", 43.8256, 87.6168, MarkerShape.Diamond, "#C79BFF");
        AddCity(cityLayer, "哈尔滨", 45.8038, 126.5340, MarkerShape.Square, "#66E0E0");
        AddCity(cityLayer, "三亚", 18.2528, 109.5119, MarkerShape.Circle, "#FF8FB1");

        // 三维标记点：高度 400 km
        cityLayer.Markers.Add(new GlobeMarker
        {
            Position = new GeoPoint(35d, 118d, 400_000d),
            Label = "高空目标 400km",
            Shape = MarkerShape.Triangle,
            Fill = new SolidColorBrush(Color.Parse("#FF4D6D")),
            Size = 14d,
            ShowAltitudeLine = true
        });

        Globe.Layers.Add(cityLayer);

        // 图片标记：png / jpg / gif / svg 文件直接作为图标，可分别设置缩放与偏移
        var imageLayer = new GlobeLayer("图片标记");
        AddImageMarker(imageLayer, "北京", 39.9042d, 116.4074d, "pin.png", 0.52d,
            new Vector(0d, -26d), "PNG 图钉：北京（缩放 0.52，向上偏移 26px）");
        AddImageMarker(imageLayer, "上海", 31.2304d, 121.4737d, "radar.svg", 1.30d,
            new Vector(0d, -28d), "SVG 雷达：上海（矢量图标，缩放 1.30）");
        AddImageMarker(imageLayer, "广州", 23.1291d, 113.2644d, "target.jpg", 0.46d,
            new Vector(0d, -18d), "JPG 靶环：广州（缩放 0.46）");
        AddImageMarker(imageLayer, "成都", 30.5728d, 104.0668d, "dot.gif", 1.20d,
            new Vector(0d, -20d), "GIF 圆点：成都（缩放 1.20）");
        AddImageMarker(imageLayer, "三亚", 18.2528d, 109.5119d, "star.svg", 1.60d,
            new Vector(0d, -22d), "SVG 星标：三亚（缩放 1.60）");

        // 这个点关闭了接近提示：鼠标靠近时既不高亮也不弹提示框
        imageLayer.Markers.Add(new GlobeMarker
        {
            Position = new GeoPoint(43.8256d, 87.6168d),
            ImagePath = Path.Combine(AssetsDir, "pin.png"),
            ImageScale = 0.44d,
            ImageOffset = new Vector(0d, -22d),
            HoverTip = "这个点关闭了接近提示（ShowHoverTip = false）",
            ShowHoverTip = false,
            Tag = "乌鲁木齐"
        });

        Globe.Layers.Add(imageLayer);

        var regionLayer = new GlobeLayer("区域");
        var region = new GlobeRegion
        {
            Label = "示例区域",
            Fill = new SolidColorBrush(Color.Parse("#3348A0FF")),
            Stroke = new SolidColorBrush(Color.Parse("#FF9AD1FF")),
            StrokeThickness = 2d
        };
        region.AddPoint(28d, 100d)
              .AddPoint(34d, 98d)
              .AddPoint(36d, 110d)
              .AddPoint(31d, 114d)
              .AddPoint(27d, 108d);
        regionLayer.Regions.Add(region);

        // 跨 ±180° 经线的区域：填充应完整闭合在球面上，不能出现整球填充或空洞
        var seamRegion = new GlobeRegion
        {
            Label = "跨 180° 经线区域",
            Fill = new SolidColorBrush(Color.Parse("#55FFB74D")),
            Stroke = new SolidColorBrush(Color.Parse("#FFFFD08A")),
            StrokeThickness = 2d
        };
        seamRegion.AddPoint(10d, 176d)
                  .AddPoint(18d, 178d)
                  .AddPoint(20d, -178d)
                  .AddPoint(14d, -176d)
                  .AddPoint(6d, 178d);
        regionLayer.Regions.Add(seamRegion);
        if (!Environment.GetCommandLineArgs().Contains("--no-region"))
            Globe.Layers.Add(regionLayer);

        var labelLayer = new GlobeLayer("标注");
        labelLayer.Labels.Add(new GlobeLabel
        {
            Position = new GeoPoint(42d, 103d),
            Text = "内蒙古高原",
            FontSize = 13d,
            Foreground = new SolidColorBrush(Color.Parse("#FFE0B2"))
        });
        labelLayer.Labels.Add(new GlobeLabel
        {
            Position = new GeoPoint(22d, 108d),
            Text = "北部湾",
            FontSize = 13d,
            Foreground = new SolidColorBrush(Color.Parse("#B2EBF2"))
        });
        Globe.Layers.Add(labelLayer);

        // 矢量图层：圆形、镂空方形、多边形、折线；整层可见性由 GlobeLayer.IsVisible 控制
        var vectorLayer = new GlobeLayer("矢量图形");
        vectorLayer.Vectors.Add(new GlobeCircleVector
        {
            Center = new GeoPoint(39.9042d, 116.4074d),
            RadiusMeters = 260_000d,
            Fill = new SolidColorBrush(Color.Parse("#2E5AC8FF")),
            Stroke = new SolidColorBrush(Color.Parse("#FF5AC8FF")),
            StrokeThickness = 2d,
            Label = "圆形 · 260 km",
            LabelForeground = new SolidColorBrush(Color.Parse("#FFBFEAFF"))
        });
        vectorLayer.Vectors.Add(new GlobeSquareVector
        {
            Center = new GeoPoint(31.2304d, 121.4737d),
            SideMeters = 300_000d,
            Heading = 20d,
            Fill = null, // 镂空：只画边框
            Stroke = new SolidColorBrush(Color.Parse("#FFFFB74D")),
            StrokeThickness = 2d,
            DashStyle = DashStyle.Dash,
            Label = "方形（镂空）· 300 km",
            LabelForeground = new SolidColorBrush(Color.Parse("#FFFFD08A"))
        });

        var vectorPolygon = new GlobePolygonVector
        {
            Fill = new SolidColorBrush(Color.Parse("#3381C784")),
            Stroke = new SolidColorBrush(Color.Parse("#FF9BE8B6")),
            StrokeThickness = 2d,
            Label = "多边形矢量",
            LabelForeground = new SolidColorBrush(Color.Parse("#FFDDFBE7"))
        };
        vectorPolygon.AddPoint(28d, 100d)
                     .AddPoint(34d, 98d)
                     .AddPoint(36d, 109d)
                     .AddPoint(30d, 113d);
        vectorLayer.Vectors.Add(vectorPolygon);

        var vectorLine = new GlobePolylineVector
        {
            Stroke = new SolidColorBrush(Color.Parse("#FFE0B2")),
            StrokeThickness = 2d,
            DashStyle = DashStyle.Dot
        };
        vectorLine.AddPoint(23.1291d, 113.2644d)
                  .AddPoint(28.2282d, 112.9388d)
                  .AddPoint(30.5728d, 104.0668d)
                  .AddPoint(34.3416d, 108.9398d);
        vectorLayer.Vectors.Add(vectorLine);

        Globe.Layers.Add(vectorLayer);
        _vectorLayer = vectorLayer;
        Globe.ShowScaleBar = true;
        Globe.ShowZoomLevel = true;
    }

    private static string PickKey(IReadOnlyList<string> keys) => keys[Random.Shared.Next(keys.Count)];

    /// <summary>天地图 img_w WMTS 的通用 URL 模板；多个 tk 的轮换由示例自己实现。</summary>
    private static string BuildTiandituUrl(string token)
    {
        var subdomain = "t" + Random.Shared.Next(8);
        return $"https://{subdomain}.tianditu.gov.cn/img_w/wmts" +
               "?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
               "&LAYER=img&STYLE=default&TILEMATRIXSET=w&FORMAT=tiles" +
               "&TILEMATRIX={z}&TILEROW={y}&TILECOL={x}&tk=" + token;
    }

    /// <summary>演示用图标目录（构建时复制到输出目录）。</summary>
    private static readonly string AssetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");

    /// <summary>演示用图标：运行时画一个圆环徽标并编码成 PNG，再按文件流方式加载为 Bitmap。</summary>
    private static Bitmap CreateBadge(string text, Color fill)
    {
        const int size = 96;
        using var target = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96d, 96d));
        using (var context = target.CreateDrawingContext())
        {
            context.DrawEllipse(new SolidColorBrush(fill), new Pen(Brushes.White, 6d),
                new Point(size / 2d, size / 2d), 41d, 41d);

            var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
            var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, 40d, Brushes.White);
            context.DrawText(formatted,
                new Point((size - formatted.Width) / 2d, (size - formatted.Height) / 2d));
        }

        // 走一遍 PNG 编码/解码，确保演示的是真实的图片标记路径
        using var stream = new MemoryStream();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        stream.Position = 0;
        return new Bitmap(stream);
    }

    private static void AddImageMarker(GlobeLayer layer, string name, double latitude, double longitude,
        string fileName, double scale, Vector offset, string hoverTip)
    {
        var marker = new GlobeMarker
        {
            Position = new GeoPoint(latitude, longitude),
            ImagePath = Path.Combine(AssetsDir, fileName),
            ImageScale = scale,
            ImageOffset = offset,
            HoverTip = hoverTip,
            Tag = name,
            Size = 10d
        };

        // 素材缺失时回退到运行时生成的 PNG 徽标，保证示例不会因缺文件而看不到标记
        if (!File.Exists(marker.ImagePath))
        {
            marker.Image = CreateBadge(name[..1], Color.Parse("#546E7A"));
            marker.ImageScale = 0.34d;
        }

        layer.Markers.Add(marker);

        // 提前加载一次，把真正解码出的尺寸写进日志，方便核对 png/jpg/gif/svg 四条加载链路
        var image = marker.ResolveImage();
        Program.Log(image != null
            ? $"[DEMO] 图标 {fileName} -> {image.Size.Width:0}x{image.Size.Height:0}, 缩放 {scale:0.##}, 偏移 {offset.X:0},{offset.Y:0}"
            : $"[DEMO] 图标加载失败 {fileName}: {marker.ImageError}");
    }

    /// <summary>支持 --basemap=local|geovis|tianditu 指定启动时的底图。</summary>
    private int FindBasemapIndex()
    {
        var arg = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--basemap=", StringComparison.OrdinalIgnoreCase));
        if (arg == null)
            return 0;

        var key = arg["--basemap=".Length..].ToLowerInvariant();
        var namePart = key switch
        {
            "geovis" or "xingtu" => "星图",
            "tianditu" or "tdt" => "天地图",
            _ => "MBTiles"
        };

        for (var i = 0; i < _basemaps.Count; i++)
        {
            if (_basemaps[i].Name.Contains(namePart, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return 0;
    }

    /// <summary>切换底图；旧数据源在切换完成后释放。</summary>
    private void ApplyBasemap(int index)
    {
        if (_basemaps.Count == 0)
        {
            _activeBasemapName = "无（未配置数据源）";
            return;
        }

        index = ((index % _basemaps.Count) + _basemaps.Count) % _basemaps.Count;

        try
        {
            var source = _basemaps[index].Create();
            var previous = _activeSource;
            _activeSource = source;
            _basemapIndex = index;
            _activeBasemapName = _basemaps[index].Name;
            Globe.TileSource = source;
            (previous as IDisposable)?.Dispose();
            var info = source.Info;
            Program.Log($"[DEMO] basemap -> {info.Name} [{info.CoordinateSystem}] " +
                        $"(z{info.MinZoom}-z{info.MaxZoom})");
        }
        catch (Exception ex)
        {
            Program.Log("[DEMO] basemap failed: " + ex.Message);
        }
    }

    private static void AddCity(GlobeLayer layer, string name, double latitude, double longitude,
        MarkerShape shape, string color)
    {
        layer.Markers.Add(new GlobeMarker
        {
            Position = new GeoPoint(latitude, longitude, 0d),
            Label = name,
            Shape = shape,
            Fill = new SolidColorBrush(Color.Parse(color)),
            Stroke = Brushes.White,
            Size = 11d,
            FontSize = 12d,
            ToolTip = name
        });
    }

    private void HookEvents()
    {
        var statusText = this.FindControl<TextBlock>("StatusText")!;
        var hintBorder = this.FindControl<Border>("HintBorder")!;
        var hintText = this.FindControl<TextBlock>("HintText")!;

        _mouseTip = this.FindControl<Border>("MouseTip");
        _mouseTipTitle = this.FindControl<TextBlock>("MouseTipTitle");
        _mouseTipDetail = this.FindControl<TextBlock>("MouseTipDetail");

        // 鼠标移动事件：靠近标记点时在鼠标旁展示自定义内容
        Globe.GlobePointerMoved += (_, e) =>
        {
            if (Globe.ActiveTool != GlobeTool.None)
            {
                if (_mouseTip != null)
                    _mouseTip.IsVisible = false;
                return;
            }

            ShowMouseTip(e.ScreenPosition, e.NearestMarker, e.NearestDistance, e.Location);
        };

        Globe.MarkerClicked += (_, e) =>
        {
            hintBorder.IsVisible = true;
            var name = e.Marker.Tag as string ?? e.Marker.Label ?? "(未命名)";
            var nearest = Globe.FindNearestMarker(e.Marker.Position.Latitude, e.Marker.Position.Longitude);
            hintText.Text = $"标记：{name}  {e.Marker.Position}  最近标记：{nearest?.Tag ?? "-"}";
        };

        Globe.MarkerHoverChanged += (_, e) =>
        {
            if (e.Marker is { } marker)
            {
                hintBorder.IsVisible = true;
                hintText.Text = $"接近：{marker.Tag as string ?? marker.HoverTip ?? marker.Label ?? "(标记点)"}";
            }
        };

        Globe.GlobeClicked += (_, e) =>
        {
            hintBorder.IsVisible = true;
            if (e.Location is { } p)
            {
                // 点击空白处也能找到最近的标记点对象（按地表大圆距离）
                var nearest = Globe.FindNearestMarker(p.Latitude, p.Longitude);
                hintText.Text = $"点击地表：纬度 {p.Latitude:0.0000}  经度 {p.Longitude:0.0000}  " +
                                $"最近标记：{nearest?.Tag as string ?? "-"}";
            }
            else
            {
                hintText.Text = "点击：太空区域";
            }
        };

        Globe.RenderingError += (_, message) => statusText.Text = "渲染错误：" + message;

        this.FindControl<Button>("ResetButton")!.Click += (_, _) =>
        {
            // 同时复位中心坐标、缩放、俯仰与航向（东西南北方向）
            Globe.ResetView(33d, 108d, 9_500_000d);
        };

        this.FindControl<Button>("FlyButton")!.Click += (_, _) =>
        {
            Globe.FlyTo(31.2304, 121.4737, 1_200_000d, TimeSpan.FromMilliseconds(1400));
        };

        var rotateButton = this.FindControl<Button>("RotateButton")!;
        rotateButton.Click += (_, _) =>
        {
            Globe.AutoRotate = !Globe.AutoRotate;
            rotateButton.Content = Globe.AutoRotate ? "停止旋转" : "自动旋转";
        };

        var basemapButton = this.FindControl<Button>("BasemapButton")!;
        if (_basemaps.Count > 0)
            basemapButton.Content = "底图：" + _basemaps[_basemapIndex].Name;
        else
        {
            basemapButton.Content = "底图：未配置";
            basemapButton.IsEnabled = false;
        }

        basemapButton.Click += (_, _) =>
        {
            if (_basemaps.Count == 0)
                return;

            ApplyBasemap(_basemapIndex + 1);
            basemapButton.Content = "底图：" + _basemaps[_basemapIndex].Name;
        };

        // 性能面板：演示 ShowPerformancePanel 开关
        var statsButton = this.FindControl<Button>("StatsButton")!;
        Globe.ShowPerformancePanel = true;
        statsButton.Click += (_, _) =>
        {
            Globe.ShowPerformancePanel = !Globe.ShowPerformancePanel;
            statsButton.Content = Globe.ShowPerformancePanel ? "性能面板：开" : "性能面板：关";
        };

        // 平面模式：演示 IsFlatMode 开关
        var flatButton = this.FindControl<Button>("FlatButton")!;
        flatButton.Click += (_, _) =>
        {
            Globe.IsFlatMode = !Globe.IsFlatMode;
            flatButton.Content = Globe.IsFlatMode ? "三维模式" : "平面模式";
        };

        // 比例尺开关
        var scaleButton = this.FindControl<Button>("ScaleButton")!;
        scaleButton.Content = Globe.ShowScaleBar ? "比例尺：开" : "比例尺：关";
        scaleButton.Click += (_, _) =>
        {
            Globe.ShowScaleBar = !Globe.ShowScaleBar;
            scaleButton.Content = Globe.ShowScaleBar ? "比例尺：开" : "比例尺：关";
        };

        // 矢量图层整体显示/隐藏：修改 IsVisible 后由控件自动重绘
        var vectorLayerButton = this.FindControl<Button>("VectorLayerButton")!;
        vectorLayerButton.Click += (_, _) =>
        {
            if (_vectorLayer == null)
                return;

            _vectorLayer.IsVisible = !_vectorLayer.IsVisible;
            vectorLayerButton.Content = _vectorLayer.IsVisible ? "矢量图层：开" : "矢量图层：关";
            hintBorder.IsVisible = true;
            hintText.Text = $"矢量图层：{(_vectorLayer.IsVisible ? "显示" : "隐藏")}";
        };

        // 测量工具：再次点击同一个按钮回到 None
        RegisterToolButton("DistanceButton", GlobeTool.Distance, "距离");
        RegisterToolButton("PolygonButton", GlobeTool.AreaPolygon, "多边形");
        RegisterToolButton("CircleButton", GlobeTool.AreaCircle, "圆形");
        RegisterToolButton("SquareButton", GlobeTool.AreaSquare, "方形");
        UpdateToolButtons();

        // 按缩放级别缩放：四舍五入到整数级别后加减 1，平滑飞行
        this.FindControl<Button>("ZoomOutButton")!.Click += (_, _) => ZoomByLevel(-1d);
        this.FindControl<Button>("ZoomInButton")!.Click += (_, _) => ZoomByLevel(1d);

        this.FindControl<Button>("ClearMeasureButton")!.Click += (_, _) =>
        {
            Globe.ClearMeasurements();
            hintBorder.IsVisible = true;
            hintText.Text = "已清除全部测量结果";
        };

        // GIS 矢量图层：GeoJSON / KML / KMZ / GPX / Shapefile / CSV
        this.FindControl<Button>("GisVectorButton")!.Click += async (_, _) =>
        {
            var path = await PickFileAsync("加载矢量数据",
                ["*.geojson", "*.json", "*.kml", "*.kmz", "*.gpx", "*.shp", "*.csv", "*.txt"]);
            if (path == null)
                return;

            try
            {
                var layer = await GlobeLayer.LoadAsync(path);
                Globe.Layers.Add(layer);
                hintBorder.IsVisible = true;
                hintText.Text = $"矢量图层：{layer.Name}（点 {layer.Markers.Count}，线/面 {layer.Vectors.Count}）";
            }
            catch (Exception ex)
            {
                hintBorder.IsVisible = true;
                hintText.Text = "加载矢量数据失败：" + ex.Message;
            }
        };

        // GIS 栅格图层：GeoTIFF / 配准图像 / ASCII Grid，叠加在底图之上
        this.FindControl<Button>("GisRasterButton")!.Click += async (_, _) =>
        {
            var path = await PickFileAsync("加载栅格数据",
                ["*.tif", "*.tiff", "*.asc", "*.png", "*.jpg", "*.jpeg", "*.bmp"]);
            if (path == null)
                return;

            try
            {
                var layer = await Globe.AddRasterLayerAsync(path);
                hintBorder.IsVisible = true;
                hintText.Text = $"栅格图层：{layer.Name}（{layer.Raster?.Width}×{layer.Raster?.Height}）";
            }
            catch (Exception ex)
            {
                hintBorder.IsVisible = true;
                hintText.Text = "加载栅格数据失败：" + ex.Message;
            }
        };

        // 热力图原型：城市周边的加权点数据 → 密度场 → 色带栅格，走现有 RasterLayers 叠加路径
        this.FindControl<Button>("HeatmapButton")!.Click += (_, _) =>
        {
            try
            {
                var points = CreateHeatmapSamplePoints();
                var options = CreateHeatmapSampleOptions();
                var raster = HeatmapRasterBuilder.Build(points, options);
                if (_heatmapLayer == null)
                {
                    _heatmapLayer = new GlobeRasterLayer(raster, "城市热力图");
                    Globe.RasterLayers.Add(_heatmapLayer);
                    Globe.FlyTo(32d, 112d, 4_000_000d, TimeSpan.FromMilliseconds(1200));
                }
                else
                {
                    // 复用图层：赋新栅格会触发瓦片纹理重建，不会重复堆叠
                    _heatmapLayer.Raster = raster;
                }

                hintBorder.IsVisible = true;
                hintText.Text = $"热力图：{points.Count} 个点，密度网格 {raster.Width}×{raster.Height}";
                Program.Log($"[HEATMAP] points={points.Count} grid={raster.Width}x{raster.Height} " +
                            $"bounds={raster.Bounds}");
            }
            catch (Exception ex)
            {
                hintBorder.IsVisible = true;
                hintText.Text = "生成热力图失败：" + ex.Message;
            }
        };

        // 运动图层：示例线路 + 小车，点击切换播放/暂停
        this.FindControl<Button>("MotionButton")!.Click += (_, _) =>
        {
            if (_carMotion == null)
            {
                _carMotion = AddMotionDemo();
                _carMotion.Play();
                Globe.FlyTo(31.236d, 121.494d, 24_000d, TimeSpan.FromMilliseconds(1200));
            }
            else if (_carMotion.IsPlaying)
            {
                _carMotion.Pause();
            }
            else
            {
                _carMotion.Play();
            }

            var button = this.FindControl<Button>("MotionButton")!;
            button.Content = _carMotion.IsPlaying ? "运动：暂停" : "运动：播放";
            hintBorder.IsVisible = true;
            hintText.Text = $"运动图层：{(_carMotion.IsPlaying ? "播放中" : "已暂停")} " +
                            $"进度 {_carMotion.Progress:P0}";
        };

        // 运动压力测试：在 1k / 10k 目标之间切换，性能快照写入 demo.log
        var stressButton = this.FindControl<Button>("MotionStressButton")!;
        stressButton.Click += (_, _) =>
        {
            var next = _stressLayer switch
            {
                null => 1000,
                { Motions.Count: <= 1000 } => 10000,
                _ => 1000
            };

            RunMotionStressStage(next);
            stressButton.Content = next == 1000 ? "压力：1k" : "压力：10k";
            hintBorder.IsVisible = true;
            hintText.Text = $"运动压力：{next:N0} 个目标（性能快照见 demo.log）";
            DispatcherTimer.RunOnce(() => LogMotionStressSnapshot($"{next}-button"),
                TimeSpan.FromSeconds(2d));
        };

        // 60 Hz 基准：10k 目标稳定后采样 UI 构建耗时，判定是否落在 16.7 ms 帧预算内
        this.FindControl<Button>("MotionBenchButton")!.Click += (_, _) =>
        {
            RunMotionStressStage(10000);
            hintBorder.IsVisible = true;
            hintText.Text = "运动基准：10k 目标，5 秒后输出 [MOTION-BENCH]（demo.log）";
            DispatcherTimer.RunOnce(StartMotionBenchSampling, TimeSpan.FromSeconds(3d));
        };

        Globe.MotionClicked += (_, e) =>
        {
            hintBorder.IsVisible = true;
            hintText.Text = $"运动元素：{e.Element.Name ?? "未命名"}  进度 {e.Element.Progress:P0}";
        };

        Globe.MeasurementCompleted += (_, e) =>
        {
            hintBorder.IsVisible = true;
            hintText.Text = $"测量完成：{e.Measurement.Tool} {e.Measurement.Text}";
            Program.Log($"[MEASURE] {e.Measurement.Tool} {e.Measurement.Text} " +
                        $"points={e.Measurement.Points.Count} area={e.Measurement.AreaSquareMeters:0}" +
                        $" length={e.Measurement.LengthMeters:0}");
        };
    }

    private async Task<string?> PickFileAsync(string title, string[] patterns)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(title) { Patterns = patterns }]
        });

        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    /// <summary>热力图示例参数：200 km 影响半径、4 km 网格，默认视角下各城市群色带清晰可辨。</summary>
    private static HeatmapRasterOptions CreateHeatmapSampleOptions() => new()
    {
        RadiusMeters = 200_000d,
        CellSizeMeters = 4_000d,
        ColorRamp = GeoRasterColorRamp.Jet,
        Opacity = 0.85d
    };

    /// <summary>
    /// 热力图示例数据：主要城市周边按权重散布的随机点，
    /// 用固定种子保证每次点击生成的图形一致，方便对比色带与平滑参数。
    /// </summary>
    private static List<HeatmapPoint> CreateHeatmapSamplePoints()
    {
        (double Latitude, double Longitude, int Count, double Weight, double Spread)[] clusters =
        [
            (39.90d, 116.41d, 160, 1.0d, 0.9d), // 北京
            (39.13d, 117.20d, 90, 0.7d, 0.6d),   // 天津
            (31.23d, 121.47d, 200, 1.2d, 0.8d),  // 上海
            (30.27d, 120.16d, 110, 0.8d, 0.7d),  // 杭州
            (23.13d, 113.26d, 180, 1.1d, 0.8d),  // 广州
            (22.54d, 114.06d, 170, 1.0d, 0.5d),  // 深圳
            (30.57d, 104.07d, 120, 0.8d, 0.8d),  // 成都
            (29.56d, 106.55d, 110, 0.7d, 0.7d),  // 重庆
            (30.59d, 114.31d, 130, 0.9d, 0.8d),  // 武汉
            (34.34d, 108.94d, 90, 0.6d, 0.7d)    // 西安
        ];

        var random = new Random(20261125);
        var points = new List<HeatmapPoint>();
        foreach (var (latitude, longitude, count, weight, spread) in clusters)
        {
            for (var i = 0; i < count; i++)
            {
                // 圆盘内均匀采样，避免所有点挤在中心形成尖峰
                var angle = random.NextDouble() * Math.PI * 2d;
                var distance = Math.Sqrt(random.NextDouble()) * spread;
                points.Add(new HeatmapPoint(
                    new GeoPoint(latitude + Math.Sin(angle) * distance,
                        longitude + Math.Cos(angle) * distance),
                    weight * (0.5d + random.NextDouble())));
            }
        }

        return points;
    }

    /// <summary>
    /// 运动图层示例：上海人民广场到世纪公园附近的折线路径 + 小车图标。
    /// 车头默认朝上（SVG 素材），ScreenTangent 模式会按线路屏幕走势旋转。
    /// </summary>
    private GlobeMotionElement AddMotionDemo()
    {
        var path = new GlobeMotionPath()
            .AddPoint(31.2304d, 121.4737d) // 人民广场
            .AddPoint(31.2332d, 121.4806d)
            .AddPoint(31.2366d, 121.4874d)
            .AddPoint(31.2400d, 121.4938d) // 外滩
            .AddPoint(31.2386d, 121.5018d)
            .AddPoint(31.2344d, 121.5092d)
            .AddPoint(31.2288d, 121.5162d); // 世纪公园

        var layer = new GlobeLayer("运动图层");
        var route = new GlobePolylineVector
        {
            Stroke = new SolidColorBrush(Color.Parse("#5AC8FF")),
            StrokeThickness = 2d,
            DashStyle = DashStyle.Dash
        };
        foreach (var point in path.Points)
            route.AddPoint(point.Latitude, point.Longitude);
        layer.Vectors.Add(route);

        var motion = new GlobeMotionElement
        {
            Name = "示例小车",
            Path = path,
            ImagePath = Path.Combine(AssetsDir, "car.svg"),
            Size = 34d,
            Duration = TimeSpan.FromSeconds(14d),
            Loop = GlobeMotionLoop.Loop,
            Orientation = GlobeMotionOrientation.ScreenTangent
        };
        motion.Completed += (_, _) =>
            Program.Log($"[MOTION] completed progress={motion.Progress:0.###}");
        layer.Motions.Add(motion);

        Globe.Layers.Add(layer);
        _carMotion = motion;
        return motion;
    }

    private void LogMotionState(string stage)
    {
        if (_carMotion == null)
            return;

        var distance = _carMotion.Progress * _carMotion.Path.LengthMeters;
        var position = _carMotion.Path.GetPosition(distance, out var bearing);
        Program.Log($"[MOTION] {stage} progress={_carMotion.Progress:0.###} " +
                    $"pos={position.Latitude:0.#####},{position.Longitude:0.#####} " +
                    $"bearing={bearing:0.0} playing={_carMotion.IsPlaying} " +
                    $"diag={Globe.GetMotionDiagnostics()}");
    }

    /// <summary>生成压力测试图层：共享 4 个图标，随机两段短路径，进度随机。</summary>
    private GlobeLayer CreateMotionStressLayer(int count)
    {
        var icons = new IImage[]
        {
            MarkerImage.Load(Path.Combine(AssetsDir, "car.svg")),
            MarkerImage.Load(Path.Combine(AssetsDir, "radar.svg")),
            MarkerImage.Load(Path.Combine(AssetsDir, "star.svg")),
            MarkerImage.Load(Path.Combine(AssetsDir, "pin.png"))
        };

        var random = new Random(20261126 + count);
        var layer = new GlobeLayer($"运动压力 {count}");

        for (var i = 0; i < count; i++)
        {
            var latitude = 20d + random.NextDouble() * 25d;
            var longitude = 95d + random.NextDouble() * 30d;
            var start = new GeoPoint(latitude, longitude);
            var end = Geodesy.Destination(start, 80_000d + random.NextDouble() * 320_000d,
                random.NextDouble() * 360d);

            var motion = new GlobeMotionElement
            {
                Path = new GlobeMotionPath().AddPoint(start).AddPoint(end),
                Image = icons[i % icons.Length],
                Size = 10d + i % 4 * 2d,
                Duration = TimeSpan.FromSeconds(30d + random.NextDouble() * 40d),
                Loop = GlobeMotionLoop.Loop,
                Orientation = GlobeMotionOrientation.ScreenTangent
            };

            motion.Seek(random.NextDouble());
            layer.Motions.Add(motion);
        }

        return layer;
    }

    /// <summary>替换当前压力图层并强制 GL billboard；目标数量为 1000 或 10000。</summary>
    private void RunMotionStressStage(int count)
    {
        if (_stressLayer != null)
        {
            Globe.Layers.Remove(_stressLayer);
            _stressLayer = null;
        }

        if (Globe.IsFlatMode)
            Globe.SetFlatMode(false);

        var started = Stopwatch.GetTimestamp();
        var layer = CreateMotionStressLayer(count);
        var createdMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        _stressLayer = layer;
        Globe.MotionRenderMode = GlobeMotionRenderMode.Billboard;
        Globe.Layers.Add(layer);

        foreach (var motion in layer.Motions)
            motion.Play();

        Globe.FlyTo(32d, 110d, 4_500_000d, TimeSpan.FromMilliseconds(800));
        Program.Log($"[MOTION-STRESS] created count={count} createMs={createdMilliseconds:0.0} " +
                    $"diag={Globe.GetMotionDiagnostics()}");
    }

    /// <summary>输出运动渲染性能快照：FPS/帧耗时 + 实例、采样、批次、纹理与构建/上传/绘制耗时。</summary>
    private void LogMotionStressSnapshot(string stage)
    {
        var perf = Globe.GetPerformanceSnapshot();
        var motion = Globe.GetMotionPerformanceSnapshot();

        // FPS 按两次日志之间的渲染帧数计算：GetPerformanceSnapshot 的共享采样窗口
        // 会被状态栏定时器重置，单独取会因窗口过短显示 0
        var now = Stopwatch.GetTimestamp();
        var fps = perf.FramesPerSecond;
        if (_stressFramesTimestamp != 0)
        {
            var seconds = Stopwatch.GetElapsedTime(_stressFramesTimestamp, now).TotalSeconds;
            if (seconds > 0.2d)
                fps = (perf.RenderedFrames - _stressFrames) / seconds;
        }

        _stressFrames = perf.RenderedFrames;
        _stressFramesTimestamp = now;
        Program.Log($"[MOTION-STRESS] {stage} fps={fps:0.0} " +
                    $"frameMs={perf.FrameMilliseconds:0.00} maxMs={perf.MaxFrameMilliseconds:0.00} " +
                    $"tiles={perf.DrawnTiles} backend={motion.Backend} " +
                    $"visible={motion.VisibleMotions} instances={motion.BillboardInstances} " +
                    $"sampled={motion.SampledMotions} " +
                    $"batches={motion.Batches} textures={motion.Textures} " +
                    $"buildMs={motion.BuildMilliseconds:0.00} " +
                    $"uploadMs={motion.UploadMilliseconds:0.00} " +
                    $"drawMs={motion.DrawMilliseconds:0.00} " +
                    $"instanceKB={motion.InstanceBufferBytes / 1024}");
    }

    /// <summary>
    /// 60 Hz 基准：按 20 ms 间隔采样 240 次（约 5 秒），统计 UI 构建耗时的平均值/95 分位/最大值，
    /// 并结合 GL 帧耗时判定是否落在 16.7 ms 帧预算内。
    /// </summary>
    private void StartMotionBenchSampling()
    {
        var samples = new List<double>(240);
        var sampledCounts = new List<int>(240);
        var startPerf = Globe.GetPerformanceSnapshot();
        var startTimestamp = Stopwatch.GetTimestamp();
        DispatcherTimer? timer = null;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) =>
        {
            var motion = Globe.GetMotionPerformanceSnapshot();
            if (motion.Backend != GlobeMotionRenderMode.Billboard || motion.BillboardInstances == 0)
                return;

            samples.Add(motion.BuildMilliseconds);
            sampledCounts.Add(motion.SampledMotions);
            if (samples.Count < 240)
                return;

            timer!.Stop();
            var sorted = samples.OrderBy(value => value).ToList();
            var p95 = sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95d))];
            var perf = Globe.GetPerformanceSnapshot();
            var seconds = Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds;
            var fps = seconds > 0d ? (perf.RenderedFrames - startPerf.RenderedFrames) / seconds : 0d;
            const double budget = 1000d / 60d;
            Program.Log($"[MOTION-BENCH] samples={sorted.Count} seconds={seconds:0.0} " +
                        $"stagger={Globe.MotionStaggerFrames} " +
                        $"buildAvgMs={samples.Average():0.00} buildP95Ms={p95:0.00} buildMaxMs={sorted[^1]:0.00} " +
                        $"sampledAvg={sampledCounts.Average():0.0} instances={motion.BillboardInstances} " +
                        $"frameAvgMs={perf.FrameMilliseconds:0.00} frameMaxMs={perf.MaxFrameMilliseconds:0.00} " +
                        $"fps={fps:0.0} budget60Ok={p95 + perf.FrameMilliseconds <= budget}");
        });
        timer.Start();
    }

    private void ZoomByLevel(double delta)
    {
        var level = Globe.GetZoomLevel();
        if (!double.IsFinite(level))
            return;

        Globe.ZoomToLevel(Math.Round(level) + delta, TimeSpan.FromMilliseconds(320));
        var hint = this.FindControl<TextBlock>("ToolHintText");
        if (hint != null)
            hint.Text = $"缩放级别：{Globe.GetZoomLevel():0.0} → {Math.Round(level) + delta:0.0}";
    }

    /// <summary>把一个工具按钮注册到 <see cref="GlobeView.ActiveTool"/>：再次点击同一按钮取消工具。</summary>
    private void RegisterToolButton(string name, GlobeTool tool, string label)
    {
        var button = this.FindControl<Button>(name);
        if (button == null)
            return;

        button.Content = label;
        _toolButtons[button] = tool;
        button.Click += (_, _) =>
        {
            Globe.ActiveTool = Globe.ActiveTool == tool ? GlobeTool.None : tool;
            UpdateToolButtons();
        };
    }

    private void UpdateToolButtons()
    {
        foreach (var (button, tool) in _toolButtons)
        {
            var label = tool switch
            {
                GlobeTool.Distance => "距离",
                GlobeTool.AreaPolygon => "多边形",
                GlobeTool.AreaCircle => "圆形",
                GlobeTool.AreaSquare => "方形",
                _ => tool.ToString()
            };

            button.Content = Globe.ActiveTool == tool ? "● " + label : label;
        }

        var hint = this.FindControl<TextBlock>("ToolHintText");
        if (hint == null)
            return;

        hint.Text = Globe.ActiveTool switch
        {
            GlobeTool.Distance => "距离：单击落点，双击/右键完成",
            GlobeTool.AreaPolygon => "多边形面积：单击落点，双击/右键完成",
            GlobeTool.AreaCircle => "圆形面积：先点圆心，再点圆周",
            GlobeTool.AreaSquare => "方形面积：先点中心，再点边界点（正北朝上）",
            _ => "单击落点 · 双击/右键完成 · Esc 取消"
        };
    }

    /// <summary>鼠标旁的自定义浮层：靠近标记点时显示名称与距离，否则隐藏。</summary>
    private void ShowMouseTip(Point screenPosition, GlobeMarker? marker, double distance, GeoPoint? location)
    {
        if (_mouseTip == null)
            return;

        if (marker == null || distance > Globe.MarkerHoverRadius)
        {
            _mouseTip.IsVisible = false;
            return;
        }

        if (_mouseTipTitle != null)
            _mouseTipTitle.Text = marker.Tag as string ?? marker.Label ?? "标记点";

        if (_mouseTipDetail != null)
        {
            _mouseTipDetail.Text = location is { } geo
                ? $"距离 {distance:0}px · {geo.Latitude:0.00}°, {geo.Longitude:0.00}°"
                : $"距离 {distance:0}px";
        }

        // 放在库内自绘提示框的下方（鼠标右下 18/78 像素），靠近屏幕边缘时翻到另一侧
        var width = Globe.Bounds.Width;
        var height = Globe.Bounds.Height;
        var x = screenPosition.X + 18d;
        var y = screenPosition.Y + 78d;
        if (x > width - 200d)
            x = Math.Max(4d, screenPosition.X - 200d);
        if (y > height - 70d)
            y = Math.Max(4d, screenPosition.Y - 120d);

        _mouseTip.Margin = new Thickness(x, y, 0d, 0d);
        _mouseTip.IsVisible = true;
    }

    private void StartStatusTimer()
    {
        var statusText = this.FindControl<TextBlock>("StatusText")!;
        var lastHistogram = string.Empty;
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) =>
        {
            var (zoom, tiles, textures, failed) = Globe.GetDiagnostics();
            var (lodMin, lodMax) = Globe.GetDrawnZoomRange();
            var lod = lodMin < 0 ? $"z{zoom}" : $"z{lodMin}-z{lodMax}";
            var level = Globe.GetZoomLevel();
            var levelText = double.IsFinite(level) ? level.ToString("0.0") : "-";
            statusText.Text =
                $"纬度 {Globe.EffectiveCenterLatitude:0.00}°  经度 {Globe.EffectiveCenterLongitude:0.00}°  " +
                $"高度 {Globe.Altitude / 1000d:N0} km  层级 {lod}  缩放 {levelText}  " +
                $"绘制瓦片 {tiles}  纹理 {textures}  失败 {failed}  " +
                $"底图 {_activeBasemapName}";

            var histogram = Globe.GetDrawnLevelHistogram();
            if (histogram.Count > 0)
            {
                var detail = string.Join(" ", histogram.Select(h => $"z{h.Level}:{h.Count}"));
                var selectionMs = Globe.GetLastSelectionMilliseconds();
                if (detail != lastHistogram || selectionMs > 4d)
                {
                    lastHistogram = detail;
                    Program.Log($"[LOD] {detail} 选瓦片 {selectionMs:0.00} ms " +
                                 $"@{Globe.EffectiveCenterLatitude:0.0},{Globe.EffectiveCenterLongitude:0.0} " +
                                 $"alt={Globe.Altitude / 1000d:0}km");
                }
            }
        });
        timer.Start();
    }

    private static double ParseAutoCloseSeconds()
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--auto-close" && double.TryParse(args[i + 1], out var seconds))
                return seconds;
        }

        return 0;
    }
}
