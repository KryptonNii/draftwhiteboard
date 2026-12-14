using System;
using System.Buffers;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DraftWhiteboard.Ink;

/// <summary>一个图块光栅化的结果：冻结的位图 + 它覆盖的世界矩形。</summary>
public sealed class TileBitmap
{
    public readonly BitmapSource Bitmap;
    public readonly double X, Y, Width, Height;   // 世界坐标
    public readonly double Scale;                 // 设备像素 / 世界单位

    public TileBitmap(BitmapSource bitmap, double x, double y, double width, double height, double scale)
    {
        Bitmap = bitmap;
        X = x;
        Y = y;
        Width = width;
        Height = height;
        Scale = scale;
    }
}

/// <summary>
/// 纯 CPU 的笔画光栅器：把一个图块里的全部笔画画成一张预乘 BGRA 位图。
///
/// 为什么不用 WPF 自己画：WPF 在渲染线程上对每条笔画做三角剖分（每条约 0.1ms），
/// 而且 BitmapCache 只在图块真正露出视口时才光栅化，于是每滑过一行图块就卡一下。
/// 这里的光栅器可以在任意线程池线程上跑（每条笔画约 10µs），图块在滑进视口之前
/// 就已经是一张现成的贴图，UI/渲染线程只负责平移贴图。
///
/// 算法：带符号面积累加（与字体光栅器相同）——每条边把它右侧像素的覆盖率变化量
/// 写进累加缓冲，逐行求前缀和即得到解析精度的抗锯齿覆盖率；|和| 截断到 1，
/// 对绕向一致的多边形等价于 Nonzero 填充规则。
///
/// 位图的像素网格对齐到"世界坐标 × scale 的整数"，画布静止时视口也对齐到设备像素，
/// 所以贴图与屏幕像素 1:1，和矢量渲染一样锐利。
///
/// 每个线程一个实例（<see cref="Current"/>）。
/// </summary>
public sealed class TileRasterizer : IPolygonSink
{
    [ThreadStatic] private static TileRasterizer? t_current;
    public static TileRasterizer Current => t_current ??= new TileRasterizer();

    private readonly StrokeTessellator _tess = new StrokeTessellator(0.08);   // 容差单位：像素
    // 常见的小笔画复用固定缓冲；大图形临时租用，避免每个线程常驻几十 MB 的峰值内存。
    private readonly float[] _small = new float[16384];
    private float[] _acc = Array.Empty<float>();
    private int _stride, _rows;       // 当前笔画窗口（累加缓冲的行宽含 2 个保护列）
    private double _offX, _offY;      // 窗口左上角在位图里的像素坐标

    /// <summary>
    /// 把 strokes[0..count) 画成位图。bounds 是这些笔画的世界包围盒（已含笔宽）。
    /// 返回 null 表示范围为空或位图过大。
    /// </summary>
    public TileBitmap? Render(IReadOnlyList<InkStroke> strokes, int count, Rect bounds, double scale, int maxPixels)
    {
        if (count <= 0 || bounds.IsEmpty) return null;

        long px0 = (long)Math.Floor(bounds.Left * scale) - 2;
        long py0 = (long)Math.Floor(bounds.Top * scale) - 2;
        long px1 = (long)Math.Ceiling(bounds.Right * scale) + 2;
        long py1 = (long)Math.Ceiling(bounds.Bottom * scale) + 2;
        long lw = px1 - px0, lh = py1 - py0;
        if (lw <= 0 || lh <= 0 || lw > maxPixels + 8 || lh > maxPixels + 8) return null;

        int w = (int)lw, h = (int)lh;
        int stride = w * 4;
        int bytes = stride * h;
        double originX = px0 / scale, originY = py0 / scale;

        byte[] pixels = ArrayPool<byte>.Shared.Rent(bytes);
        _acc = _small;
        try
        {
            Array.Clear(pixels, 0, bytes);

            for (int i = 0; i < count; i++)
            {
                InkStroke s = strokes[i];

                // 这条笔画在位图里的像素窗口
                int x0 = (int)Math.Floor((s.Bounds.Left - originX) * scale) - 1;
                int y0 = (int)Math.Floor((s.Bounds.Top - originY) * scale) - 1;
                int x1 = (int)Math.Ceiling((s.Bounds.Right - originX) * scale) + 1;
                int y1 = (int)Math.Ceiling((s.Bounds.Bottom - originY) * scale) + 1;
                if (x0 < 0) x0 = 0;
                if (y0 < 0) y0 = 0;
                if (x1 > w) x1 = w;
                if (y1 > h) y1 = h;
                int ww = x1 - x0, wh = y1 - y0;
                if (ww <= 0 || wh <= 0) continue;

                _stride = ww + 2;
                _rows = wh;
                _offX = x0;
                _offY = y0;
                int need = _stride * wh;
                if (_acc.Length < need)
                {
                    float[] larger = ArrayPool<float>.Shared.Rent(need);
                    if (_acc != _small) ArrayPool<float>.Shared.Return(_acc);
                    _acc = larger;
                }
                Array.Clear(_acc, 0, need);

                _tess.Load(s.Points, s.Pressures, s.Size, originX, originY, scale);
                _tess.Emit(this);

                Blend(pixels, stride, x0, y0, ww, wh, s.Color);
            }

            BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
            bmp.Freeze();
            return new TileBitmap(bmp, originX, originY, w / scale, h / scale, scale);
        }
        finally
        {
            if (_acc != _small) ArrayPool<float>.Shared.Return(_acc);
            _acc = _small;
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    /// <summary>把累加缓冲里的覆盖率按笔画颜色合成（src-over，预乘）到位图上。</summary>
    private void Blend(byte[] pixels, int stride, int x0, int y0, int ww, int wh, Color c)
    {
        float[] acc = _acc;
        int rowStride = _stride;
        float alpha = c.A * (256f / 255f);
        int cb = c.B, cg = c.G, cr = c.R;

        for (int y = 0; y < wh; y++)
        {
            int ai = y * rowStride;
            int pi = (y0 + y) * stride + x0 * 4;
            float sum = 0;
            for (int x = 0; x < ww; x++, pi += 4)
            {
                sum += acc[ai + x];
                float cov = sum < 0 ? -sum : sum;
                if (cov < 0.004f) continue;
                if (cov > 1f) cov = 1f;

                int a = (int)(cov * alpha + 0.5f);      // 0..256
                if (a >= 256)
                {
                    pixels[pi] = (byte)cb;
                    pixels[pi + 1] = (byte)cg;
                    pixels[pi + 2] = (byte)cr;
                    pixels[pi + 3] = 255;
                }
                else
                {
                    int ia = 256 - a;
                    pixels[pi] = (byte)((cb * a + pixels[pi] * ia) >> 8);
                    pixels[pi + 1] = (byte)((cg * a + pixels[pi + 1] * ia) >> 8);
                    pixels[pi + 2] = (byte)((cr * a + pixels[pi + 2] * ia) >> 8);
                    pixels[pi + 3] = (byte)((255 * a + pixels[pi + 3] * ia) >> 8);
                }
            }
        }
    }

    /// <summary>接收一个闭合多边形（位图像素坐标），把它的每条边累加进覆盖率缓冲。</summary>
    public void AddPolygon(List<Point> poly)
    {
        int n = poly.Count;
        if (n < 3) return;
        Point prev = poly[n - 1];
        for (int i = 0; i < n; i++)
        {
            Point cur = poly[i];
            AddEdge(prev.X - _offX, prev.Y - _offY, cur.X - _offX, cur.Y - _offY);
            prev = cur;
        }
    }

    private void AddEdge(double ax, double ay, double bx, double by)
    {
        if (ay == by) return;

        float dir = 1f;
        if (ay > by)
        {
            dir = -1f;
            double t = ax; ax = bx; bx = t;
            t = ay; ay = by; by = t;
        }

        // 笔画窗口已经包住整条笔画，这里只做保险性的夹取，保证下标不越界。
        double maxX = _stride - 2;
        if (ax < 0) ax = 0; else if (ax > maxX) ax = maxX;
        if (bx < 0) bx = 0; else if (bx > maxX) bx = maxX;

        double dxdy = (bx - ax) / (by - ay);
        double x = ax;
        int yStart = 0;
        if (ay < 0)
        {
            x -= ay * dxdy;
            if (x < 0) x = 0; else if (x > maxX) x = maxX;
        }
        else
        {
            yStart = (int)ay;
        }
        int yEnd = (int)Math.Ceiling(by);
        if (yEnd > _rows) yEnd = _rows;

        float[] acc = _acc;
        int stride = _stride;
        for (int y = yStart; y < yEnd; y++)
        {
            int line = y * stride;
            double top = y > ay ? y : ay;
            double bottom = y + 1 < by ? y + 1 : by;
            double dy = bottom - top;
            double xnext = x + dxdy * dy;
            if (xnext < 0) xnext = 0; else if (xnext > maxX) xnext = maxX;
            float d = (float)dy * dir;

            double xa = x < xnext ? x : xnext;
            double xb = x < xnext ? xnext : x;
            double xaFloor = Math.Floor(xa);
            int xi0 = (int)xaFloor;
            double xbCeil = Math.Ceiling(xb);
            int xi1 = (int)xbCeil;

            if (xi1 <= xi0 + 1)
            {
                float xmf = (float)(0.5 * (x + xnext) - xaFloor);
                acc[line + xi0] += d - d * xmf;
                acc[line + xi0 + 1] += d * xmf;
            }
            else
            {
                float s = (float)(1.0 / (xb - xa));
                float x0f = (float)(xa - xaFloor);
                float a0 = 0.5f * s * (1f - x0f) * (1f - x0f);
                float x1f = (float)(xb - xbCeil + 1.0);
                float am = 0.5f * s * x1f * x1f;
                acc[line + xi0] += d * a0;
                if (xi1 == xi0 + 2)
                {
                    acc[line + xi0 + 1] += d * (1f - a0 - am);
                }
                else
                {
                    float a1 = s * (1.5f - x0f);
                    acc[line + xi0 + 1] += d * (a1 - a0);
                    for (int xi = xi0 + 2; xi < xi1 - 1; xi++) acc[line + xi] += d * s;
                    float a2 = a1 + (xi1 - xi0 - 3) * s;
                    acc[line + xi1 - 1] += d * (1f - a2 - am);
                }
                acc[line + xi1] += d * am;
            }
            x = xnext;
        }
    }
}
