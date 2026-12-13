using System;
using System.Windows;
using System.Windows.Media;

namespace DraftWhiteboard.Ink;

/// <summary>
/// 一条已完成的笔画。创建后数据不可变（点、压感、颜色、粗细），
/// 因此可以安全地交给后台线程序列化。
/// </summary>
public sealed class InkStroke
{
    /// <summary>世界坐标（画布坐标）下的采样点，已经过最小间距过滤。</summary>
    public readonly Point[] Points;

    /// <summary>与 Points 一一对应的压感（0..1，已做低通平滑）。</summary>
    public readonly float[] Pressures;

    public readonly Color Color;

    /// <summary>名义笔宽（世界单位）。实际宽度 = Size × 压感曲线。</summary>
    public readonly double Size;

    /// <summary>包含笔宽在内的世界坐标包围盒。</summary>
    public readonly Rect Bounds;

    public readonly double MaxHalfWidth;

    /// <summary>页内绘制顺序（越大越靠上），也是撤销/重做后还原层级的依据。</summary>
    public long Z;

    // 以下两个字段只在 UI 线程使用。
    internal TileNode? Owner;
    internal DrawingVisual? Visual;

    /// <summary>
    /// 图块局部坐标下的轮廓几何（已冻结）。可能由后台线程预先算好，
    /// 图块被剔除时清空以回收内存。
    /// </summary>
    internal volatile Geometry? Geometry;

    public InkStroke(Point[] points, float[] pressures, Color color, double size)
    {
        if (points.Length == 0) throw new ArgumentException("stroke needs at least one point", nameof(points));
        if (points.Length != pressures.Length) throw new ArgumentException("points/pressures length mismatch");

        Points = points;
        Pressures = pressures;
        Color = color;
        Size = size;

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        float maxP = 0;
        for (int i = 0; i < points.Length; i++)
        {
            Point p = points[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
            if (pressures[i] > maxP) maxP = pressures[i];
        }

        MaxHalfWidth = InkMath.HalfWidth(size, maxP);
        double pad = MaxHalfWidth + 0.5;
        Bounds = new Rect(minX - pad, minY - pad, (maxX - minX) + 2 * pad, (maxY - minY) + 2 * pad);
    }
}
