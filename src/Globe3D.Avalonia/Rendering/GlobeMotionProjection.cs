namespace Globe3D.Avalonia;

/// <summary>运动图标在当前相机下的屏幕投影结果（叠加层与 GL billboard 共用）。</summary>
internal readonly record struct MotionScreenInstance(
    GlobeMotionElement Element,
    double CenterX,
    double CenterY,
    double RotationRadians,
    double SizePixels,
    Vec3 WorldCenter);

/// <summary>
/// 叠加层与命中测试使用的屏幕投影：朝向按“当前点 → 前方参考点”的屏幕切线计算，
/// 因此三维倾斜、航向旋转与平面模式都能自动跟随。GL billboard 使用
/// <see cref="TrySampleBillboard"/> 逐个采样世界态，屏幕投影/朝向在顶点着色器完成。
/// </summary>
internal static class MotionProjector
{
    private const double DegreesToRadians = Math.PI / 180d;
    private const double FlatViewportMargin = 64d;

    /// <summary>把可见的运动元素投影到 <paramref name="output"/>（先清空）。</summary>
    public static void Project(OrbitCamera camera, IReadOnlyList<GlobeLayer> layers,
        double width, double height, List<MotionScreenInstance> output)
    {
        output.Clear();
        if (width <= 1d || height <= 1d)
            return;

        foreach (var layer in layers)
        {
            if (!layer.IsVisible)
                continue;

            foreach (var motion in layer.Motions)
            {
                if (!motion.IsVisible || !motion.TryGetFrame(out var position, out var forward))
                    continue;

                var radius = GeoMath.AltitudeToRadius(position.Altitude);
                var surface = GeoMath.LonLatToUnitVector(position.Longitude, position.Latitude);
                var world = surface * radius;

                // 球体遮挡：地表图标用点积快速剔除，带高度图标用线段-球求交
                if (!camera.IsFlat)
                {
                    var occluded = position.Altitude <= 1d
                        ? GeoMath.IsOccludedBySphere(camera.Position, surface)
                        : GeoMath.IsSegmentOccluded(camera.Position, world, 1f);
                    if (occluded)
                        continue;
                }

                if (!camera.ProjectGeo(position, width, height, out var sx, out var sy, out var depth))
                    continue;
                if (depth is < -1f or > 1f)
                    continue;
                if (camera.IsFlat &&
                    (sx < -FlatViewportMargin || sx > width + FlatViewportMargin ||
                     sy < -FlatViewportMargin || sy > height + FlatViewportMargin))
                    continue;

                var rotation = ResolveRotation(camera, motion, forward, sx, sy, width, height, out var valid);
                if (valid)
                {
                    motion.LastScreenRotationRadians = rotation;
                    motion.HasScreenRotation = true;
                }
                else if (motion.HasScreenRotation)
                {
                    // 前向参考点越过地平线或投影失败：沿用上一帧有效角度，避免临消失前突然转向
                    rotation = motion.LastScreenRotationRadians;
                }

                output.Add(new MotionScreenInstance(motion, sx, sy, rotation, Math.Max(4d, motion.Size), world));
            }
        }
    }

    /// <summary>
    /// 为 GL billboard 采样单个元素的世界中心与前向点；背面/地平线外返回 false。
    /// 屏幕投影、视口裁剪与朝向由顶点着色器完成，这里只做路径取点与廉价遮挡剔除。
    /// </summary>
    public static bool TrySampleBillboard(OrbitCamera camera, GlobeMotionElement motion,
        out Vec3 world, out Vec3 forwardWorld)
    {
        if (!motion.TryGetBillboardFrame(out world, out forwardWorld))
            return false;

        if (camera.IsFlat)
            return true;

        // 背面整点剔除；地平线附近的边缘遮挡交给 GL 深度测试
        var radius = world.Length;
        var surface = radius > 1e-6f ? world / radius : world;

        // 地表图标用点积快速剔除，带高度图标用线段-球求交
        return radius > 1.000001f
            ? !GeoMath.IsSegmentOccluded(camera.Position, world, 1f)
            : !GeoMath.IsOccludedBySphere(camera.Position, surface);
    }

    private static double ResolveRotation(OrbitCamera camera, GlobeMotionElement motion,
        GeoPoint forward, double sx, double sy, double width, double height, out bool valid)
    {
        valid = true;
        var rotation = motion.Orientation switch
        {
            GlobeMotionOrientation.Fixed => motion.FixedRotationDegrees * DegreesToRadians,
            GlobeMotionOrientation.NorthUp => 0d,
            _ => TryScreenTangent(camera, forward, sx, sy, width, height, out valid)
        };

        return rotation + motion.IconForwardOffsetDegrees * DegreesToRadians;
    }

    /// <summary>
    /// 屏幕切线角：图标“上方”对齐前进方向（y 向下，因此补偿 +90°）。
    /// 前向点被地平线遮挡、深度越界或与当前点重合时返回 false。
    /// </summary>
    private static double TryScreenTangent(OrbitCamera camera, GeoPoint forward,
        double sx, double sy, double width, double height, out bool valid)
    {
        valid = false;

        if (!camera.ProjectGeo(forward, width, height, out var fx, out var fy, out var depth))
            return 0d;
        if (depth is < -1f or > 1f)
            return 0d;

        if (!camera.IsFlat)
        {
            var radius = GeoMath.AltitudeToRadius(forward.Altitude);
            var world = GeoMath.LonLatToUnitVector(forward.Longitude, forward.Latitude) * radius;
            if (GeoMath.IsSegmentOccluded(camera.Position, world, 1f))
                return 0d;
        }
        else
        {
            // 平面模式投影按单点经度归一化：跨 ±180° 时把前向点展开到当前点所在的世界副本
            var worldWidth = camera.FlatScaleFactor * Math.Max(1d, height);
            if (fx - sx > worldWidth * 0.5d)
                fx -= worldWidth;
            else if (fx - sx < -worldWidth * 0.5d)
                fx += worldWidth;
        }

        var dx = fx - sx;
        var dy = fy - sy;
        if (Math.Abs(dx) < 1e-6d && Math.Abs(dy) < 1e-6d)
            return 0d;

        valid = true;
        return Math.Atan2(dy, dx) + Math.PI * 0.5d;
    }
}
