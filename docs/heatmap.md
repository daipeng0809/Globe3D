# Heatmaps from point data

`HeatmapRasterBuilder` turns weighted points into a smooth density field, colourises it through the
DEM colour ramps and returns a `GeoRaster`. The result uses the normal raster layer path
(`GlobeView.RasterLayers`), so compositing over the basemap, `Opacity`, `IsVisible`, NODATA
transparency and tile caching behave exactly like GeoTIFF / ASCII Grid layers.

Nothing in this path depends on a third-party heat-map library: the kernel, smoothing, normalisation
and colour mapping are implemented in the library.

## Quick start

```csharp
// Unit-weight points: one city per entry
var cities = new[]
{
    new GeoPoint(39.9042, 116.4074),   // Beijing
    new GeoPoint(31.2304, 121.4737),   // Shanghai
    new GeoPoint(23.1291, 113.2644),   // Guangzhou
    new GeoPoint(30.5728, 104.0668),   // Chengdu
    new GeoPoint(34.3416, 108.9398)    // Xi'an
};

var layer = globe.AddHeatmapLayer(cities, new HeatmapRasterOptions
{
    RadiusMeters = 150_000,            // per-point influence radius
    CellSizeMeters = 5_000,            // density grid cell
    Opacity = 0.85
}, "City heatmap");

globe.SetView(32, 112, 4);             // frame the result
```

`AddHeatmapLayer` builds on the calling thread and appends a `GlobeRasterLayer` to
`globe.RasterLayers`. The layer it returns can be styled and hidden like any raster layer:

```csharp
layer.Opacity = 0.6;      // blend amount, 0..1
layer.IsVisible = false;  // leave the tile composition immediately
```

## Weighted points

A `HeatmapPoint` combines a position with a weight. Weights are additive: a point with weight 2.5
contributes 2.5× the density of a unit-weight point and the kernel is the same for all points.

```csharp
var observations = new[]
{
    new HeatmapPoint(new GeoPoint(39.9042, 116.4074), weight: 1.0),
    new HeatmapPoint(new GeoPoint(39.9900, 116.3000), weight: 0.4),
    new HeatmapPoint(new GeoPoint(39.8500, 116.5000), weight: 2.5),
    new HeatmapPoint(new GeoPoint(39.9200, 116.4500), weight: 1.7)
};

globe.AddHeatmapLayer(observations, new HeatmapRasterOptions
{
    RadiusMeters = 40_000,
    CellSizeMeters = 1_000,
    ColorRamp = GeoRasterColorRamp.CoolWarm,
    SmoothPasses = 3,
    MinDensity = 0.05                  // hide the faint outskirts
}, "Sensor density");
```

Rules for input:

- Latitude, longitude and weight must be finite; non-finite coordinates and weights ≤ 0 are skipped.
- Latitude is clamped to the Web Mercator limit (±85.0511°); longitude accepts both the −180..180
  and 0..360 conventions.
- A build with no valid point throws `ArgumentException`; a non-positive `RadiusMeters` or
  `CellSizeMeters` throws `ArgumentOutOfRangeException`.

## Options

| Option | Default | Description |
| --- | --- | --- |
| `RadiusMeters` | 20 000 | Per-point influence radius in Web Mercator metres. The ground radius is roughly `RadiusMeters × cos(latitude)`, so high-latitude hotspots are smaller on the ground. |
| `CellSizeMeters` | 1 000 | Requested density grid cell. The effective cell is enlarged automatically by `MaxDimension`, the 8-million-cell cap and the per-point kernel cap. |
| `MaxDimension` | 2 048 | Longest raster side in pixels, clamped to 32–4096. |
| `SmoothPasses` | 2 | Separable 3×3 Gaussian passes (horizontal + vertical per pass). `0` disables smoothing. |
| `MaxDensity` | `null` | Fixed normalisation ceiling (raw summed weight). `null` or a non-positive value normalises to the data peak. |
| `MinDensity` | 0.02 | Cells whose normalised density is at or below this value stay fully transparent. |
| `Opacity` | 0.85 | Maximum alpha at the density peak; density falls off linearly towards `MinDensity`. |
| `ColorRamp` | `Jet` | `Gray`, `Terrain`, `Jet` or `CoolWarm`, shared with DEM rasters. |

The colour ramp is sampled with the normalised density `t` in 0..1. Alpha is `t × Opacity`, so the
outskirts fade out instead of covering the basemap with a rectangle.

## Shared colour scales

Auto-normalisation maps the peak of each build to full colour. When several heatmaps must be compared
(two time slices, two regions, two data sources), pin `MaxDensity` so all layers use one scale:

```csharp
var options = new HeatmapRasterOptions
{
    RadiusMeters = 60_000,
    CellSizeMeters = 2_000,
    MaxDensity = 12.0,                 // same ceiling for every build
    ColorRamp = GeoRasterColorRamp.Jet
};

var morning = HeatmapRasterBuilder.Build(morningPoints, options);
var evening = HeatmapRasterBuilder.Build(eveningPoints, options);

var morningLayer = new GlobeRasterLayer(morning, "Morning") { Opacity = 0.75 };
var eveningLayer = new GlobeRasterLayer(evening, "Evening") { Opacity = 0.75, IsVisible = false };
globe.RasterLayers.Add(morningLayer);
globe.RasterLayers.Add(eveningLayer);

// Toggle in the UI: both share one colour scale
morningLayer.IsVisible = false;
eveningLayer.IsVisible = true;
```

If the real peak exceeds `MaxDensity`, density is clamped to 1; if it is far below, the layer looks
faint — that is the expected behaviour of a shared scale.

## Updating data at run time

Rebuild the raster and assign it to the existing layer; the composite source reuses the same tile
loader, so there is no thread or cache churn:

```csharp
// Data arrives, parameters change, or a slider moves
layer.Raster = HeatmapRasterBuilder.Build(currentPoints, new HeatmapRasterOptions
{
    RadiusMeters = radiusSlider.Value * 1_000,
    CellSizeMeters = 2_000,
    Opacity = 0.8
});
```

For large data sets build off the UI thread and assign the finished raster on the UI thread:

```csharp
var points = await LoadObservationsAsync();
var raster = await Task.Run(() => HeatmapRasterBuilder.Build(points, options));
layer.Raster = raster;
```

## Data across ±180°

Points are projected to Web Mercator and unwrapped around the **first valid point**, so a data set
straddling the antimeridian becomes one continuous grid instead of a world-wide raster:

```csharp
var pacific = new[]
{
    new HeatmapPoint(new GeoPoint(10, 179.5)),
    new HeatmapPoint(new GeoPoint(10, -179.5)),
    new HeatmapPoint(new GeoPoint(12, 178.8))
};

var raster = HeatmapRasterBuilder.Build(pacific, new HeatmapRasterOptions
{
    RadiusMeters = 50_000,
    CellSizeMeters = 5_000
});
// raster.Bounds ≈ [179.05 .. 180.98] — about 1.9° wide, not 359°
```

Both raster sampling and tile culling try longitude ± 360°, so the grid is drawn on both sides of the
antimeridian without splitting the layer. Data whose natural span exceeds 180° is unwrapped along the
shortest arc from the first point; the visible result is still correct, the grid may just be wider
than a hand-written bounding box.

## Interaction with the raster path

- Heatmap layers are composited in `RasterLayers` order; later layers are drawn on top.
- `Opacity` on `GlobeRasterLayer` multiplies the per-cell alpha from `HeatmapRasterOptions.Opacity`,
  so both controls stack.
- NODATA-style transparency comes for free: cells at or below `MinDensity` have alpha 0 and reveal
  the basemap below.
- An MBTiles or HTTP basemap may be used underneath; only the raster composition runs an extra
  per-tile sampling pass while the heatmap layer is visible.
- The heatmap is a static raster, not a vector layer: it does not react to zoom by re-binning. Build a
  finer grid (smaller `CellSizeMeters` / larger `MaxDimension`) if deep zoom needs more detail.

## Cost and limits

- Projection + kernel + smoothing is pure CPU work. Each point writes a kernel of about
  `π × (radius / cell)²` cells; smoothing adds two passes over the grid per `SmoothPasses` step.
- A single point kernel never covers more than roughly 256 × 256 cells: when `RadiusMeters` is large
  relative to `CellSizeMeters`, the cell size is enlarged automatically (the grid becomes coarser
  instead of locking the UI).
- The density field and smoothing buffer are capped at 8 million cells (≈64 MB per double buffer).
  Requests beyond that enlarge the cell automatically.
- `MaxDimension` caps the longest side at 2048 by default; `MaxDimension = 4096` doubles memory use
  in each direction.
- Build 100k+ points on a worker thread and cache the raster; rebuilding on every pointer move is not
  recommended.

## Demo and regression

```bash
# Weighted city clusters → density grid → colour ramp, then fly to the result
dotnet run --project samples/Globe3D.Demo -- --heatmap-test
```

The toolbar **热力图示例** button rebuilds the same data set in place and reports the point count,
grid size and bounds in the status bar and `demo.log` (`[HEATMAP]` line). The sample uses fixed seeds,
so screenshots and numbers are comparable between runs.

## Limitations

- The grid is generated in Web Mercator; the ground influence radius shrinks with `cos(latitude)`.
  For polar data sets, expect smaller ground footprints at high latitudes.
- Data unwrapping uses the shortest arc from the first valid point; when the natural span exceeds
  180° the grid may be wider than the visible data, which lowers effective resolution.
- The heatmap is a snapshot. There is no per-frame animation or accumulation API; rebuild and assign
  a new raster for time slices.
- Alpha is derived from density only. There is no separate "value" channel, so you cannot apply a
  second colour scale to the same raster.
