using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Globe3D.Avalonia;

/// <summary>瓦片图像解码辅助：把 PNG/JPEG 等字节流解码为 RGBA8888 缓冲。</summary>
internal static class TileImageCodec
{
    /// <summary>把编码图像解码为 RGBA（非预乘 alpha）；失败时返回 null。</summary>
    public static byte[]? DecodeToRgba(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var bitmap = new Bitmap(stream);
            var size = bitmap.PixelSize;
            if (size.Width <= 0 || size.Height <= 0)
                return null;

            var stride = size.Width * 4;
            var pixels = new byte[stride * size.Height];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height),
                    handle.AddrOfPinnedObject(), pixels.Length, stride);
            }
            finally
            {
                handle.Free();
            }

            // OpenGL ES 3.0 核心不支持 GL_BGRA 上传，统一转为 RGBA 通道顺序
            var format = bitmap.Format;
            if (format is null || format == PixelFormat.Bgra8888)
            {
                for (var i = 0; i + 3 < pixels.Length; i += 4)
                    (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            }

            width = size.Width;
            height = size.Height;
            return pixels;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把编码图像解码为 <see cref="DecodedTile"/>；失败时返回 null。</summary>
    public static DecodedTile? Decode(TileId id, byte[] data)
    {
        var pixels = DecodeToRgba(data, out var width, out var height);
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
}
