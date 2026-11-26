using System.Diagnostics;
using Silk.NET.OpenGLES;

namespace Globe3D.Avalonia;

/// <summary>单个运动图标的 GL 实例数据。</summary>
internal readonly record struct MotionBillboardInstance(
    Vec3 WorldCenter,
    Vec3 ForwardWorld,
    float Width,
    float Height,
    float Opacity,
    float RotationMode,
    float FixedAngle,
    MotionIconBitmap Icon);

/// <summary>一帧的运动图标快照：UI 线程构建，渲染线程消费；支持在消费完成后复用缓冲。</summary>
internal sealed class MotionBillboardFrame
{
    public MotionBillboardInstance[] Instances { get; private set; } = [];
    public MotionIconBitmap[] Icons { get; private set; } = [];
    public int InstanceCount { get; private set; }
    public int IconCount { get; private set; }
    public float ViewportWidth { get; private set; }
    public float ViewportHeight { get; private set; }

    private volatile bool _consumed = true;

    /// <summary>渲染线程是否已消费完该帧，可以安全复用。</summary>
    public bool Consumed => _consumed;

    /// <summary>开始写入新一帧，返回可写入的实例数组（长度不小于 instanceCount）。</summary>
    public MotionBillboardInstance[] Begin(int instanceCount, float viewportWidth, float viewportHeight)
    {
        if (Instances.Length < instanceCount)
            Instances = new MotionBillboardInstance[Math.Max(instanceCount, Instances.Length * 2)];

        InstanceCount = instanceCount;
        IconCount = 0;
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
        _consumed = false;
        return Instances;
    }

    /// <summary>写入本帧使用的图标列表（通常在实例填充完成后调用）。</summary>
    public void SetIcons(List<MotionIconBitmap> icons)
    {
        if (Icons.Length < icons.Count)
            Icons = new MotionIconBitmap[Math.Max(icons.Count, Icons.Length * 2)];

        for (var i = 0; i < icons.Count; i++)
            Icons[i] = icons[i];
        IconCount = icons.Count;
    }

    public void MarkConsumed() => _consumed = true;
}

/// <summary>billboard 后端的最近一帧统计（渲染线程写入、UI 线程读取）。</summary>
internal readonly record struct MotionRenderStats(
    int Instances,
    int Batches,
    int Textures,
    double UploadMilliseconds,
    double DrawMilliseconds);

/// <summary>
/// 运动图标的实例化 billboard 渲染器：四边形在顶点着色器里按屏幕像素展开并旋转，
/// 深度取图标世界中心，因此可被球体正确遮挡。按图标纹理分批，每批一次 instanced draw。
/// </summary>
internal sealed class GlobeMotionBillboardRenderer : IDisposable
{
    internal const int FloatsPerInstance = 11; // world.xyz, forward.xyz, size.xy, opacity, mode, fixedAngle

    private readonly GL _gl;
    private GlProgram? _program;
    private uint _vao;
    private uint _quadVbo;
    private uint _instanceVbo;

    private readonly Dictionary<MotionIconBitmap, uint> _textures = new();
    private float[] _instanceData = new float[FloatsPerInstance * 32];
    private readonly List<MotionIconBitmap> _batchIcons = new();
    private readonly List<int> _batchCounts = new();
    private readonly List<int> _batchStarts = new();
    private readonly List<int> _batchCursor = new();
    private readonly Dictionary<MotionIconBitmap, int> _batchIndex = new();
    private readonly HashSet<MotionIconBitmap> _frameIcons = new();
    private readonly List<MotionIconBitmap> _staleTextures = new();
    private readonly object _statsGate = new();
    private MotionRenderStats _lastStats;

    public unsafe GlobeMotionBillboardRenderer(GL gl, bool isOpenGlEs)
    {
        _gl = gl;
        try
        {
            _program = new GlProgram(gl, GlobeShaders.BillboardVertex, GlobeShaders.BillboardFragment,
                "motion-billboard", isOpenGlEs);

            var quad = new float[] { -0.5f, -0.5f, 0.5f, -0.5f, -0.5f, 0.5f, 0.5f, 0.5f };

            _vao = gl.GenVertexArrays(1);
            gl.BindVertexArray(_vao);

            _quadVbo = gl.GenBuffers(1);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _quadVbo);
            unsafe
            {
                fixed (float* pointer = quad)
                {
                    gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(quad.Length * sizeof(float)),
                        pointer, BufferUsageARB.StaticDraw);
                }
            }

            gl.EnableVertexAttribArray(0);
            gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), (void*)0);

            _instanceVbo = gl.GenBuffers(1);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, _instanceVbo);

            var stride = FloatsPerInstance * sizeof(float);
            // world.xyz
            gl.EnableVertexAttribArray(1);
            gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, (uint)stride, (void*)0);
            gl.VertexAttribDivisor(1, 1);
            // forward.xyz
            gl.EnableVertexAttribArray(2);
            gl.VertexAttribPointer(2, 3, VertexAttribPointerType.Float, false, (uint)stride, (void*)(3 * sizeof(float)));
            gl.VertexAttribDivisor(2, 1);
            // size.xy
            gl.EnableVertexAttribArray(3);
            gl.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, (uint)stride, (void*)(6 * sizeof(float)));
            gl.VertexAttribDivisor(3, 1);
            // opacity
            gl.EnableVertexAttribArray(4);
            gl.VertexAttribPointer(4, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(8 * sizeof(float)));
            gl.VertexAttribDivisor(4, 1);
            // rotation mode
            gl.EnableVertexAttribArray(5);
            gl.VertexAttribPointer(5, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(9 * sizeof(float)));
            gl.VertexAttribDivisor(5, 1);
            // fixed angle / tangent offset
            gl.EnableVertexAttribArray(6);
            gl.VertexAttribPointer(6, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(10 * sizeof(float)));
            gl.VertexAttribDivisor(6, 1);

            gl.BindVertexArray(0);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);

            IsReady = true;
        }
        catch
        {
            IsReady = false;
            Dispose();
        }
    }

    public bool IsReady { get; private set; }

    /// <summary>绘制一帧运动图标；<paramref name="viewProjection"/> 来自当前帧的球体投影。</summary>
    public void Render(MotionBillboardFrame? frame, in Mat4 viewProjection)
    {
        if (!IsReady || _program == null || frame == null)
            return;

        var instances = frame.Instances;
        var instanceCount = frame.InstanceCount;
        _frameIcons.Clear();
        for (var i = 0; i < frame.IconCount; i++)
        {
            var icon = frame.Icons[i];
            _frameIcons.Add(icon);
            if (!_textures.ContainsKey(icon))
                UploadIcon(icon);
        }

        if (instanceCount == 0 || frame.ViewportWidth <= 1f || frame.ViewportHeight <= 1f)
        {
            TrimTextures();
            frame.MarkConsumed();
            return;
        }

        // 按纹理分批，保证每批一次 instanced draw
        _batchIndex.Clear();
        _batchIcons.Clear();
        _batchCounts.Clear();
        for (var i = 0; i < instanceCount; i++)
        {
            var instance = instances[i];
            if (!_textures.ContainsKey(instance.Icon))
                continue;

            if (!_batchIndex.TryGetValue(instance.Icon, out var batch))
            {
                batch = _batchIcons.Count;
                _batchIndex[instance.Icon] = batch;
                _batchIcons.Add(instance.Icon);
                _batchCounts.Add(0);
            }

            _batchCounts[batch]++;
        }

        var total = 0;
        _batchStarts.Clear();
        _batchCursor.Clear();
        foreach (var count in _batchCounts)
        {
            _batchStarts.Add(total);
            _batchCursor.Add(0);
            total += count;
        }

        if (total == 0)
        {
            TrimTextures();
            frame.MarkConsumed();
            return;
        }

        var required = total * FloatsPerInstance;
        if (_instanceData.Length < required)
            Array.Resize(ref _instanceData, Math.Max(required, _instanceData.Length * 2));

        for (var i = 0; i < instanceCount; i++)
        {
            var instance = instances[i];
            if (!_batchIndex.TryGetValue(instance.Icon, out var batch))
                continue;

            var offset = (_batchStarts[batch] + _batchCursor[batch]) * FloatsPerInstance;
            _batchCursor[batch]++;

            _instanceData[offset] = instance.WorldCenter.X;
            _instanceData[offset + 1] = instance.WorldCenter.Y;
            _instanceData[offset + 2] = instance.WorldCenter.Z;
            _instanceData[offset + 3] = instance.ForwardWorld.X;
            _instanceData[offset + 4] = instance.ForwardWorld.Y;
            _instanceData[offset + 5] = instance.ForwardWorld.Z;
            _instanceData[offset + 6] = instance.Width;
            _instanceData[offset + 7] = instance.Height;
            _instanceData[offset + 8] = instance.Opacity;
            _instanceData[offset + 9] = instance.RotationMode;
            _instanceData[offset + 10] = instance.FixedAngle;
        }

        var g = _gl;
        g.BindVertexArray(_vao);
        g.BindBuffer(BufferTargetARB.ArrayBuffer, _instanceVbo);
        var uploadStarted = Stopwatch.GetTimestamp();
        unsafe
        {
            fixed (float* pointer = _instanceData)
            {
                g.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(required * sizeof(float)), pointer,
                    BufferUsageARB.DynamicDraw);
            }
        }

        var uploadMilliseconds = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;

        _program.Use();
        _program.SetMatrix("uViewProj", viewProjection);
        _program.SetVec2("uViewport", frame.ViewportWidth, frame.ViewportHeight);
        _program.SetInt("uTexture", 0);

        g.ActiveTexture(TextureUnit.Texture0);
        g.Enable(EnableCap.DepthTest);
        g.DepthFunc(DepthFunction.Lequal);
        g.DepthMask(false);
        g.Disable(EnableCap.CullFace);
        g.Enable(EnableCap.Blend);
        g.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

        var drawStarted = Stopwatch.GetTimestamp();
        var drawnBatches = 0;
        for (var i = 0; i < _batchIcons.Count; i++)
        {
            var count = _batchCounts[i];
            if (count <= 0)
                continue;

            if (!_textures.TryGetValue(_batchIcons[i], out var texture))
                continue;

            // GLES 3.0 的 DrawArraysInstanced 没有 baseInstance：
            // 每批绘制前把实例属性的起始偏移移到该批数据起点
            var baseOffset = (uint)(_batchStarts[i] * FloatsPerInstance * sizeof(float));
            var stride = (uint)(FloatsPerInstance * sizeof(float));
            unsafe
            {
                g.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)baseOffset);
                g.VertexAttribPointer(2, 3, VertexAttribPointerType.Float, false, stride,
                    (void*)(baseOffset + 3u * sizeof(float)));
                g.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, stride,
                    (void*)(baseOffset + 6u * sizeof(float)));
                g.VertexAttribPointer(4, 1, VertexAttribPointerType.Float, false, stride,
                    (void*)(baseOffset + 8u * sizeof(float)));
                g.VertexAttribPointer(5, 1, VertexAttribPointerType.Float, false, stride,
                    (void*)(baseOffset + 9u * sizeof(float)));
                g.VertexAttribPointer(6, 1, VertexAttribPointerType.Float, false, stride,
                    (void*)(baseOffset + 10u * sizeof(float)));
            }

            g.BindTexture(TextureTarget.Texture2D, texture);
            g.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 4, (uint)count);
            drawnBatches++;
        }

        var drawMilliseconds = Stopwatch.GetElapsedTime(drawStarted).TotalMilliseconds;

        g.BindTexture(TextureTarget.Texture2D, 0);
        g.Disable(EnableCap.Blend);
        g.DepthMask(true);
        g.BindVertexArray(0);

        TrimTextures();
        lock (_statsGate)
        {
            _lastStats = new MotionRenderStats(total, drawnBatches, _textures.Count,
                uploadMilliseconds, drawMilliseconds);
        }

        frame.MarkConsumed();
    }

    /// <summary>读取最近一帧统计（UI 线程调用）。</summary>
    public MotionRenderStats GetStats()
    {
        lock (_statsGate)
            return _lastStats;
    }

    private void UploadIcon(MotionIconBitmap icon)
    {
        if (icon.Width <= 0 || icon.Height <= 0 || icon.Pixels.Length < icon.Width * icon.Height * 4)
            return;

        var handle = _gl.GenTextures(1);
        if (handle == 0)
            return;

        _gl.BindTexture(TextureTarget.Texture2D, handle);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);

        unsafe
        {
            fixed (byte* pointer = icon.Pixels)
            {
                _gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8,
                    (uint)icon.Width, (uint)icon.Height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, pointer);
            }
        }

        _textures[icon] = handle;
    }

    private void TrimTextures()
    {
        if (_textures.Count == 0)
            return;

        _staleTextures.Clear();
        foreach (var pair in _textures)
        {
            if (!_frameIcons.Contains(pair.Key))
                _staleTextures.Add(pair.Key);
        }

        foreach (var icon in _staleTextures)
        {
            if (_textures.Remove(icon, out var handle))
                DeleteTexture(handle);
        }
    }

    /// <summary>释放全部图标纹理（切回叠加层后调用，需在渲染线程执行）。</summary>
    public void ReleaseTextures()
    {
        foreach (var handle in _textures.Values)
            DeleteTexture(handle);
        _textures.Clear();
        lock (_statsGate)
            _lastStats = default;
    }

    public void Dispose()
    {
        IsReady = false;
        _program?.Dispose();
        _program = null;

        foreach (var handle in _textures.Values)
            DeleteTexture(handle);
        _textures.Clear();

        DeleteVertexArray(_vao);
        DeleteBuffer(_quadVbo);
        DeleteBuffer(_instanceVbo);
        _vao = _quadVbo = _instanceVbo = 0;
    }

    private unsafe void DeleteTexture(uint handle)
    {
        if (handle != 0)
            _gl.DeleteTextures(1, &handle);
    }

    private unsafe void DeleteBuffer(uint handle)
    {
        if (handle != 0)
            _gl.DeleteBuffers(1, &handle);
    }

    private unsafe void DeleteVertexArray(uint handle)
    {
        if (handle != 0)
            _gl.DeleteVertexArrays(1, &handle);
    }
}
