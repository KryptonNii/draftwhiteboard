using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace DraftWhiteboard.Ink;

public static class InkMath
{
    /// <summary>相邻采样点的最小屏幕间距（DIP）。过滤数字化仪抖动，湿墨迹与干墨迹共用。</summary>
    public const double MinPointDistance = 0.8;

    /// <summary>压感低通系数：每个原始数据包向新压力值靠近的比例。</summary>
    public const float PressureSmoothing = 0.35f;

    /// <summary>
    /// 压感 → 半笔宽。轻触约为名义宽度的 0.35 倍，重压约 1.4 倍，
    /// 起笔/收笔时压力自然爬升/回落，形成笔锋。
    /// </summary>
    public static double HalfWidth(double size, double pressure)
    {
        if (pressure < 0) pressure = 0;
        else if (pressure > 1) pressure = 1;
        return 0.5 * size * (0.35 + 1.05 * Math.Pow(pressure, 0.9));
    }
}

/// <summary>
/// 输入点过滤器：丢弃过密的点，并对压感做指数平滑。
/// 实时线程（湿墨迹）与 UI 线程（干墨迹）各持有一个实例，
/// 吃进完全相同的数据包序列，因此两边得到完全相同的曲线，抬笔时不会"跳变"。
/// </summary>
public struct StrokeFilter
{
    private readonly double _minDistSq;
    private double _lastX, _lastY;
    private float _pressure;
    private bool _started;

    public StrokeFilter(double minDistance)
    {
        _minDistSq = minDistance * minDistance;
        _lastX = _lastY = 0;
        _pressure = 0;
        _started = false;
    }

    /// <returns>true 表示该点应加入笔画；pressure 始终返回平滑后的当前压力。</returns>
    public bool Accept(double x, double y, float rawPressure, out float pressure)
    {
        if (!_started)
        {
            _started = true;
            _lastX = x;
            _lastY = y;
            _pressure = rawPressure;
            pressure = _pressure;
            return true;
        }

        _pressure += InkMath.PressureSmoothing * (rawPressure - _pressure);
        pressure = _pressure;

        double dx = x - _lastX, dy = y - _lastY;
        if (dx * dx + dy * dy < _minDistSq) return false;

        _lastX = x;
        _lastY = y;
        return true;
    }
}

/// <summary>
/// 把"中心线 + 逐点半宽"变成可填充的轮廓多边形。
///
/// 中心线：中点二次贝塞尔（均匀二次 B 样条）——相邻两点的中点作为曲线端点，
/// 原始采样点作为控制点。曲线处处切线连续，且天然支持增量绘制（新来一个点
/// 只新增一段，不改动已画部分），所以湿墨迹和最终笔画可以用同一套算法。
///
/// 轮廓：沿法线向两侧偏移得到左右边，首尾加半圆笔帽，整体是一个多边形；
/// 在急转弯处额外补一个同绕向的圆片，消除偏移曲线自交造成的缺口。
/// 所有图元绕向一致，配合 Nonzero 填充规则即为它们的并集。
///
/// 非线程安全：每个线程使用自己的实例。
/// </summary>
public sealed class StrokeTessellator
{
    private readonly double _tol;
    private double[] _x = new double[256];
    private double[] _y = new double[256];
    private double[] _w = new double[256];
    private double[] _tx = new double[256];
    private double[] _ty = new double[256];
    private int _n;
    private readonly List<Point> _poly = new List<Point>(1024);

    /// <param name="tolerance">曲线展平允许的最大偏差（与几何坐标同单位）。</param>
    public StrokeTessellator(double tolerance)
    {
        _tol = tolerance;
    }

    public void Reset() => _n = 0;

    public void Add(double x, double y, double w)
    {
        if (_n > 0)
        {
            double dx = x - _x[_n - 1], dy = y - _y[_n - 1];
            if (dx * dx + dy * dy < 1e-6)
            {
                if (w > _w[_n - 1]) _w[_n - 1] = w;
                return;
            }
        }

        if (_n == _x.Length)
        {
            int cap = _n * 2;
            Array.Resize(ref _x, cap);
            Array.Resize(ref _y, cap);
            Array.Resize(ref _w, cap);
        }

        _x[_n] = x;
        _y[_n] = y;
        _w[_n] = w;
        _n++;
    }

    /// <summary>追加一段二次贝塞尔 a→b（控制点 c）。起点 a 应已加入。宽度同样按贝塞尔混合。</summary>
    public void AddQuad(double ax, double ay, double aw,
                        double cx, double cy, double cw,
                        double bx, double by, double bw)
    {
        double ddx = ax - 2 * cx + bx, ddy = ay - 2 * cy + by;
        double deviation = 0.25 * Math.Sqrt(ddx * ddx + ddy * ddy);
        int steps = (int)Math.Ceiling(Math.Sqrt(deviation / _tol));
        if (steps < 1) steps = 1;
        else if (steps > 32) steps = 32;

        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps, u = 1 - t;
            double k0 = u * u, k1 = 2 * u * t, k2 = t * t;
            Add(k0 * ax + k1 * cx + k2 * bx,
                k0 * ay + k1 * cy + k2 * by,
                k0 * aw + k1 * cw + k2 * bw);
        }
    }

    /// <summary>把当前累积的采样输出为一个闭合轮廓（外加急弯处的圆片）。</summary>
    public void Emit(StreamGeometryContext ctx) => EmitCore(ctx, null);

    /// <summary>同上，但把多边形交给软件光栅器。</summary>
    public void Emit(IPolygonSink sink) => EmitCore(null, sink);

    private void Flush(StreamGeometryContext? ctx, IPolygonSink? sink)
    {
        if (ctx != null)
        {
            ctx.BeginFigure(_poly[0], true, true);
            ctx.PolyLineTo(_poly, false, false);
        }
        else
        {
            sink!.AddPolygon(_poly);
        }
    }

    private void EmitCore(StreamGeometryContext? ctx, IPolygonSink? sink)
    {
        int n = _n;
        if (n == 0) return;
        if (n == 1)
        {
            EmitDisk(ctx, sink, _x[0], _y[0], _w[0]);
            return;
        }

        if (_tx.Length < n)
        {
            _tx = new double[_x.Length];
            _ty = new double[_x.Length];
        }

        // 每个采样点的单位切线（中心差分，端点单侧差分）
        for (int k = 0; k < n; k++)
        {
            int a = k > 0 ? k - 1 : 0;
            int b = k < n - 1 ? k + 1 : n - 1;
            double tx = _x[b] - _x[a], ty = _y[b] - _y[a];
            double len = Math.Sqrt(tx * tx + ty * ty);
            if (len < 1e-9)
            {
                // 原地折返：退回到前向差分
                tx = _x[b] - _x[k];
                ty = _y[b] - _y[k];
                len = Math.Sqrt(tx * tx + ty * ty);
                if (len < 1e-9) { tx = 1; ty = 0; len = 1; }
            }
            _tx[k] = tx / len;
            _ty[k] = ty / len;
        }

        List<Point> poly = _poly;
        poly.Clear();

        // 左边（法线 n = (-ty, tx)）顺着走
        for (int k = 0; k < n; k++)
            poly.Add(new Point(_x[k] - _ty[k] * _w[k], _y[k] + _tx[k] * _w[k]));

        // 末端半圆笔帽：+n → +t → -n
        {
            int e = n - 1;
            double w = _w[e], tx = _tx[e], ty = _ty[e], nx = -ty, ny = tx;
            int m = CapSegments(w);
            for (int j = 1; j < m; j++)
            {
                double th = Math.PI * j / m, c = Math.Cos(th), s = Math.Sin(th);
                poly.Add(new Point(_x[e] + w * (c * nx + s * tx), _y[e] + w * (c * ny + s * ty)));
            }
        }

        // 右边倒着走
        for (int k = n - 1; k >= 0; k--)
            poly.Add(new Point(_x[k] + _ty[k] * _w[k], _y[k] - _tx[k] * _w[k]));

        // 起始半圆笔帽：-n → -t → +n
        {
            double w = _w[0], tx = _tx[0], ty = _ty[0], nx = -ty, ny = tx;
            int m = CapSegments(w);
            for (int j = 1; j < m; j++)
            {
                double th = Math.PI * j / m, c = Math.Cos(th), s = Math.Sin(th);
                poly.Add(new Point(_x[0] - w * (c * nx + s * tx), _y[0] - w * (c * ny + s * ty)));
            }
        }

        Flush(ctx, sink);

        // 急转弯：外侧会被切角、内侧偏移线会自交（半径小于笔宽时会出现空洞），补圆片盖住。
        for (int k = 1; k < n - 1; k++)
        {
            double ax = _x[k] - _x[k - 1], ay = _y[k] - _y[k - 1];
            double bx = _x[k + 1] - _x[k], by = _y[k + 1] - _y[k];
            double cross = ax * by - ay * bx, dot = ax * bx + ay * by;
            double angle = Math.Atan2(Math.Abs(cross), dot);
            if (angle < 0.12) continue;

            double la = Math.Sqrt(ax * ax + ay * ay), lb = Math.Sqrt(bx * bx + by * by);
            double shortest = la < lb ? la : lb;
            if (angle > 0.4 || angle * _w[k] > 0.8 * shortest)
                EmitDisk(ctx, sink, _x[k], _y[k], _w[k]);
        }
    }

    /// <summary>
    /// 载入一条笔画的采样：坐标先减去 (originX, originY) 再乘 scale，笔宽同样乘 scale。
    /// 之后调用 Emit 输出轮廓。
    /// </summary>
    public void Load(Point[] pts, float[] pressures, double size, double originX, double originY, double scale)
    {
        Reset();
        int n = pts.Length;

        double x0 = (pts[0].X - originX) * scale, y0 = (pts[0].Y - originY) * scale;
        double w0 = InkMath.HalfWidth(size, pressures[0]) * scale;
        Add(x0, y0, w0);
        if (n < 2) return;

        double x1 = (pts[1].X - originX) * scale, y1 = (pts[1].Y - originY) * scale;
        double w1 = InkMath.HalfWidth(size, pressures[1]) * scale;

        // 起笔：P0 → 第一个中点（直线）
        double mx = (x0 + x1) * 0.5, my = (y0 + y1) * 0.5, mw = (w0 + w1) * 0.5;
        Add(mx, my, mw);

        // 中段：中点 → 中点，原始点作控制点
        for (int i = 1; i < n - 1; i++)
        {
            double cx = x1, cy = y1, cw = w1;
            x1 = (pts[i + 1].X - originX) * scale;
            y1 = (pts[i + 1].Y - originY) * scale;
            w1 = InkMath.HalfWidth(size, pressures[i + 1]) * scale;
            double nmx = (cx + x1) * 0.5, nmy = (cy + y1) * 0.5, nmw = (cw + w1) * 0.5;
            AddQuad(mx, my, mw, cx, cy, cw, nmx, nmy, nmw);
            mx = nmx; my = nmy; mw = nmw;
        }

        // 收笔：最后一个中点 → 最后一个点
        Add(x1, y1, w1);
    }

    /// <summary>
    /// 由完整点列生成最终笔画几何（已冻结，可跨线程）。
    /// 坐标会减去 (originX, originY)，得到所在图块的局部坐标——
    /// 这样即便画布平移到很远的位置，渲染管线里的浮点数也始终很小、很精确。
    /// </summary>
    public Geometry Build(Point[] pts, float[] pressures, double size, double originX, double originY)
    {
        Load(pts, pressures, size, originX, originY, 1.0);

        var g = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (StreamGeometryContext ctx = g.Open())
            Emit(ctx);
        g.Freeze();
        return g;
    }

    private int CapSegments(double radius)
    {
        if (radius <= _tol) return 3;
        int m = (int)Math.Ceiling(Math.PI / (2 * Math.Acos(1 - _tol / radius)));
        return m < 4 ? 4 : (m > 40 ? 40 : m);
    }

    private void EmitDisk(StreamGeometryContext? ctx, IPolygonSink? sink, double cx, double cy, double r)
    {
        int segs = 2 * CapSegments(r);
        List<Point> poly = _poly;
        poly.Clear();
        // 与轮廓相同的绕向（屏幕上逆时针），否则 Nonzero 规则下重叠处会互相抵消成洞。
        for (int j = 0; j < segs; j++)
        {
            double th = 2 * Math.PI * j / segs;
            poly.Add(new Point(cx + r * Math.Cos(th), cy - r * Math.Sin(th)));
        }
        Flush(ctx, sink);
    }
}

/// <summary>接收轮廓多边形的一方（软件光栅器）。传入的列表会被复用，不能保存引用。</summary>
public interface IPolygonSink
{
    void AddPolygon(List<Point> poly);
}
