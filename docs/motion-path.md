# Motion elements (path-following icons)

`GlobeLayer.Motions` holds icons that move along a great-circle polyline, rotate with the route's
on-screen tangent and can be played, paused, seeked or looped. Rendering can use the Avalonia overlay
(default for small counts, with labels/hover) or an instanced OpenGL billboard backend for large
numbers; `MotionRenderMode` selects Auto / Overlay / Billboard.

## Quick start

```csharp
var path = new GlobeMotionPath()
    .AddPoint(31.2304, 121.4737)   // People's Square, Shanghai
    .AddPoint(31.2400, 121.4938)   // The Bund
    .AddPoint(31.2288, 121.5162);  // Century Park

// Optional: draw the route itself
var route = new GlobePolylineVector { Stroke = Brushes.DeepSkyBlue, DashStyle = DashStyle.Dash };
foreach (var p in path.Points)
    route.AddPoint(p.Latitude, p.Longitude);

var layer = new GlobeLayer("Motion");
layer.Vectors.Add(route);
layer.Motions.Add(new GlobeMotionElement
{
    Name = "Car",
    Path = path,
    ImagePath = @"Assets\car.svg",
    Size = 34,
    Duration = TimeSpan.FromSeconds(14),
    Loop = GlobeMotionLoop.Loop,
    Orientation = GlobeMotionOrientation.ScreenTangent
});

globe.Layers.Add(layer);

var car = layer.Motions[0];
car.Play();                       // Pause() / Stop() / Seek(0.5)
globe.MotionClicked += (_, e) => Console.WriteLine($"clicked {e.Element.Name} at {e.Element.Progress:P0}");
```

## Examples

### Fleet: several elements on one route

All elements in a layer share the control's animation clock but keep their own duration, speed,
orientation and loop mode:

```csharp
var fleet = new GlobeLayer("Fleet");

fleet.Motions.Add(new GlobeMotionElement
{
    Name = "Truck A",
    Path = path,
    ImagePath = @"Assets\car.svg",
    Size = 34,
    SpeedMetersPerSecond = 12.5,           // overrides Duration
    IconForwardOffsetDegrees = -90,        // artwork faces right
    Loop = GlobeMotionLoop.PingPong
});

fleet.Motions.Add(new GlobeMotionElement
{
    Name = "Drone B",
    Path = path,
    ImagePath = @"Assets\radar.svg",
    Size = 26,
    Duration = TimeSpan.FromSeconds(40),
    Opacity = 0.9,
    Orientation = GlobeMotionOrientation.NorthUp
});

fleet.Motions[1].Seek(0.35);               // start at 35%
fleet.Motions[0].Play();
fleet.Motions[1].Play();
globe.Layers.Add(fleet);
```

`SpeedMetersPerSecond` is derived from `Path.LengthMeters`, so the same value gives a consistent
physical speed regardless of route length; `Duration` is only used when the speed is ≤ 0.

### Click to pause, resume and inspect

Hit testing is backend independent and works while paused and while GL billboards are drawing:

```csharp
globe.MotionClicked += (_, e) =>
{
    var element = e.Element;
    if (element.IsPlaying)
        element.Pause();
    else
        element.Play();

    var distance = element.Progress * element.Path.LengthMeters;
    var position = element.Path.GetPosition(distance, out var bearing);
    Console.WriteLine($"{element.Name}: {position}, bearing {bearing:0}°");
};

// Programmatic hit test (for example a hover cursor)
var hovered = globe.HitTestMotion(pointerPosition);
```

The hit area is a bounding circle around the rotated icon, projected with the current camera on every
query, so it stays accurate when the camera moves between frames.

### Replay a recorded track

```csharp
var track = new GlobeMotionPath()
    .AddPoints(recordedPoints)   // IEnumerable<GeoPoint> from a GPX or your own log
    .AddPoint(lastLatitude, lastLongitude);

track.Closed = true;             // add the closing segment back to the first point

var replayer = new GlobeMotionElement
{
    Name = "Track replay",
    Path = track,
    ImagePath = @"Assets\pin.png",
    SpeedMetersPerSecond = 8.0,
    Loop = GlobeMotionLoop.None,
    Orientation = GlobeMotionOrientation.ScreenTangent
};

replayer.Completed += (_, _) => Console.WriteLine("arrived");
replayer.Play();
```

Use `Seek(progress)` for a scrubber; a paused element keeps the last valid screen rotation, so it
does not spin while the user drags the slider.

### Change the path or icon at run time

```csharp
// Append a leg while the vehicle is moving
track.AddPoint(31.2200, 121.5200);

element.Path = track;            // swap the whole path if needed
element.ImagePath = @"Assets\car-blue.svg";
element.Size = 40;

globe.Refresh();                 // style/path changes need an explicit refresh
```

Playback methods (`Play`, `Pause`, `Stop`, `Seek`) invalidate automatically; direct property writes
do not, because the control renders on demand.

### Drive UI from progress

```csharp
element.ProgressChanged += (_, _) =>
{
    progressBar.Value = element.Progress;                       // keep handlers light
};

element.Completed += (_, _) => statusText.Text = "arrived";
```

`ProgressChanged` fires about once per frame while playing. Do not rebuild layers or rasters inside
the handler; marshal expensive work to `Dispatcher.UIThread.Post` or a worker.

### Choosing a backend

```csharp
// Small counts: overlay gives the nicest text/hover composition
globe.MotionRenderMode = GlobeMotionRenderMode.Overlay;

// Hundreds of icons: force the instanced GL backend
globe.MotionRenderMode = GlobeMotionRenderMode.Billboard;

// Default: overlay below BillboardThreshold, billboards above it
globe.MotionRenderMode = GlobeMotionRenderMode.Auto;
globe.BillboardThreshold = 256;

var (backend, instances) = globe.GetMotionDiagnostics();
```

Flat mode and contexts without a working GLES 3.0 surface always fall back to the overlay while
keeping the configured mode. The icons themselves are identical in both backends; only the z-order
changes (see the limitations at the end).

### Custom images and SVG

```csharp
// File path: loaded on first draw and cached
element.ImagePath = @"Assets\car.svg";

// Any IImage: Bitmap, RenderTargetBitmap or a third-party IImage
element.Image = new Bitmap(@"Assets\car.png");

// Built-in SVG from a string (same renderer as image markers)
element.Image = MarkerImage.FromSvg("<svg viewBox='0 0 24 24'>...</svg>");
```

`Image` takes precedence over `ImagePath`. A failed load sets `ImageError` and the element falls back
to a built-in triangle, so a broken asset never makes the layer invisible.

## Path semantics

- Segments are great-circle arcs; `LengthMeters` is the sum of segment distances and is recomputed
  lazily after `AddPoint` / `AddPoints` / `Clear` or a `Closed` change.
- `GetPosition(distance, out bearing)` returns the interpolated position (altitude interpolated
  linearly) and the initial bearing of the current segment. Distances are clamped to `[0, length]`.
- Antimeridian crossing is handled by `Geodesy.Destination`, which normalizes longitude back to
  `[-180, 180]`; longitudes in the input may use the 0..360 convention.
- `Closed = true` adds the closing segment (last → first) without duplicating the first point.
- `Path` can be replaced on a running element; call `globe.Refresh()` afterwards so cached icons,
draw sizes and billboard slots are rebuilt.

## Orientation

| Mode | Behaviour |
| --- | --- |
| `ScreenTangent` (default) | The icon's "up" follows the route's tangent **on screen**. Works in 3D tilt, rotated heading and flat mode. |
| `NorthUp` | The icon stays screen-up (useful for symmetric markers or arrows without a heading). |
| `Fixed` | Uses `FixedRotationDegrees` (degrees clockwise). |

`IconForwardOffsetDegrees` calibrates the artwork: icons are assumed to point up; a car drawn facing
right uses `-90`. The forward direction is sampled from a point 1% of the path ahead (clamped to
25–500 m), so the heading stays stable near the end of the route and at sharp corners. At the very
end (for example `Loop = None` after completion, or `Seek(1)`) the forward point is reflected about
the current position, so both backends keep the route tangent instead of falling back to screen-up.

## Playback

| Member | Description |
| --- | --- |
| `Duration` | Full path traversal time; default 20 s |
| `SpeedMetersPerSecond` | When > 0, overrides `Duration` (`length / speed`) |
| `Loop` | `None` (stop at end), `Loop` (restart) or `PingPong` (back and forth; the icon flips to follow the travel direction on the return leg) |
| `Progress` | 0..1, read-only; use `Seek(progress)` to jump |
| `Play()` / `Pause()` / `Stop()` | Playback control; `Stop` resets to the start |
| `ProgressChanged` | Raised about once per frame while playing – keep handlers light |
| `Completed` | Raised when the end is reached (each pass for loop/ping-pong) |

The control's animation clock (`DispatcherTimer`, ~16 ms) drives all playing elements and stops
automatically when nothing is playing, so an idle globe still costs no CPU.

## Render backends

| Mode | Behaviour |
| --- | --- |
| `Overlay` | Drawn in the Avalonia overlay with `DrawImage` rotation; the whole overlay is repainted per motion frame. Flat mode always uses this backend. |
| `Billboard` | Instanced quads in `GlobeSurface`, drawn between the globe and the atmosphere; icons are rasterized to textures and batched per icon; depth-tested against the globe depth buffer. 3D only. |
| `Auto` (default) | Uses billboards when the number of visible motions reaches `BillboardThreshold` (default 256) and the GL backend is available; otherwise the overlay. |

```csharp
globe.MotionRenderMode = GlobeMotionRenderMode.Billboard;
globe.BillboardThreshold = 256;                       // Auto switch threshold
var (backend, instances) = globe.GetMotionDiagnostics();
```

- Any `IImage` (including SVG) is rasterized once per display size (2× logical size, capped at 128 px)
  and cached; changing the image or size needs `globe.Refresh()`.
- Billboard centre projection, viewport clipping and screen-tangent rotation are computed in the
  vertex shader from per-instance world/forward positions; the CPU only advances progress, samples
  the path, culls the back side and maps icons.
- Billboard depth comes from the icon's world centre with a small bias, so the whole icon is
  occlusion-tested at its centre; near the horizon a sliver may overlap the limb.
- Flat mode and unavailable GL contexts fall back to the overlay automatically while keeping the
  configured `MotionRenderMode`.
- Hit testing, `HitTestMotion` and `MotionClicked` are backend-independent: hit areas are projected
  from the current camera on each query (billboard icons are not drawn in the overlay).

## Interaction

- `globe.HitTestMotion(point)` returns the topmost motion element under the pointer.
- `globe.MotionClicked` fires before marker/ground clicks when a motion icon is hit.
- Hit testing uses a bounding circle around the rotated icon, projected with the current camera on
  every query; paused elements remain clickable.

## Rendering and performance

- Icons are drawn in the Avalonia overlay or by the GL billboard backend, after markers and before
  labels/hover tips (labels always stay in the overlay).
- Hidden layers/elements keep advancing in time (simulation stays continuous) but do not invalidate
  the overlay; when they become visible again the current progress is drawn on the next frame.
- Overlay frames repaint the whole overlay (regions, vectors, markers, labels, scale bar); the GL
  backend instead updates one instance buffer and draws one instanced batch per icon texture. For a
  handful of icons the overlay is cheaper; for hundreds the GL backend avoids the full repaint.
- Overlay frames cost roughly < 0.1 ms for a handful of elements, 1–4 ms for 100–300. For billboards
  the CPU cost is path/world sampling and icon mapping; per-instance screen projection and rotation
  run on the GPU. `BuildMilliseconds` in the performance snapshot measures that CPU work.
- Rasterized icons, draw sizes and rotation parameters are cached per element and rebuilt only by
  `Refresh()` or layer/collection changes, so steady-state frames never re-parse icons.
- While the camera and viewport are unchanged billboard slots are refreshed round-robin: 1/3 of the
  slots per frame, the rest keep the previous world positions. Camera movement, viewport resizes and
  collection/style changes trigger a full resample. Occluded elements keep a zero-sized slot instead
  of being removed, so slot indices stay stable; `SampledMotions` in the snapshot reports how many
  slots were resampled in the last frame (≈ instances / 3). `MotionStaggerFrames` (default 3)
  controls the period; set it to 1 to resample every frame. At overview zooms the offset between
  updates is a fraction of a pixel, while very fast icons at deep zoom may prefer 1–2.
- Setting `Path` (including point edits), `Image`, `ImagePath`, `Size`, `Opacity`, `IsVisible`,
  `Orientation`, `FixedRotationDegrees` or `IconForwardOffsetDegrees` on an existing element requires
  `globe.Refresh()`; playback methods invalidate automatically.

## Stress demo and metrics

Run the staged stress demo (1,000 then 10,000 moving icons, four shared textures):

```bash
dotnet run --project samples/Globe3D.Demo -- --motion-stress-test --auto-close 18
```

For a 60 Hz budget check run the benchmark (10,000 icons, 240 samples at 20 ms):

```bash
dotnet run --project samples/Globe3D.Demo -- --motion-bench --auto-close 14
```

`demo.log` records `[MOTION-STRESS]` and `[MOTION-BENCH]` lines with FPS/frame time from
`GetPerformanceSnapshot()` and `GlobeMotionPerformanceSnapshot`: `backend`, visible motions, billboard
instances, slots resampled this frame (`sampled`), draw batches, texture count, UI build time
(average / p95 / max), instance upload time, draw time and instance buffer size. The bench line also
reports `frameAvgMs` / `frameMaxMs` and `budget60Ok` (build p95 + average GL frame ≤ 16.7 ms).

Example on a desktop iGPU (1080p, four shared icons; numbers are machine dependent):

| Targets | Instances | Batches | Textures | UI build | Upload | Draw | FPS* |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1,000 | 1000 | 4 | 4 | ~0.2–0.4 ms | <0.1 ms | ~0.1 ms | ~28–36 |
| 10,000 | 10000 | 4 | 4 | ~1.6–2.5 ms | <0.1 ms | ~0.2 ms | ~30–33 |

\* The development display used for these measurements refreshes at about 30 Hz; FPS is capped by
the display rather than by the motion pipeline. The table lists Debug builds with the default
stagger (3); a Release build of the same 10k bench measures ~0.8 ms average / ~2.0 ms p95 UI build,
and disabling the stagger (`MotionStaggerFrames = 1`, full resample every frame) measures ~4.4 ms
Debug / ~1.4 ms Release average.

At 10,000 instances the instance buffer is 429 KB (11 floats per instance) and the backend issues 4
draw calls, so the GL buffer and texture batching are far from their limits. With projection on the
GPU, per-element caches and staggered slot refresh the Debug CPU build dropped from ~17 ms to
~2.3 ms average (p95 ~3.5 ms), and a Release build measures ~0.8 ms average (p95 ~2.0 ms). Together
with the ~2.0–2.8 ms GL frame the pipeline stays comfortably inside the 16.7 ms budget of a 60 Hz
display. Pushing to tens of thousands would need moving world-frame generation off the UI thread.

## Limitations

- Motion elements do not draw text labels; add a `GlobeLabel` or a marker label next to the route if
  needed (billboard mode never draws text).
- The overlay renderer rotates the whole icon in screen space; billboards use the same screen-space
  rotation. Perspective foreshortening of the artwork is not simulated.
- Billboard depth is sampled at the icon centre (with a small bias), not per fragment; icons partly
  behind the horizon may overlap the limb by a sliver.
- Billboard icons are rasterized at 2× their logical size (capped at 128 px); very large icon sizes
  will look softer than the vector overlay.
- Billboards are batched by icon texture and are not depth-sorted; heavily overlapping translucent
  icons may blend in draw order.
- With the default staggered refresh icons are resampled at 1/3 of the frame rate while the camera
  is idle; very fast icons at deep zoom can step slightly. Set `MotionStaggerFrames = 1` to
  resample every frame.
- The GL backend is 3D-only; flat mode and GL initialization failures transparently use the overlay.
- GL billboards are drawn below the Avalonia overlay, so route lines, markers and labels appear above
  moving icons; the overlay backend draws motion icons above markers and route lines. Pick the
  backend that matches the desired z-order (Auto uses the overlay for small counts).
