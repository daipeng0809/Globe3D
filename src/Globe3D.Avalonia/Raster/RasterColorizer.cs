// 色带与拉伸为本项目自有实现，色标由项目自行定义，不包含第三方调色板数据。
namespace Globe3D.Avalonia;

/// <summary>单波段数值的拉伸与色带着色工具（GeoTIFF / ASCII Grid 共用）。</summary>
internal static class RasterColorizer
{
    /// <summary>
    /// 把单波段数值着色到 RGBA 缓冲。<paramref name="maxValue"/> 用于 None 拉伸时的上限
    /// （8 位为 255，16 位为 65535）。
    /// </summary>
    public static void Colorize(float[] values, byte[] target, double? noData, GeoRasterColorRamp ramp,
        GeoRasterStretch stretch, bool invert, double maxValue)
    {
        var low = 0d;
        var high = maxValue;
        if (stretch != GeoRasterStretch.None && !TryComputeRange(values, noData, stretch, out low, out high))
            return;

        if (high - low < 1e-9d)
            high = low + 1d;

        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (!IsValidSample(value, noData))
                continue;

            var normalized = Math.Clamp((value - low) / (high - low), 0d, 1d);
            if (invert)
                normalized = 1d - normalized;

            var (r, g, b) = RampColor(ramp, normalized);
            var offset = i * 4;
            target[offset] = r;
            target[offset + 1] = g;
            target[offset + 2] = b;
            target[offset + 3] = 255;
        }
    }

    /// <summary>判断样本是否有效（非 NaN 且不等于 NODATA）。</summary>
    public static bool IsValidSample(float value, double? noData) =>
        !float.IsNaN(value) && (!noData.HasValue || Math.Abs(value - noData.Value) >= 0.5d);

    /// <summary>计算拉伸区间：MinMax 取极值，Percentile 取 2%-98% 分位。</summary>
    public static bool TryComputeRange(float[] values, double? noData, GeoRasterStretch stretch,
        out double low, out double high)
    {
        low = 0d;
        high = 1d;
        var min = double.MaxValue;
        var max = double.MinValue;
        var any = false;

        foreach (var value in values)
        {
            if (!IsValidSample(value, noData))
                continue;
            any = true;
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }

        if (!any)
            return false;

        low = min;
        high = max;
        if (stretch != GeoRasterStretch.Percentile || max - min < 1e-9d)
            return true;

        const int bucketCount = 1024;
        var buckets = new int[bucketCount];
        var total = 0;
        var span = max - min;
        foreach (var value in values)
        {
            if (!IsValidSample(value, noData))
                continue;
            var bucket = Math.Clamp((int)((value - min) / span * (bucketCount - 1)), 0, bucketCount - 1);
            buckets[bucket]++;
            total++;
        }

        if (total == 0)
            return false;

        var lowTarget = total * 0.02d;
        var highTarget = total * 0.98d;
        var cumulative = 0;
        var lowBucket = -1;
        var highBucket = -1;
        for (var i = 0; i < bucketCount; i++)
        {
            cumulative += buckets[i];
            if (lowBucket < 0 && cumulative >= lowTarget)
                lowBucket = i;
            if (cumulative >= highTarget)
            {
                highBucket = i;
                break;
            }
        }

        if (lowBucket >= 0)
            low = min + span * lowBucket / (bucketCount - 1);
        if (highBucket >= 0)
            high = min + span * highBucket / (bucketCount - 1);
        return true;
    }

    /// <summary>按归一化值 t ∈ [0,1] 取色带颜色。</summary>
    public static (byte R, byte G, byte B) RampColor(GeoRasterColorRamp ramp, double t)
    {
        t = Math.Clamp(t, 0d, 1d);
        return ramp switch
        {
            GeoRasterColorRamp.Terrain => Interpolate(t,
                [(0d, (0, 48, 20)), (0.25d, (32, 110, 48)), (0.5d, (140, 180, 90)),
                 (0.7d, (190, 160, 100)), (0.85d, (150, 120, 100)), (1d, (255, 255, 255))]),
            GeoRasterColorRamp.Jet => Interpolate(t,
                [(0d, (0, 0, 128)), (0.25d, (0, 200, 255)), (0.5d, (0, 255, 80)),
                 (0.75d, (255, 220, 0)), (1d, (220, 0, 0))]),
            GeoRasterColorRamp.CoolWarm => Interpolate(t,
                [(0d, (59, 76, 192)), (0.5d, (221, 221, 221)), (1d, (180, 4, 38))]),
            _ => ((byte)Math.Round(t * 255d), (byte)Math.Round(t * 255d), (byte)Math.Round(t * 255d))
        };
    }

    private static (byte R, byte G, byte B) Interpolate(double t,
        (double Stop, (int R, int G, int B) Color)[] stops)
    {
        for (var i = 0; i < stops.Length - 1; i++)
        {
            var a = stops[i];
            var b = stops[i + 1];
            if (t < a.Stop || t > b.Stop || b.Stop <= a.Stop)
                continue;

            var f = (t - a.Stop) / (b.Stop - a.Stop);
            return ((byte)Math.Round(a.Color.R + (b.Color.R - a.Color.R) * f),
                (byte)Math.Round(a.Color.G + (b.Color.G - a.Color.G) * f),
                (byte)Math.Round(a.Color.B + (b.Color.B - a.Color.B) * f));
        }

        var last = stops[^1].Color;
        return ((byte)last.R, (byte)last.G, (byte)last.B);
    }
}
