namespace Globe3D.Avalonia;

/// <summary>
/// 栅格叠加瓦片源：先在基础瓦片源（在线影像 / MBTiles，可为空）之上按透明度合成
/// 所有可见栅格图层，再把结果直接作为像素交给瓦片加载器（跳过图像编解码）。
/// </summary>
internal sealed class RasterOverlayTileSource : IPixelTileSource
{
    private const int DefaultTileSize = 256;

    private readonly ITileSource? _baseSource;
    private volatile IReadOnlyList<OverlayEntry> _entries;
    private volatile TileSourceInfo _info;

    public RasterOverlayTileSource(ITileSource? baseSource, IReadOnlyList<OverlayEntry> entries)
    {
        _baseSource = baseSource;
        _entries = entries;
        _info = BuildInfo(baseSource, entries);
    }

    public TileSourceInfo Info => _info;

    /// <summary>底层影像源（用于判断合成源是否仍对应当前 <c>TileSource</c>）。</summary>
    public ITileSource? BaseSource => _baseSource;

    /// <summary>
    /// 原地更新叠加项（透明度、显隐或图层集合变化）。保留同一个源实例，
    /// 避免重建瓦片加载器与后台线程；调用方负责让纹理缓存失效。
    /// </summary>
    public void Update(IReadOnlyList<OverlayEntry> entries)
    {
        _entries = entries;
        _info = BuildInfo(_baseSource, entries);
    }

    /// <summary>像素源不提供编码字节，返回 null。</summary>
    public Task<byte[]?> GetTileAsync(TileId id, CancellationToken cancellationToken = default) =>
        Task.FromResult<byte[]?>(null);

    public async Task<DecodedTile?> GetTilePixelsAsync(TileId id,
        CancellationToken cancellationToken = default)
    {
        if (!id.IsValid)
            return null;

        cancellationToken.ThrowIfCancellationRequested();

        byte[]? pixels = null;
        var width = DefaultTileSize;
        var height = DefaultTileSize;

        // 底图（不存在或加载失败时只显示栅格，NODATA 区域保持透明）
        if (_baseSource != null)
        {
            try
            {
                var data = await _baseSource.GetTileAsync(id, cancellationToken).ConfigureAwait(false);
                if (data is { Length: > 0 })
                    pixels = TileImageCodec.DecodeToRgba(data, out width, out height);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 底图失败不影响栅格显示
            }
        }

        var bounds = id.GetGeoBounds();
        var entries = _entries;
        foreach (var entry in entries)
        {
            if (entry.Opacity <= 0d || entry.Raster == null)
                continue;
            if (!Intersects(bounds, entry.Raster.Bounds))
                continue;

            pixels ??= new byte[width * height * 4];
            Composite(pixels, width, height, id, entry.Raster, entry.Opacity);
        }

        if (pixels == null)
            return null;

        return new DecodedTile
        {
            Id = id,
            Pixels = pixels,
            Width = width,
            Height = height
        };
    }

    /// <summary>把一个栅格按瓦片地理范围重采样并 alpha 混合到目标像素。</summary>
    private static void Composite(byte[] target, int width, int height, TileId id, GeoRaster raster,
        double opacity)
    {
        var tilesPerAxis = id.TileCount;

        for (var py = 0; py < height; py++)
        {
            // 瓦片内 Y 是墨卡托线性，纬度需按墨卡托反算，否则栅格在垂直方向会变形
            var mercatorY = (id.Y + (py + 0.5d) / height) / tilesPerAxis;
            var latitude = GeoMath.MercatorYToLatitude(mercatorY);
            var rowOffset = py * width * 4;

            for (var px = 0; px < width; px++)
            {
                var mercatorX = (id.X + (px + 0.5d) / width) / tilesPerAxis;
                var longitude = mercatorX * 360d - 180d;

                if (!raster.TrySample(longitude, latitude, out var r, out var g, out var b, out var a))
                    continue;

                var sourceAlpha = a / 255d * opacity;
                if (sourceAlpha <= 0d)
                    continue;

                var index = rowOffset + px * 4;
                var destinationAlpha = target[index + 3] / 255d;
                var resultAlpha = sourceAlpha + destinationAlpha * (1d - sourceAlpha);
                if (resultAlpha <= 0d)
                    continue;

                var destinationWeight = destinationAlpha * (1d - sourceAlpha);
                target[index] = (byte)Math.Clamp(
                    (r * sourceAlpha + target[index] * destinationWeight) / resultAlpha, 0d, 255d);
                target[index + 1] = (byte)Math.Clamp(
                    (g * sourceAlpha + target[index + 1] * destinationWeight) / resultAlpha, 0d, 255d);
                target[index + 2] = (byte)Math.Clamp(
                    (b * sourceAlpha + target[index + 2] * destinationWeight) / resultAlpha, 0d, 255d);
                target[index + 3] = (byte)Math.Round(resultAlpha * 255d);
            }
        }
    }

    /// <summary>判断瓦片与栅格范围是否相交（栅格可能跨 ±180° 经线，按 ±360° 平移后各判断一次）。</summary>
    private static bool Intersects(in GeoBounds tile, in GeoBounds raster) =>
        Overlaps(tile, raster)
        || Overlaps(tile, new GeoBounds(raster.West - 360d, raster.South, raster.East - 360d, raster.North))
        || Overlaps(tile, new GeoBounds(raster.West + 360d, raster.South, raster.East + 360d, raster.North));

    private static bool Overlaps(in GeoBounds a, in GeoBounds b) =>
        a.East >= b.West && a.West <= b.East && a.North >= b.South && a.South <= b.North;

    private static TileSourceInfo BuildInfo(ITileSource? baseSource, IReadOnlyList<OverlayEntry> entries)
    {
        var rasterBounds = MergeBounds(entries);
        if (baseSource == null)
        {
            return new TileSourceInfo
            {
                Name = "栅格图层",
                MinZoom = 0,
                MaxZoom = 19,
                Bounds = rasterBounds,
                Format = "rgba",
                CoordinateSystem = CoordinateSystem.Wgs84
            };
        }

        var info = baseSource.Info;
        return new TileSourceInfo
        {
            Name = entries.Count > 0 ? info.Name + " + 栅格" : info.Name,
            MinZoom = info.MinZoom,
            MaxZoom = info.MaxZoom,
            // 底图 Bounds 为 null 表示全球覆盖：合成源必须同样保持全球，
            // 否则会把“全球”收窄为栅格范围，范围外的底图瓦片被瓦片选择整体剔除
            Bounds = info.Bounds is null ? null : Merge(info.Bounds, rasterBounds),
            Format = info.Format,
            CoordinateSystem = info.CoordinateSystem
        };
    }

    private static GeoBounds? MergeBounds(IReadOnlyList<OverlayEntry> entries)
    {
        GeoBounds? result = null;
        foreach (var entry in entries)
        {
            if (entry.Raster == null)
                continue;
            result = Merge(result, entry.Raster.Bounds);
        }

        return result;
    }

    private static GeoBounds? Merge(GeoBounds? a, GeoBounds? b)
    {
        if (a == null)
            return b;
        if (b == null)
            return a;

        return new GeoBounds(Math.Min(a.Value.West, b.Value.West), Math.Min(a.Value.South, b.Value.South),
            Math.Max(a.Value.East, b.Value.East), Math.Max(a.Value.North, b.Value.North));
    }

    /// <summary>叠加项：栅格 + 不透明度。</summary>
    internal sealed record OverlayEntry(GeoRaster Raster, double Opacity);
}
