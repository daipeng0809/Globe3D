using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Collections;

namespace Globe3D.Avalonia;

/// <summary>GlobeView 的栅格图层支持：叠加显示 GeoTIFF / 配准图像 / ASCII Grid。</summary>
public partial class GlobeView
{
    /// <summary>已经订阅 PropertyChanged 的栅格图层，用于 Clear()（Reset）时全量退订。</summary>
    private readonly HashSet<GlobeRasterLayer> _subscribedRasterLayers = new();

    /// <summary>
    /// 栅格图层集合。图层按加入顺序依次叠加在 <see cref="TileSource"/> 影像底图之上，
    /// 每个图层可单独控制显隐与不透明度；NODATA 区域自动透明。
    /// </summary>
    /// <remarks>
    /// 修改集合或图层的 <see cref="GlobeRasterLayer.IsVisible"/> / <see cref="GlobeRasterLayer.Opacity"/>
    /// 会触发瓦片源重建并重绘，无需手动调用 <see cref="Refresh"/>。
    /// </remarks>
    public AvaloniaList<GlobeRasterLayer> RasterLayers { get; } = new();

    /// <summary>同步加载一个栅格文件并加入 <see cref="RasterLayers"/>（大文件会阻塞调用线程，建议用异步版本）。</summary>
    public GlobeRasterLayer AddRasterLayer(string filePath, GeoRasterLoadOptions? options = null,
        GlobeDataFormat format = GlobeDataFormat.Auto)
    {
        var layer = GeoRasterLoader.LoadLayer(filePath, options, format);
        RasterLayers.Add(layer);
        return layer;
    }

    /// <summary>异步加载一个栅格文件并加入 <see cref="RasterLayers"/>（解析在线程池执行）。</summary>
    public async Task<GlobeRasterLayer> AddRasterLayerAsync(string filePath,
        GeoRasterLoadOptions? options = null, GlobeDataFormat format = GlobeDataFormat.Auto)
    {
        var raster = await GeoRasterLoader.LoadAsync(filePath, options, format).ConfigureAwait(true);
        var layer = new GlobeRasterLayer(raster, Path.GetFileNameWithoutExtension(filePath));
        RasterLayers.Add(layer);
        return layer;
    }

    /// <summary>
    /// 由带权重的点数据生成热力图栅格并加入 <see cref="RasterLayers"/>。
    /// 计算在调用线程执行，数据量大时请先在线程池调用
    /// <see cref="HeatmapRasterBuilder.Build(System.Collections.Generic.IEnumerable{HeatmapPoint},HeatmapRasterOptions?)"/>，
    /// 再把结果赋给 <see cref="GlobeRasterLayer.Raster"/>。
    /// </summary>
    public GlobeRasterLayer AddHeatmapLayer(IEnumerable<HeatmapPoint> points,
        HeatmapRasterOptions? options = null, string? name = null)
    {
        var raster = HeatmapRasterBuilder.Build(points, options);
        var layer = new GlobeRasterLayer(raster, name ?? "热力图");
        RasterLayers.Add(layer);
        return layer;
    }

    /// <summary>由经纬度点生成热力图栅格并加入 <see cref="RasterLayers"/>，所有点权重为 1。</summary>
    public GlobeRasterLayer AddHeatmapLayer(IEnumerable<GeoPoint> points,
        HeatmapRasterOptions? options = null, string? name = null) =>
        AddHeatmapLayer(points.Select(point => new HeatmapPoint(point)), options, name);

    /// <summary>移除所有栅格图层并恢复原始影像底图。</summary>
    public void ClearRasterLayers() => RasterLayers.Clear();

    private void OnRasterLayersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // Clear() 抛出的是 Reset，不携带 OldItems：必须按已订阅集合全量退订，
            // 否则已移除图层的属性变化仍会触发重建，重复 Add 还会形成双重订阅
            foreach (var layer in _subscribedRasterLayers)
                layer.PropertyChanged -= OnRasterLayerPropertyChanged;
            _subscribedRasterLayers.Clear();

            foreach (var layer in RasterLayers)
                AttachRasterLayer(layer);
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (GlobeRasterLayer layer in e.OldItems)
                {
                    if (_subscribedRasterLayers.Remove(layer))
                        layer.PropertyChanged -= OnRasterLayerPropertyChanged;
                }
            }

            if (e.NewItems != null)
            {
                foreach (GlobeRasterLayer layer in e.NewItems)
                    AttachRasterLayer(layer);
            }
        }

        RebuildRasterOverlay();
    }

    private void AttachRasterLayer(GlobeRasterLayer layer)
    {
        if (_subscribedRasterLayers.Add(layer))
            layer.PropertyChanged += OnRasterLayerPropertyChanged;
    }

    private void OnRasterLayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GlobeRasterLayer.IsVisible) or nameof(GlobeRasterLayer.Opacity)
            or nameof(GlobeRasterLayer.Raster))
        {
            RebuildRasterOverlay();
        }
    }

    /// <summary>
    /// 按当前基础瓦片源与可见栅格图层重建实际使用的瓦片源。
    /// 没有栅格时直接使用原始源；底图未变时原地更新合成项，避免重建加载器。
    /// </summary>
    private void RebuildRasterOverlay()
    {
        var entries = new List<RasterOverlayTileSource.OverlayEntry>();
        foreach (var layer in RasterLayers)
        {
            if (!layer.IsVisible || layer.Raster is not { } raster || layer.Opacity <= 0d)
                continue;
            entries.Add(new RasterOverlayTileSource.OverlayEntry(raster, layer.Opacity));
        }

        var current = _surface.TileSource as RasterOverlayTileSource;
        if (entries.Count == 0)
        {
            _surface.SetTileSource(TileSource);
        }
        else if (current != null && ReferenceEquals(current.BaseSource, TileSource))
        {
            // 复用同一个合成源：只更新叠加项，避免销毁/重建 loader 与后台线程。
            // 像素内容已变化，纹理缓存需要失效（底图瓦片会从磁盘缓存或数据源重新读取）
            current.Update(entries);
            _surface.ResetCaches();
        }
        else
        {
            _surface.SetTileSource(new RasterOverlayTileSource(TileSource, entries));
        }

        Refresh();
    }
}
