# 更新记录

本文件格式参考 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循 [语义化版本](https://semver.org/lang/zh-CN/)。

## [3.2.0] - 2026-11-26

### 新增

- **点数据热力图**：`HeatmapRasterBuilder` 把带权重的点按影响半径生成 Web 墨卡托密度场，
  经可分离平滑与色带映射得到 `GeoRaster`，通过 `GlobeView.AddHeatmapLayer` / `RasterLayers`
  叠加在底图之上，显隐与透明度复用栅格图层能力；支持 `MaxDensity` 固定归一化、
  `MinDensity` 透明阈值与 Gray / Terrain / Jet / CoolWarm 色带；示例工具栏新增「热力图示例」
  按钮与 `--heatmap-test` 回归参数，[docs/gis-formats.md](docs/gis-formats.md) 增加用法说明
- **运动图层**：`GlobeLayer.Motions` 支持沿大圆折线路径移动的图标；`GlobeMotionPath` 提供累计长度与
  按距离取点/方位角，`GlobeMotionElement` 支持 `ScreenTangent`（按线路屏幕走势转向）/ `NorthUp` /
  `Fixed`、播放/暂停/停止/`Seek`、`None` / `Loop` / `PingPong` 与 `Completed` 事件；
  `GlobeView.MotionClicked` / `HitTestMotion`；示例工具栏新增「运动示例」按钮与 `--motion-test`，
  说明见 [docs/motion-path.md](docs/motion-path.md)
- **运动 billboard 后端**：`MotionRenderMode`（Auto / Overlay / Billboard）与 `BillboardThreshold`，
  GL 实例化 billboard 在球体与大气之间绘制，按图标纹理分批、深度测试遮挡；SVG/位图图标自动栅格化；
  平面模式或 GL 未就绪时自动回退 2D 叠加层；示例新增 `--motion-gl-test`
- **运动性能快照与压力 Demo**：`GlobeView.GetMotionPerformanceSnapshot()` 返回可见元素数、
  实例槽位数、本帧重采样数、draw 批次、纹理数、UI 构建耗时、实例上传/绘制耗时与实例缓冲字节数；
  示例新增「压力：1k/10k」按钮与 `--motion-stress-test`（1k→10k 两阶段，写入 `[MOTION-STRESS]` 日志）；
  实测 10k 目标为 4 批、429 KB 实例缓冲，GL 上传/绘制 <0.2 ms
- **billboard 投影/朝向下放顶点着色器**：每实例只上传世界中心、前向参考点、尺寸与旋转模式，
  屏幕投影、视口裁剪与屏幕切线全部在顶点着色器计算；运动元素按（图标, 尺寸）缓存栅格化结果
  与绘制宽高，10k 目标的 UI 构建从约 17 ms 降到约 5 ms（实测 5.0–5.1 ms），实例缓冲为
  11 floats/实例，CPU 成本不再随屏幕投影增长
- **运动 billboard 错帧刷新与 60 Hz 基准**：相机与视口静止时每帧只重采样 1/3 的 billboard 槽位，
  其余槽位复用上一帧世界坐标；相机/视口/集合/样式变化时全量重采样，背面元素保留零尺寸占位
  以保持槽位序号稳定；新增 `MotionStaggerFrames`（默认 3，设为 1 即关闭错帧）；
  图标、绘制尺寸与旋转参数改为按元素缓存，只在 `Refresh()` / 集合变更时重建；
  `GetMotionPerformanceSnapshot()` 新增 `SampledMotions`。10k 目标 Debug 构建由 5.0 ms 降至
  约 2.3 ms（p95 3.5 ms），Release 约 0.8 ms（p95 2.0 ms）；关闭错帧（`MotionStaggerFrames = 1`）
  为 Debug 约 4.4 ms / Release 约 1.4 ms，与约 2.0–2.8 ms 的 GL 帧合计仍远低于 16.7 ms；
  示例新增「基准：10k·60Hz」按钮与 `--motion-bench`（240 次采样输出 `[MOTION-BENCH]`，
  含错帧周期与 `budget60Ok` 预算判定，`--motion-bench-full` 为全量对照）

### 修复

- 栅格 `Bounds` 在经度跨度超过 180° 时被按 ±180° 折叠成数据区的补集，导致瓦片全部被剔除、
  底图大面积缺失；现在直接使用连续经度的四角极值
- Web 墨卡托栅格采样补充 ±360° 经度尝试（与 WGS84 分支一致），跨 ±180° 的栅格两侧均可显示
- 底图 `Bounds` 为 null（全球）时，栅格/热力图合成源不再把范围收窄为栅格范围，
  在线底图叠加栅格后范围外的底图瓦片不再被剔除
- 热力图：经度支持 0..360 约定并做 O(1) 归一化；核窗口按实际核半径计算，像元大于半径时
  边界同步外扩；`MaxDimension` 上限降为 4096，并增加 800 万像元与单点核覆盖上限，
  避免超大位图与长时间遍历；`Build(IEnumerable<GeoPoint>)` 的 null 参数改为抛 `ArgumentNullException`
- 运动 billboard 诊断与快照的实例数改用实际提交数量；原先取实例缓冲容量（按倍增扩容，
  含已剔除的旧数据），`GetMotionDiagnostics` / `GetMotionPerformanceSnapshot` 会高估实例数
- 压力/基准日志的 FPS 改为按两次日志之间的渲染帧数计算：共享采样窗口被状态栏定时器重置时，
  `GetPerformanceSnapshot().FramesPerSecond` 会因窗口过短显示 0
- 运动 billboard 在 GL 上下文销毁或渲染异常时不归还在途帧：帧池仅 4 个槽位，约 4 次
  重建（窗口重新挂载、Tab 切换）后 `RentMotionFrame` 一直失败，图标静默永久停更；
  现在上下文销毁、渲染异常与丢弃旧帧都会把帧标记为可复用
- 运动 billboard 在路径端点朝向退化：`Loop = None` 播完（进度永久为 1）、`Seek(1)` 或
  PingPong 端点暂停时，前向采样点与当前位置重合，顶点着色器退化为固定角，图标朝屏幕正上方；
  现在端点改用反方向的点关于当前位置反射，两个后端在端点都保持线路切线
- 热力图单点核的遍历上限改为“覆盖像元面积”语义（约 256×256）：原先只限制半径方向的
  像元数，实际内层循环可达上千万次/点；超限时自动放大像元（`RadiusMeters` 相对
  `CellSizeMeters` 过大不再轻易报错），文档同步说明
- 热力图外扩量与自适应放大后的核半径一致，`MaxDimension` / 总像元 / 核覆盖触发的
  像元放大不会再让边缘的热力核被栅格边界裁成直边
- 同一图层实例被重复加入 `Layers` 时，移除其中一个副本不再误退订事件（图层显隐、
  内容变更与运动元素订阅保持有效，直到最后一个副本移除）
- `GlobeMotionElement` / `HitTestMotion` 的文档注释与 GL billboard 实现对齐（不再描述为
  “当前仅叠加层、后续再切换”，命中测试明确为按当前相机实时投影）

### 文档

- 新增 [docs/heatmap.md](docs/heatmap.md)：热力图参数、权重与固定色阶、跨 ±180° 数据、
  线程与性能建议、实时更新与色带对比示例，并从中英文 README 与
  [docs/gis-formats.md](docs/gis-formats.md) 链接
- [docs/motion-path.md](docs/motion-path.md) 补充多元素图层、速度控制、PingPong 往返、
  点击交互、动态换路径/图标、轨迹回放与叠加层/GL 后端对比等示例；中英文 README 的
  运动图层与热力图片段补充可直接运行的示例

### 变更

- 版本号提升为 3.2.0

## [3.1.0] - 2026-11-22

### 新增

- **GIS 矢量格式**：`GlobeLayer.Load` / `LoadAsync` 直接加载 GeoJSON、KML、KMZ、GPX、
  Shapefile（.shp + .dbf / .prj / .cpg）、CSV/TXT 与 JSON 点表；点要素→标记点、线要素→折线、
  面要素→多边形，多边形内环保存到 `GlobePolylineVector.Holes` 并在填充时挖洞（三维/平面模式均支持）；
  属性表默认保存在 `Tag`，`GlobeLayerStyle` 可分别配置点/线/面样式与标签字段
- **投影支持**：Shapefile `.prj` 解析（WGS84 / Web Mercator / UTM / CGCS2000 高斯-克吕格），
  横轴墨卡托正反算；`GlobeLayerLoadOptions.SourceCoordinateSystem` 支持 GCJ-02 / BD-09 数据纠偏
- **栅格图层**：`GeoRasterLoader` 读取 GeoTIFF（条带/瓦片、Deflate/LZW/PackBits、8/16 位、
  RGB/灰度/调色板/CMYK、PixelIsArea/PixelIsPoint、ModelTransformation）、带 World File 的
  PNG/JPEG/BMP/WebP、ESRI ASCII Grid；`GlobeView.RasterLayers` 将栅格按透明度叠加在影像底图之上，
  NODATA 自动透明；单波段支持 Gray/Terrain/Jet/CoolWarm 色带与 MinMax/Percentile/None 拉伸
- **像素瓦片源**：新增 `IPixelTileSource`（异步），栅格合成直接返回像素，跳过 PNG 编解码往返；
  `TileLoader` 直接等待异步像素源，不再额外占用线程池线程
- **示例**：工具栏新增「加载矢量文件」「加载栅格文件」按钮；新增格式说明
  [docs/gis-formats.md](docs/gis-formats.md)

### 修复

- KML：单个 `gx:Track` 因 `Descendants()` 不包含自身而被静默丢弃（`gx:MultiTrack` 反而正常），
  已改为先解析自身再遍历嵌套轨迹
- 未知投影不再静默按经纬度显示：GeoTIFF 的 `ProjectedCSTypeGeoKey`（EPSG）与 Shapefile `.prj`
  中的兰伯特/阿尔伯斯等投影会抛出说明性异常，提示重投影或显式指定 `SourceCoordinateSystem`
- Shapefile：`.dbf` 中已删除记录未占位，导致其后所有要素属性整体错位；现在保留占位与
  `.shp` 记录号对齐
- Shapefile：注册 `CodePagesEncodingProvider`，`.cpg` 指定 GBK/936 的中文属性不再乱码
- GeoTIFF：`PixelIsPoint` + `ModelTransformation` 的半像素原点偏移符号错误（与
  `ModelPixelScale+ModelTiepoint` 分支对齐）
- World File 图像：`MaxSize` 未生效且缺少分配上限，现按步长降采样并给出超大图像错误提示
- 跨 ±180° 经线的栅格不再静默空白：Bounds 按连续经度展开，瓦片交集判断与采样支持 ±360° 平移
- `GlobeView.RasterLayers` 在 `Clear()`（Reset）时未退订属性事件，重复添加会产生双重订阅
- 调整栅格图层透明度/显隐时复用同一个合成源，不再销毁并重建瓦片加载器与后台线程
- 三维带孔多边形改用 `CombinedGeometry(Exclude)` 挖洞，避免贴地平线的自相交外环在 even-odd
  规则下被误挖出假洞
- 高斯-克吕格 6 度带中央经线与默认比例因子修正（6 度带 `zone×6-3`、GK 默认 k0=1.0）；
  无法确定中央经线时显式报错而不是按 3 度带猜测
- 栅格输出尺寸使用 64 位校验并设 512 MB 上限，防止异常文件造成 int 溢出或 OOM；
  矢量文件超过 256 MB 时提前报错
- `IPixelTileSource` 改为异步接口，消除每个瓦片额外占用一个线程池线程的问题
- 三维交互：航向旋转后拖动方向错误。`Heading` 改为驱动相机绕观察中心公转（屏幕上方方位为
  `-Heading`，与 3.0.0 旋向一致），倾斜轴始终与屏幕水平轴对齐；正俯视、倾斜与缩放下的画面
  朝向一致，不再出现翻转或跳变（删除原先与公转方向相反的屏幕自转补偿）
- 三维左键拖动与惯性：航向旋转后未按屏幕方向映射（旋转 90° 后左右拖动变成上下移动）。
  现在先把屏幕拖动增量换算到地理东西/南北方向，`Heading = 0` 时与原映射完全等价
- 视角复位：新增 `GlobeView.ResetView()`，同时恢复中心经纬度、缩放（相机高度）、俯仰角与航向角；
  `JumpTo` 现在会取消进行中的飞行/惯性，复位后不会被旧动画继续拉走；示例「复位视角」按钮改用该 API

### 文档

- [docs/gis-formats.md](docs/gis-formats.md) 新增「Specifications, attribution and trademarks」：
  逐格式列出公开规范来源（TIFF 6.0、GeoTIFF 1.1、RFC 7946、OGC KML 2.2、GPX、Esri Shapefile、
  ASCII Grid、Snyder USGS PP 1395 等），声明所有解析器为独立实现、未包含 GDAL/PROJ/libtiff 代码，
  并说明 Esri/Google/OGC 商标归属与无隶属关系；源文件顶部同步标注格式规范来源
- 修正文档中 “no native dependencies” 的表述为 “no GDAL/PROJ or native GIS dependencies”

### 变更

- 版本号提升为 3.1.0

## [3.0.0] - 2026-11-17

### 变更（破坏性）

- `Pitch` 改为真正的视线俯仰角（0 垂直向下、越大越接近水平）：相机按当前高度反解轨道偏移，
  低空输入自动收敛到地平线以内，不再出现中心点被转到球体背面或有效俯仰随高度反向变化。
  仍按旧轨道角语义设置 `Pitch` 的应用需调整数值；可用 `GetEffectivePitch()` 核对实际视线角
- `IsFlatMode` 赋值与新增的 `SetFlatMode(bool isFlat, bool preserveZoomLevel = true)` 默认在
  二维/三维切换时保持当前缩放级别（切换后按新投影重算高度）；传入 `preserveZoomLevel: false`
  可恢复保持 `Altitude` 不变的旧行为。切换会取消进行中的飞行/惯性动画

### 新增

- **原子视口**：`SetView(latitude, longitude, zoomLevel)`（别名 `JumpToLevel`）按目标中心、
  当前俯仰角与物理像素视口一次性求解高度并同时应用中心/级别；布局前调用会一并暂存中心与级别，
  避免“先设中心、后设级别”被中间高空状态夹取
- **有效值查询**：`GlobeView.GetEffectivePitch()` / `OrbitCamera.GetEffectivePitch()` 返回视线相对
  中心地表法线的实际俯仰角；`GlobeView.EffectiveCenterLatitude/Longitude`（及 `OrbitCamera` 同名
  属性）返回平面模式视口夹取后实际绘制的中心
- 示例新增 `--view-api-test` 回归参数（切换保级、`SetView`、中心不回写与低空/高空俯仰），
  状态栏与 `[LOD]` 日志改用实际绘制中心

### 修复

- 平面模式 `UpdateFlat` 的视口中心夹取不再回写 `CenterLatitude` / `CenterLongitude`：
  属性保留调用方请求的中心，缩出去再缩回来可回到目标位置；仅用户交互（拖拽/滚轮缩放/自动旋转）
  后回写实际中心。该设计取代 1.1.1 中“把视口夹取结果回写控件属性”的做法，实际中心改用
  `EffectiveCenterLatitude/Longitude` 读取
- 平面模式自动旋转与惯性滑动按视口边界夹取中心，不再让请求中心滑出地图范围后产生跳变
- 模式切换时若 GL 尚未出首帧但级别已可测，会暂存并在首帧后按新投影应用，不再静默退回保持高度

### 文档

- 中英文 README、[docs/flat-mode.md](docs/flat-mode.md)、[docs/zoom-level.md](docs/zoom-level.md)
  补充 Pitch 新语义、保级切换、`SetView`/`JumpToLevel`、请求中心与实际绘制中心的区别，
  图片链接固定到 `v3.0.0`

### 变更

- 版本号提升为 3.0.0：`Pitch` 语义与 `IsFlatMode` 默认行为变更，属于破坏性更新

## [2.1.0] - 2026-11-17

### 新增

- **矢量图形**：`GlobeLayer.Vectors` 支持圆形（`GlobeCircleVector`）、方形（`GlobeSquareVector`）、
  线条/折线（`GlobePolylineVector`）与多边形（`GlobePolygonVector`）；`Fill = null` 即镂空，
  可自定义边框颜色/宽度/虚线、中心标签与单个图形显隐；与区域共用大圆展开 + 可见半球裁剪，
  平面模式按经度裁剪拆段，跨 ±180° 不横穿地图
- **图层显隐**：`GlobeLayer` 实现 `INotifyPropertyChanged`，修改 `IsVisible` 立即重绘，
  无需手动调用 `Refresh()`
- **测量工具**：`ActiveTool` 提供距离、多边形/圆形/方形面积测量；单击落点、双击/右键完成、
  Esc 取消；新增 `MeasurementCompleted` 事件、`Measurements` 结果列表、`AddMeasurement` 程序化添加、
  `ClearMeasurements` / `CancelMeasurement`
- **比例尺**：`ShowScaleBar` / `ScaleBarPlacement` 在视口角落绘制 1/2/5×10^n 的 m/km 刻度，
  按视口中心真实地表距离换算，三维倾斜与平面模式都随相机变化
- **测地线工具**：`Geodesy` 提供距离、目标点、圆/方形环、球面多边形面积、球冠面积与格式化
- **缩放级别**：`GetZoomLevel()` / `ZoomToLevel()` / `ZoomLevel`（赋值即缩放）按瓦片层级与视口物理像素
  自动换算相机高度；`MinZoomLevel` / `MaxZoomLevel` 约束缩放 API 与滚轮；`ShowZoomLevel` /
  `ZoomLevelPlacement` 在视口角落显示 `Z x.x`；`OrbitCamera.GetZoomLevel` / `GetAltitudeForZoomLevel`
  公开换算公式；示例新增 `--zoom-level-test` 与英文说明 [docs/zoom-level.md](docs/zoom-level.md)
- **示例**：第二行工具栏（比例尺、矢量图层显隐、四种测量、清除）与 `--vector-test` 回归参数；
  新增英文说明 [docs/vector-measure.md](docs/vector-measure.md)

### 修复

- 平面模式跨 ±180° 的折线/多边形：经度裁剪交点钉到 ±180° 边界，修复浮点越界被折回另一侧、
  导致线段横贯整张地图与填充异常的问题（区域与矢量共用该裁剪修正）
- `Geodesy.PolygonArea` 对包住极点的多边形会得到“全球面积 − 实际面积”：改为超过半球时取补集，
  极区测量不再显示接近全球的数值
- 圆形/方形测量在双击结束时残留一个无意义的新圆心草稿点：双击的第二次松手统一抑制
- `AddMeasurement` 不再清除当前鼠标交互草稿，且交互完成时先清空草稿再触发 `MeasurementCompleted`
- `Geodesy` 对非有限输入做防御，目标点推算在极点附近微幅内缩，圆/方形在极点仍能生成有效环；
  `GlobeCircleVector` / `GlobeSquareVector` 缓存经纬度环，避免相机拖动时每帧重算三角函数
- 比例尺在平面模式的地图边缘兜底估算按中心纬度换算，不再退化为与纬度无关的值
- `ActiveTool` 切换不再在属性回调里抢键盘焦点：改为点击地球时获取焦点，避免影响宿主输入控件
- 测量/比例尺数值增加千分位分隔（如 `1,069 km`、`787,941.65 km²`）

### 文档

- 中英文 README 的图标/预览图链接固定到 `v2.1.0`；新增 [docs/vector-measure.md](docs/vector-measure.md) 与
  [docs/zoom-level.md](docs/zoom-level.md) 说明矢量测量与缩放级别的公式、交互和限制

### 变更

- 版本号提升为 2.1.0

## [2.0.2] - 2026-11-17

### 修复

- NuGet README 顶部图标改用 Markdown 图片，避免 NuGet 把 `<img>` HTML 当作转义文本显示
- README 图标/预览图/平面模式对比图改用 jsDelivr CDN，提升 NuGet 与国内网络下的图片可访问性；
  README 顶部新增 128×128 图标 `assets/globe3d-icon-128.png`

### 变更

- 版本号提升为 2.0.2

## [2.0.1] - 2026-11-17

### 修复

- NuGet 包页 README 中的预览图与平面模式对比图改用 `raw.githubusercontent.com` 绝对地址，
  NuGet 页面不再出现破图；说明文档链接也改为 GitHub 绝对地址
- NuGet 发布工作流修复 snupkg 重复推送，并增加 `--skip-duplicate`，避免重跑时 409

### 新增

- 新增 512×512 包图标 `assets/globe3d-icon.png`（附 SVG 源文件），通过 `PackageIcon` 随包发布，
  同时显示在 README 顶部

### 变更

- 版本号提升为 2.0.1

## [2.0.0] - 2026-11-17

### 变更（破坏性）

- 移除 `OnlineMapProvider` 及 `OnlineTileSources` 的天地图、星图地球专用方法；`OnlineTileSources`
  只保留通用 `Create(urlTemplate, ...)`，服务地址、key 与多 key 轮换由调用方自行实现（示例自行拼装 URL）
- 版本号提升为 2.0.0：本次为公开 API 破坏性变更，在线源需从专用方法迁移到通用 URL 模板

### 新增

- **坐标系检测**：`TileSourceInfo.CoordinateSystem`；`HttpTileSource` 按 URL/名称检测常见服务商，
  `MbTilesTileSource` 读取 metadata 的 crs/srs，`CompositeTileSource` 混合时报告 `Unknown`
- **坐标转换**：`CoordinateConverter` 支持 WGS84、Web 墨卡托（EPSG:3857）、GCJ-02、BD-09
  之间的转换，境外不应用 GCJ/BD 偏移
- **示例**：`--coordinate-test` 输出转换往返误差与 URL 检测结果；新增英文说明
  [docs/coordinate-systems.md](docs/coordinate-systems.md)

### 文档

- 新增英文 `README.md` 作为 GitHub 与 NuGet 的默认展示文档，中文版本移至
  [README.zh-CN.md](README.zh-CN.md)
- 补充平面模式 Heading/Pitch 行为说明与 3D/平面同角度对比截图（[docs/flat-mode.md](docs/flat-mode.md)、README）
- 修正平面模式文档中“仅投影/输入变化”的描述：实际还会切换渲染通道（隐藏星空/大气/光照）
- 示例新增 `--orientation-test`，验证平面模式不应用 Heading/Pitch、切回三维后数值仍保留

## [1.1.1] - 2026-11-17

### 新增

- **平面模式**：`IsFlatMode` 开关在二维 Web 墨卡托平面与三维地球之间切换；平面模式下复用瓦片 LOD、
  标记/区域/标注与悬停命中，左键平移、滚轮缩放、双击飞近，右键倾斜与星空/大气自动关闭；
  瓦片用独立顶点着色器按屏幕 NDC 矩形铺开，跨 ±180° 区域拆到地图两侧；示例新增「平面模式」按钮、
  `--flat` 与 `--flat-toggle-test` 回归参数
- **文档**：新增英文说明 [docs/flat-mode.md](docs/flat-mode.md)

### 修复

- 平面模式切换/缩放/平移后，把被视口限制的中心经纬度同步回控件属性，状态栏与绑定不再显示旧值
- 平面模式比例尺改为只由高度与视场角决定：修复纵向平移时比例尺变化导致的拖拽漂移与瓦片 LOD 抖动
- 平面模式滚轮改为以光标为锚点缩放，并增加视口外标记/标注剔除
- 二维/三维切换时清除悬停状态；平面模式标记命中改用经纬度直接投影，修复 ±180° 端点与屏幕外标记误判

### 变更

- Avalonia 依赖由 12.1.6 降至 12.1.1（库与示例统一），包依赖声明同步为 12.1.1，
  Avalonia 12.1.1 及以上版本的项目可直接引用；已用 12.1.1 编译并验证三维/平面模式

## [1.1.0] - 2026-11-17

### 新增

- **Native AOT**：库开启 `IsAotCompatible`（AOT/裁剪分析器零告警，IL2026/IL2067/IL3050 提升为编译错误）；
  示例启用 `PublishAot`（自动启用分析器）与仅在 Windows 生效的 `BuiltInComInteropSupport`，
  win-x64 原生产物已验证 LOD/深缩放、MBTiles 与在线瓦片、PNG/JPG/GIF/SVG 图标、区域与标注、
  悬停/命中回归与性能面板；新增英文说明 [docs/native-aot.md](docs/native-aot.md)
- **性能面板**：`ShowPerformancePanel` 开关在控件左上角显示实时性能 HUD（0-100 流畅度评分、帧率、
  由较快一档帧间隔估算的刷新率、帧耗时、绘制瓦片/纹理数、LOD 层级与选瓦片耗时、加载队列，
  以及 MBTiles/磁盘缓存与网络的读取速度、单瓦片耗时）；面板关闭时不创建定时器也不绘制
- **流畅度评分**：按帧耗时（45%）、帧耗时抖动（20%）与达成帧率（35%，固定 60 FPS 满分线）加权，
  空闲时保留最近一次评分；面板按 ≥90 / ≥70 / 其余分档着色
- **性能快照 API**：`GetPerformanceSnapshot()` 返回 `GlobePerformanceSnapshot`（含 `SmoothnessScore`），
  速率按两次调用的时间差计算，可在不显示面板时自行打日志或绘制自定义 HUD
- **瓦片 IO 统计**：`MbTilesTileSource` / `HttpTileSource` 记录逻辑读取字节数、次数与耗时
  （`Interlocked` 计数），并新增 `TileLoader.QueuedCount` / `InFlightCount` 队列诊断
- **示例工程**：新增「性能面板」按钮与 `--stats-test` 参数（输出含 `score=` 的 `[PERF]` 快照到 demo.log）
- **文档**：新增英文说明 [docs/performance-panel.md](docs/performance-panel.md)

### 修复

- 性能面板空闲超过 1 秒后不再回放上一交互期的帧耗时/刷新率：`GetRenderStats` 将帧统计归零并在面板
  显示 `—`，与归零的 FPS 保持一致（评分保留最近一次测量值）
- 流畅度评分固定以 60 FPS 为满分线，不再用“由帧间隔估算的刷新率”做归一化分母，避免稳定低帧率被误判为满分

### 变更

- 版本号提升为 1.1.0；NuGet 包元数据补齐 `RepositoryUrl` / `PackageProjectUrl`，包页可直接跳转 GitHub 仓库
- **示例密钥改为本地配置**：天地图 tk / 星图地球 token 从 `samples/Globe3D.Demo/keys.local.json` 读取
  （已加入 `.gitignore`，不随仓库发布）；未配置时自动跳过在线底图，README 已补充配置步骤；
  仓库与提交历史中的硬编码密钥已清除

## [1.0.0] - 2026-11-16

首个可发布版本。

### 新增

- **影像瓦片**：Web 墨卡托 XYZ 金字塔，网格由墨卡托参数直接映射到球面；四叉树分层 LOD
  按「相机距离 + 掠射角 + 屏幕投影尺寸」逐瓦片选层级，同一帧近景/地平线更细、远处更粗
- **数据源**：MBTiles（离线 SQLite）、HTTP（在线 + 磁盘缓存）、天地图/星图地球工厂、多源组合；
  失败瓦片冷却重试，祖先纹理兜底不产生空洞
- **场景效果**：程序化星空、大气菲涅尔散射与外发光、地表方向光
- **区域多边形**：球面大圆插值 + 可见半球裁剪 + 近平面/视口裁剪，支持跨 ±180° 经线与极区
- **标记点**：形状图标、海拔引线、球体遮挡自动隐藏
- **图片图标**：png / jpg / jpeg / gif（首帧）/ bmp / webp / svg（内置矢量渲染，无额外依赖），
  支持 `ImageScale` 缩放与 `ImageOffset` 像素偏移；`ImagePath` 懒加载 + LRU 缓存
- **接近提示**：`ShowHoverTip` / `HoverTip` / `HoverRadius`，鼠标靠近时高亮并在鼠标旁弹出提示；
  新增 `MarkerHoverChanged` 事件与 `UpdateHoverMarker()` API
- **命中查询**：`FindNearestMarker`（屏幕坐标 / 经纬度两种）、`GlobePointerMoved` 事件（含最近标记与距离）、
  单击按最近图标命中并触发 `MarkerClicked`
- **示例工程**：`--basemap`、`--hover-test`、`--hit-test`、`--horizon-test`、`--deep-test`、
  `--street-test`、`--pole-test`、`--seam-test`、`--seam-close` 等回归参数
- **NuGet 打包**：包内附带 README / CHANGELOG / LICENSE，生成 `.snupkg` 符号包

### 修复

- 命中测试改为按「当前相机」重新投影并做地平线遮挡剔除：球体背面的标记不再被旧帧缓存误判为可悬停/可点击
- 惯性滑动只在松手瞬间鼠标仍在移动时触发；拖到位置停稳后再松手，地图不再继续滑动
- 悬停光标只接管自身设置的部分，鼠标离开后恢复调用方原有的光标

### 变更

- 图片缓存改为有上限的 LRU（`MarkerImage.MaxCachedImages`，默认 64），长时间运行不会无限增长；
  同一图标被多个标记点复用时只解码一次，加载失败也只尝试一次
- 位图改为按流解码，不再把整文件复制进内存再解码
