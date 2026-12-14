using System;
using System.Collections.Generic;
using System.Windows;

namespace DraftWhiteboard.Ink;

/// <summary>只在停笔时拟合一笔。长度阈值用屏幕单位，拟合和输出都用世界坐标。</summary>
internal static class ShapeRecognizer
{
    private const int Samples = 120;

    public static Point[]? Fit(IReadOnlyList<Point> points, int count, double zoom)
    {
        if (count < 2) return null;
        Point start = points[0], end = points[count - 1];
        var bounds = new Rect(start, start);
        double length = 0;
        for (int i = 1; i < count; i++)
        {
            bounds.Union(points[i]);
            length += (points[i] - points[i - 1]).Length;
        }

        double span = Math.Max(bounds.Width, bounds.Height);
        if (span * zoom < 22 || length > 4.8 * span) return null;
        double gap = (end - start).Length;
        if (gap > 0.8 * span && length < 1.24 * gap)
        {
            for (int i = 1; i < count - 1; i++)
                if (Distance(points[i], start, end) > 0.055 * gap + 1 / zoom) return null;
            Vector half = Axis(end - start) * (gap / 2);
            Point center = start + (end - start) / 2;
            return new[] { center - half, center + half };
        }

        if (count < 4 || gap > 0.24 * span || Math.Min(bounds.Width, bounds.Height) * zoom < 12)
            return null;

        // 等弧长采样让判断不受运笔速度、书写方向和起笔位置影响。后面的拟合开销固定。
        double perimeter = length + gap;
        var loop = new Point[Samples];
        int sample = 0;
        double traveled = 0;
        for (int i = 1; i <= count; i++)
        {
            Point a = points[i - 1], b = points[i % count];
            double segment = (b - a).Length;
            if (segment == 0) continue;
            while (sample < Samples && perimeter * sample / Samples <= traveled + segment)
            {
                loop[sample] = a + (b - a) * ((perimeter * sample / Samples - traveled) / segment);
                sample++;
            }
            traveled += segment;
        }
        if (sample != Samples) return null;

        // 先找一对相距最远的点，再反复在偏离当前边最远处加一个角。
        int first = Farthest(loop, start), opposite = Farthest(loop, loop[first]);
        var corners = new List<int>(4) { Math.Min(first, opposite), Math.Max(first, opposite) };
        for (int n = 2; n <= 4; n++)
        {
            double max = 0, error = 0, polygonLength = 0, shortest = span;
            int split = -1;
            for (int j = 0; j < n; j++)
            {
                int from = corners[j], to = j + 1 < n ? corners[j + 1] : corners[0] + Samples;
                Point a = loop[from], b = loop[to % Samples];
                double edge = (b - a).Length;
                shortest = Math.Min(shortest, edge);
                polygonLength += edge;
                for (int i = from + 1; i < to; i++)
                {
                    double d = Distance(loop[i % Samples], a, b);
                    error += d * d;
                    if (d > max) { max = d; split = i % Samples; }
                }
            }

            if (n >= 3 && shortest > span * 0.14 && perimeter < polygonLength * 1.23
                && max < span * 0.085 && Math.Sqrt(error / Samples) < span * 0.036)
            {
                Point a = loop[corners[0]], b = loop[corners[1]], c = loop[corners[2]];
                if (n == 3) return Triangle(a, b, c, span);
                Point[]? rectangle = Rectangle(a, b, c, loop[corners[3]]);
                if (rectangle != null) return rectangle;
            }
            if (n == 4 || max < span * 0.09 || split < 0) break;
            corners.Add(split);
            corners.Sort();
        }
        return Ellipse(loop, perimeter);
    }

    private static int Farthest(Point[] loop, Point p)
    {
        int index = 0;
        for (int i = 1; i < loop.Length; i++)
            if ((loop[i] - p).LengthSquared > (loop[index] - p).LengthSquared) index = i;
        return index;
    }

    private static double Distance(Point p, Point a, Point b)
    {
        Vector edge = b - a;
        double t = edge.LengthSquared > 0 ? Math.Clamp((p - a) * edge / edge.LengthSquared, 0, 1) : 0;
        return (p - (a + edge * t)).Length;
    }

    // 只有接近水平、垂直或 45° 时才校正方向，保留有意画出的旋转。
    private static Vector Axis(Vector direction)
    {
        double angle = Math.Atan2(direction.Y, direction.X);
        double nearest = Math.Round(angle / (Math.PI / 4)) * (Math.PI / 4);
        if (Math.Abs(angle - nearest) < Math.PI / 36) angle = nearest;
        return new Vector(Math.Cos(angle), Math.Sin(angle));
    }

    private static Point[]? Triangle(Point a, Point b, Point c, double span)
    {
        if (Math.Abs(Vector.CrossProduct(b - a, c - a)) < 0.15 * span * span) return null;
        // 近似等边时以最接近水平或垂直的边为底，避免一条稍长的斜边带歪底边。
        double ab = (b - a).Length, bc = (c - b).Length, ca = (a - c).Length;
        if (Math.Min(ab, Math.Min(bc, ca)) >= 0.84 * Math.Max(ab, Math.Max(bc, ca)))
        {
            static double Tilt(Vector edge) => Math.Min(Math.Abs(edge.X), Math.Abs(edge.Y)) / edge.Length;
            if (Tilt(c - b) < Tilt(b - a)) (a, b, c) = (b, c, a);
            if (Tilt(a - c) < Tilt(b - a)) (a, b, c) = (c, a, b);
            Point center = a + ((b - a) + (c - a)) / 3;
            Vector half = Axis(b - a) * ((ab + bc + ca) / 6);
            Vector up = new Vector(-half.Y, half.X) * (Math.Sign(Vector.CrossProduct(b - a, c - a)) / Math.Sqrt(3));
            return Polygon(center - up - half, center - up + half, center + up * 2);
        }
        // 一般三角形保留原比例，以最长边为底，校正近似等腰或直角的顶点。
        if ((c - b).Length > (b - a).Length) (a, b, c) = (b, c, a);
        if ((a - c).Length > (b - a).Length) (a, b, c) = (c, a, b);
        double width = (b - a).Length;
        Point middle = a + (b - a) / 2;
        Vector u = Axis(b - a), v = new Vector(-u.Y, u.X);
        double x = (c - middle) * u, y = (c - middle) * v;
        if (Math.Abs(x) < width * 0.07) x = 0;
        if (Math.Abs((c - middle).Length - width / 2) < width * 0.035)
            y = Math.CopySign(Math.Sqrt(Math.Max(0, width * width / 4 - x * x)), y);
        return Polygon(middle - u * (width / 2), middle + u * (width / 2), middle + u * x + v * y);
    }

    private static Point[]? Rectangle(Point a, Point b, Point c, Point d)
    {
        Vector across = ((b - a) + (c - d)) / 2, down = ((d - a) + (c - b)) / 2;
        double w = across.Length, h = down.Length;
        if (w < 1e-6 || h < 1e-6 || Math.Abs(across * down) > 0.35 * w * h
            || ((c - b) - (d - a)).Length > 0.5 * Math.Min(w, h)) return null;

        Point center = a + ((b - a) + (c - a) + (d - a)) / 4;
        double sign = Math.Sign(Vector.CrossProduct(across, down));
        Vector u = Axis(across + new Vector(down.Y, -down.X) * sign);
        Vector v = new Vector(-u.Y, u.X) * sign;
        if (Math.Min(w, h) >= 0.82 * Math.Max(w, h)) w = h = (w + h) / 2;
        u *= w / 2;
        v *= h / 2;
        return Polygon(center - u - v, center + u - v, center + u + v, center - u + v);
    }

    private static Point[] Polygon(params Point[] vertices)
    {
        // 角点重复一次可让中点贝塞尔精确经过顶点。边上的采样也供套索命中测试使用。
        var result = new Point[vertices.Length * 9 + 1];
        int i = 0;
        for (int j = 0; j < vertices.Length; j++)
        {
            Point p = vertices[j], next = vertices[(j + 1) % vertices.Length];
            result[i++] = p;
            for (int k = 0; k < 8; k++) result[i++] = p + (next - p) * (k / 8.0);
        }
        result[i] = vertices[0];
        return result;
    }

    private static Point[]? Ellipse(Point[] loop, double perimeter)
    {
        // 主轴来自协方差矩阵；在主轴坐标系下检查归一化半径和周长，排除涂鸦和多圈。
        Vector sum = default;
        foreach (Point p in loop) sum += p - loop[0];
        Point mean = loop[0] + sum / Samples;
        double xx = 0, yy = 0, xy = 0;
        foreach (Point p in loop)
        {
            Vector r = p - mean;
            xx += r.X * r.X;
            yy += r.Y * r.Y;
            xy += r.X * r.Y;
        }
        double angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
        Vector u = new Vector(Math.Cos(angle), Math.Sin(angle)), v = new Vector(-u.Y, u.X);
        Rect bounds = Rect.Empty;
        foreach (Point p in loop) bounds.Union(new Point((p - mean) * u, (p - mean) * v));
        double a = bounds.Width / 2, b = bounds.Height / 2;
        if (Math.Min(a, b) < Math.Max(a, b) * 0.2) return null;
        double expected = Math.PI * (3 * (a + b) - Math.Sqrt((3 * a + b) * (a + 3 * b)));
        if (perimeter < 0.88 * expected || perimeter > 1.22 * expected) return null;
        Point center = mean + u * (bounds.X + a) + v * (bounds.Y + b);
        double error = 0;
        foreach (Point p in loop)
        {
            double x = (p - center) * u / a, y = (p - center) * v / b;
            double d = Math.Sqrt(x * x + y * y) - 1;
            if (Math.Abs(d) > 0.22) return null;
            error += d * d;
        }
        if (error > Samples * 0.09 * 0.09) return null;

        if (Math.Min(a, b) > Math.Max(a, b) * 0.83) a = b = (a + b) / 2;
        u = Axis(u);
        v = new Vector(-u.Y, u.X);
        int n = Math.Clamp((int)Math.Ceiling(8 * Math.Sqrt(Math.Max(a, b))), 64, 512);
        var result = new Point[n + 1];
        for (int i = 0; i < n; i++)
        {
            double t = Math.Tau * i / n;
            result[i] = center + u * (a * Math.Cos(t)) + v * (b * Math.Sin(t));
        }
        result[n] = result[0];
        return result;
    }
}
