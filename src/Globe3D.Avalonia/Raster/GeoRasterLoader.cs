namespace Globe3D.Avalonia;

/// <summary>
/// 栅格数据加载入口：GeoTIFF、带坐标配准文件的普通图像、ESRI ASCII Grid。
/// 读取结果为 <see cref="GeoRaster"/>，可直接放入 <see cref="GlobeRasterLayer"/> 叠加到地球表面。
/// </summary>
public static class GeoRasterLoader
{
    /// <summary>根据扩展名识别栅格格式；无法识别时返回 <see cref="GlobeDataFormat.Auto"/>。</summary>
    public static GlobeDataFormat DetectFormat(string path) => GlobeLayerLoader.DetectFormat(path);

    /// <summary>判断文件是否是已支持的栅格格式。</summary>
    public static bool IsSupported(string path) => GlobeLayerLoader.IsRasterFormat(DetectFormat(path));

    /// <summary>读取栅格文件。</summary>
    /// <param name="path">文件路径。</param>
    /// <param name="options">读取选项（坐标系、最大尺寸、色带、拉伸方式）。</param>
    /// <param name="format">显式指定格式；默认识别扩展名。</param>
    public static GeoRaster Load(string path, GeoRasterLoadOptions? options = null,
        GlobeDataFormat format = GlobeDataFormat.Auto)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("文件路径不能为空", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException("找不到栅格数据文件", path);

        options ??= new GeoRasterLoadOptions();
        var resolved = format != GlobeDataFormat.Auto ? format : DetectFormat(path);
        if (!GlobeLayerLoader.IsRasterFormat(resolved))
            throw new NotSupportedException($"格式 {resolved} 不是栅格格式（支持 GeoTIFF / World File 图像 / ASCII Grid）");

        return resolved switch
        {
            GlobeDataFormat.GeoTiff => GeoTiffReader.Read(path, options),
            GlobeDataFormat.WorldFileImage => WorldFileRasterReader.Read(path, options),
            GlobeDataFormat.AsciiGrid => AsciiGridReader.Read(path, options, encoding: null),
            _ => throw new NotSupportedException($"不支持的栅格格式：{resolved}")
        };
    }

    /// <summary>读取栅格文件并直接创建可加入 <see cref="GlobeView.RasterLayers"/> 的图层。</summary>
    public static GlobeRasterLayer LoadLayer(string path, GeoRasterLoadOptions? options = null,
        GlobeDataFormat format = GlobeDataFormat.Auto)
    {
        var raster = Load(path, options, format);
        return new GlobeRasterLayer(raster, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>异步读取栅格文件（解析在线程池执行，适合大文件）。</summary>
    public static Task<GeoRaster> LoadAsync(string path, GeoRasterLoadOptions? options = null,
        GlobeDataFormat format = GlobeDataFormat.Auto) =>
        Task.Run(() => Load(path, options, format));
}
