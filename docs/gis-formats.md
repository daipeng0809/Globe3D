# GIS data layers

`Globe3D.Avalonia` can load common GIS vector and raster formats directly into the globe:

- **Vector formats** become regular `GlobeLayer` elements (markers, polylines, polygons with holes),
  so they participate in the existing layer visibility, label, hover and picking behaviour.
- **Raster formats** become `GeoRaster` images composited on top of the imagery basemap as
  `GlobeRasterLayer`s, with per-layer opacity and transparency for NODATA cells.

Everything is implemented in the library itself (no GDAL/PROJ or native GIS dependencies) and is
compatible with Native AOT and trimming. The parsers are independent implementations of the public
specifications listed in [Specifications, attribution and trademarks](#specifications-attribution-and-trademarks).

## Vector formats

```csharp
var layer = await GlobeLayer.LoadAsync(@"C:\data\roads.geojson");
globe.Layers.Add(layer);
```

`GlobeLayer.Load(path, options, format)` is the synchronous variant. The format is detected from the
file extension; pass `GlobeDataFormat` explicitly for non-standard extensions.

| Format | Extensions | Geometries | Notes |
| --- | --- | --- | --- |
| GeoJSON (RFC 7946) | `.geojson`, `.json` | Point, MultiPoint, LineString, MultiLineString, Polygon, MultiPolygon, GeometryCollection | A bare geometry or a single `Feature` is accepted as well |
| KML | `.kml` | Point, LineString, LinearRing, Polygon, MultiGeometry, `gx:Track` | Namespaces 2.0/2.1/2.2 are matched by local names |
| KMZ | `.kmz` | Same as KML | The first `doc.kml` (or any `.kml`) in the archive is used |
| GPX | `.gpx` | `wpt` as points, `rte` and `trk` as polylines | Track segments become separate polylines |
| ESRI Shapefile | `.shp` (+ `.dbf`, `.prj`, `.cpg`) | Point, MultiPoint, PolyLine, Polygon and their Z/M variants | Polygon rings are grouped into polygons with holes from their winding order |
| CSV / TXT | `.csv`, `.txt`, `.tsv`, `.tab` | Points | Header detection (`lat`/`lon`/`latitude`/`longitude`/`x`/`y`), no header defaults to `lon,lat[,name]` |
| JSON point table | `.json` | Points | `[{ "lon": 116, "lat": 39, "name": "Beijing" }]` or `[[116, 39]]` |

Point features become `GlobeMarker`s, line features become `GlobePolylineVector`s and polygon features
become `GlobePolygonVector`s. Interior rings are stored in `GlobePolylineVector.Holes` and rendered as
holes in the fill (in both 3D and flat mode). Attributes are kept in `Tag` as a
`IReadOnlyDictionary<string, string?>` unless `KeepAttributes` is `false`.

### Styling

```csharp
var options = new GlobeLayerLoadOptions
{
    Name = "Roads",
    Style = new GlobeLayerStyle
    {
        // Points (set PointFill = null to skip points entirely)
        PointFill = new SolidColorBrush(Color.FromRgb(255, 111, 51)),
        PointSize = 9,
        PointShape = MarkerShape.Circle,
        ShowPointLabels = true,

        // Lines (LineStroke = null skips lines)
        LineStroke = new SolidColorBrush(Color.FromRgb(64, 196, 255)),
        LineThickness = 1.5,
        LineDashStyle = null,

        // Polygons (set both to null to skip polygons)
        PolygonFill = new SolidColorBrush(Color.FromArgb(64, 64, 196, 255)),
        PolygonStroke = new SolidColorBrush(Color.FromRgb(64, 196, 255)),
        PolygonThickness = 1.5,

        // Which attribute is used as a label; null tries name/NAME/title/...
        LabelProperty = "name"
    },
    MaxFeatures = 50_000     // protects against huge files
};

var layer = GlobeLayer.Load(path, options);
```

Points can be hidden while keeping lines/polygons by setting `PointFill = null` (and vice versa),
which makes it easy to split a mixed dataset across multiple layers with different styles.

### Coordinate systems

All geometries are converted to WGS84 internally.

- GeoJSON, KML, GPX and CSV data is assumed to be WGS84.
- Shapefile `.prj` files are parsed: geographic WGS84, Web Mercator, UTM and Chinese
  Gauss-Krüger (CGCS2000 3/6-degree zones) are supported. The `.dbf` text encoding follows the
  `.cpg` file when present, otherwise UTF-8 with a Latin-1 fallback.
- For data that is stored as WGS84 longitude/latitude but shifted (for example Chinese data in
  GCJ-02), set `SourceCoordinateSystem`:

```csharp
var layer = GlobeLayer.Load(path, new GlobeLayerLoadOptions
{
    SourceCoordinateSystem = CoordinateSystem.Gcj02
});
```

## Raster formats

```csharp
var rasterLayer = await globe.AddRasterLayerAsync(@"C:\data\dem.tif");
rasterLayer.Opacity = 0.75;
```

`GeoRasterLoader.Load(path, options)` returns a `GeoRaster` when you only need the pixels; use
`new GlobeRasterLayer(raster, name)` to wrap it manually. Raster layers are added to
`globe.RasterLayers` and composited, in order, on top of `globe.TileSource`. All visible raster layers
are combined into a single pixel tile source; the tiles that do not intersect a raster pass the
basemap through unchanged.

| Format | Extensions | Notes |
| --- | --- | --- |
| GeoTIFF | `.tif`, `.tiff` | Strips and tiles, none/Deflate/LZW/PackBits compression, 8/16-bit unsigned samples, RGB / grayscale / palette / CMYK, `ModelPixelScale` + `ModelTiepoint` or `ModelTransformation`, `PixelIsArea` / `PixelIsPoint` |
| World File image | `.png`, `.jpg`, `.jpeg`, `.bmp`, `.webp` + `.pgw`/`.jgw`/`.tfw`/`.wld` | The image is decoded by Avalonia; the world file provides the pixel size and top-left centre. Rotation terms are ignored |
| ESRI ASCII Grid | `.asc` (`.grd`) | `ncols`/`nrows`/`xllcorner`/`yllcorner`/`cellsize`/`NODATA_value`, `xllcenter`/`yllcenter` accepted |

For world-file images and ASCII Grid, `SourceCoordinateSystem` supports `Wgs84` (default) and
`WebMercator`. GeoTIFF additionally accepts `Gcj02` / `Bd09` for shifted Chinese data and reprojects
the raster to WGS84 while loading.

### Georeferencing and projections

GeoTIFF geo keys are read to determine the source CRS:

- Geographic (WGS84 / CGCS2000) and Web Mercator (EPSG:3857) rasters are used directly.
- WGS84 UTM (EPSG:326xx / 327xx) and CGCS2000 Gauss-Krüger (EPSG:4491-4512) rasters are
  reprojected to a WGS84 grid when loading.
- For other projections, pass `SourceCoordinateSystem` explicitly or reproject the file beforehand
  (GDAL `gdalwarp`, QGIS, etc.).

Raster sampling takes the Web Mercator tile geometry into account, so a WGS84 raster is not stretched
vertically when drawn on the globe or on the flat map.

### Grayscale, DEM and colour ramps

Single-band rasters are stretched and colourised with `GeoRasterLoadOptions`:

```csharp
var raster = GeoRasterLoader.Load(demPath, new GeoRasterLoadOptions
{
    ColorRamp = GeoRasterColorRamp.Terrain,  // Gray / Terrain / Jet / CoolWarm
    Stretch = GeoRasterStretch.Percentile,   // MinMax / Percentile (2%-98%) / None
    MaxSize = 4096                           // longest output side, downsampled when larger
});
```

`NODATA` values (GDAL `NODATA_value` tag, ASCII Grid `NODATA_value`) become transparent, so the
basemap shows through. 16-bit samples are scaled to 8 bit for display. Palette TIFFs keep their own
colour table.

### Layer visibility and opacity

```csharp
var layer = globe.AddRasterLayer(path);
layer.IsVisible = false;   // remove from the composition
layer.Opacity = 0.5;       // 0..1, applied to every pixel
globe.ClearRasterLayers(); // remove all raster layers
```

Changing `IsVisible`, `Opacity` or `Raster` rebuilds the composited tile source and repaints
automatically. Because the texture cache is flushed on each change, batch modifications are cheaper
than toggling a layer every frame.

### Rendering and performance

- Raster tiles are generated on the worker threads of `TileLoader`; `IPixelTileSource` lets the
  loader accept them without a PNG/JPEG encode/decode round trip.
- The output size of a source raster is limited by `MaxSize` (default 4096 px on the longest side).
  A 4096×4096 RGBA raster is about 64 MB; keep it smaller for many layers or low-end devices.
- Raster layers are composited per requested tile and cached as GL textures like normal tiles.
- When no raster layer is visible, `globe.TileSource` is used directly with no overhead.

### Heatmaps from point data

`HeatmapRasterBuilder` turns weighted points into a `GeoRaster` density field (Web Mercator grid plus
separable smoothing) and colourises it with the same ramps as DEM rasters. The result uses the normal
raster layer path, so compositing, opacity and automatic repaint behave exactly like other rasters:

```csharp
var points = new[]
{
    new HeatmapPoint(new GeoPoint(39.9042, 116.4074), weight: 1.0),
    new HeatmapPoint(new GeoPoint(31.2304, 121.4737), weight: 0.8),
    // ...
};

var options = new HeatmapRasterOptions
{
    RadiusMeters = 120_000,          // influence radius in Web Mercator metres (ground ≈ ×cos(lat))
    CellSizeMeters = 4_000,          // grid cell; auto-enlarged by MaxDimension and the cell cap
    ColorRamp = GeoRasterColorRamp.Jet,
    Opacity = 0.8,                   // maximum alpha at the density peak
    MinDensity = 0.02                // cells below stay transparent
};

var layer = globe.AddHeatmapLayer(points, options);

// Rebuild in place when the data or parameters change:
layer.Raster = HeatmapRasterBuilder.Build(points, options);
```

Notes:

- Pure CPU: every point writes a kernel of roughly π(r/cell)² cells, followed by `SmoothPasses`
  separable smoothing passes. Build large data sets off the UI thread.
- `RadiusMeters` and `CellSizeMeters` are Web Mercator metres; the ground radius is about
  `RadiusMeters × cos(latitude)`. A single point kernel is capped at roughly 256×256 cells; beyond
  that the cell size is enlarged automatically (the grid becomes coarser instead of locking the UI).
- `MaxDensity` pins the normalisation when several heatmaps must share one colour scale.
- The grid is generated in Web Mercator; points straddling ±180° are unwrapped around the first
  point (e.g. 170..190). Raster sampling and tile culling both try ±360°, so both sides of the
  antimeridian are displayed without splitting the layer.
- Output size is capped by `MaxDimension` (default 2048 px on the longest side, 32-4096) and by a
  total of 8 million cells; the cell size is enlarged automatically beyond that.
- Full option reference, shared colour scales, live updates, antimeridian data and more examples:
  [heatmap.md](heatmap.md).

## Limitations

- GeoTIFF support covers the common subset used by GIS exports. JPEG-compressed TIFFs, floating
  point or signed samples, `PlanarConfiguration=2` (separate planes) and 1/2/4-bit images are not
  supported and raise a descriptive exception.
- Rotated world files (`B`/`D` terms) are treated as axis-aligned.
- Shapefile `.prj` parsing covers geographic, Web Mercator, UTM and CGCS2000 Gauss-Krüger
  projections; other projected systems (Lambert, Albers, etc.) are rejected with an explanatory
  exception. Reproject the data or pass `SourceCoordinateSystem` explicitly instead.
- Vector geometries are simplified by subsampling above 200,000 vertices per feature; the number of
  features is limited by `MaxFeatures`.
- Rasters are not resampled beyond their native resolution: zooming in shows the raster's pixels,
  not interpolated detail.
- Very large vector datasets (millions of features) should be filtered, tiled (MBTiles/GeoJSON
  tiles) or pre-generalised; every marker and vector is drawn by the Avalonia overlay.

## Demo

The sample toolbar has **加载矢量文件**, **加载栅格文件** and **热力图示例** buttons; the first two open
a file picker and add the result to the globe, while the last one generates weighted points around
major Chinese cities, builds a heatmap raster and overlays it through `RasterLayers`. Use them with
any of the supported formats to inspect styling and opacity; the status hint reports the number of
markers/vectors, the raster size or the heatmap grid size. Run the demo with `--heatmap-test` to
create the sample heatmap automatically and fly to it.

## Specifications, attribution and trademarks

All parsers in this library are independent implementations written from the public format
specifications and algorithms listed below. They do not contain, copy or link against GDAL, PROJ,
libtiff, libgeotiff, Shapelib or any other third-party GIS parsing code. Module structure, naming,
control flow and error handling in this repository are original work.

| Format / behaviour | Public specification or reference |
| --- | --- |
| TIFF container | TIFF Revision 6.0 (Adobe, 1992) |
| GeoTIFF tags and GeoKeys | OGC GeoTIFF Standard 1.1 (OGC 19-008r4) / GeoTIFF 1.0 specification |
| GeoJSON | RFC 7946 (IETF) |
| KML | OGC KML 2.2 (OGC 12-007r2); the `gx:` extension namespace is `http://www.google.com/kml/ext/2.2` |
| GPX | GPX 1.1 schema (TopoGrafix) |
| Shapefile and attributes | ESRI Shapefile Technical Description (1998); dBASE III/IV file format notes |
| ESRI ASCII Grid | ESRI ASCII raster format description |
| World File | The de-facto world file convention (A/D/B/E/C/F coefficients) |
| Transverse Mercator formulas | USGS Professional Paper 1395 (Snyder, 1987), a U.S. Government publication in the public domain |
| LZW / PackBits / Deflate decoding | Implemented from the TIFF 6.0 compression descriptions and the public DEFLATE specification (RFC 1951) |
| Colour ramps | Original colour stops defined by this project; no third-party palette data is included |

Trademark notice:

- **Esri**, **ArcGIS**, **Shapefile** and **ASCII Grid** are trademarks or registered trademarks of Esri.
- **Google**, **Google Earth**, **KML** and **KMZ** are trademarks of Google LLC.
- **OGC**, **GeoTIFF** and **KML** (as an OGC standard) are trademarks or registered trademarks of the
  Open Geospatial Consortium.
- **WGS 84** and the **EPSG** code registry are maintained by their respective organisations.

This project is not affiliated with, endorsed by or sponsored by Esri, Google, OGC or any other
organisation mentioned above. Format names are used only to describe compatibility.

Format specifications themselves are not redistributed with this repository; only independent
implementations of the documented binary/text layouts are provided.

Data licensing: the library only parses files supplied by the application. Ensuring that map data,
imagery and derived products comply with their providers' licences, and with local
surveying/map-publication regulations, remains the responsibility of the application.
