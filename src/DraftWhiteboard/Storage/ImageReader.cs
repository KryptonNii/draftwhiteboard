using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DraftWhiteboard.Storage;

internal static class ImageReader
{
    // 截图工具、浏览器和资源管理器提供的格式不同。优先使用保留透明度的 PNG。
    internal static BitmapSource? ReadClipboard(IDataObject? data)
    {
        if (data == null) return null;
        foreach (string format in new[] { "PNG", "image/png" })
        {
            try
            {
                if (data.GetData(format, false) is Stream stream)
                {
                    if (stream.CanSeek) stream.Position = 0;
                    return Decode(stream);
                }
            }
            catch (Exception ex) when (IsImageError(ex))
            {
                // 有些程序只登记了 PNG 格式，实际只能提供 Windows 位图。
            }
        }

        if (data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            foreach (string path in paths)
            {
                if (Path.GetExtension(path).ToLowerInvariant() is not
                    (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp")) continue;
                using FileStream file = File.OpenRead(path);
                return Decode(file);
            }
        }
        if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
            return Snapshot(bitmap, clipboardBitmap: true);
        return null;
    }

    internal static bool IsImageError(Exception ex) =>
        ex is IOException or ExternalException or InvalidOperationException or NotSupportedException
            or ArgumentException or FormatException or UnauthorizedAccessException;

    internal static BitmapSource Decode(Stream stream)
    {
        BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
        BitmapFrame frame = decoder.Frames[0];
        BitmapSource source = frame;
        if (decoder is JpegBitmapDecoder && frame.Metadata is BitmapMetadata metadata)
        {
            // 手机竖拍的 JPEG 常把方向单独写在 EXIF 中。
            int angle = metadata.GetQuery("/app1/ifd/{ushort=274}") switch
            {
                (ushort)3 => 180,
                (ushort)6 => 90,
                (ushort)8 => 270,
                _ => 0
            };
            if (angle != 0) source = new TransformedBitmap(frame, new RotateTransform(angle));
        }
        return Snapshot(source);
    }

    private static BitmapSource Snapshot(BitmapSource source, bool clipboardBitmap = false)
    {
        // 冻结 BitmapFrame 后仍可能访问创建线程上的解码器。复制像素以断开解码器、剪贴板和文件。
        int w = source.PixelWidth, h = source.PixelHeight;
        if (w <= 0 || h <= 0) throw new FileFormatException();
        double scale = Math.Min(8192.0 / Math.Max(w, h), Math.Sqrt(16000000.0 / w / h));
        if (scale < 1)
            source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        if (source.Format != PixelFormats.Bgra32)
            source = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        w = source.PixelWidth;
        h = source.PixelHeight;
        var pixels = new byte[checked(w * h * 4)];
        source.CopyPixels(pixels, w * 4, 0);
        // 某些 Windows 位图把第 4 字节当作保留位，整张图的 alpha 都是 0。
        PixelFormat format = clipboardBitmap && !HasVisiblePixel(pixels) ? PixelFormats.Bgr32 : PixelFormats.Bgra32;
        BitmapSource copy = BitmapSource.Create(w, h, 96, 96, format, null, pixels, w * 4);
        copy.Freeze();
        return copy;
    }

    private static bool HasVisiblePixel(byte[] pixels)
    {
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0) return true;
        return false;
    }
}
