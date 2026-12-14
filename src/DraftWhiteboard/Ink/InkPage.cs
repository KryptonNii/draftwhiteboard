using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DraftWhiteboard.Ink;

/// <summary>
/// 空间索引里的一个图块：一组位置相近的笔画。
/// 图块是视口剔除、位图缓存、擦除查询的共同单位。
/// 只有落在视口附近的图块才会"实体化"（生成 Visual 和几何）。
/// </summary>
public sealed class TileNode
{
    public readonly int Level;
    public readonly long Key;
    public readonly double OriginX, OriginY;

    /// <summary>按 Z 升序排列。</summary>
    public readonly List<InkStroke> Strokes = new List<InkStroke>();

    /// <summary>图块内所有笔画包围盒的并集（世界坐标）。</summary>
    public Rect ContentBounds = Rect.Empty;

    public long MaxZ;

    // 仅当图块已实体化时非空（UI 线程）。
    internal ContainerVisual? Visual;

    // 位图模式：Visual 的第一个子节点是位图层 Image，其后是 Overlay 条"刚写下、还没烘进位图"的矢量笔画。
    internal DrawingVisual? Image;
    internal double BitmapScale;     // 当前位图的倍率（设备像素/世界单位）；0 = 还没有位图
    internal int Overlay;
    internal bool Rastering;         // 有后台光栅化任务在跑
    internal bool NeedsRefresh;      // 非追加编辑后需替换旧位图
    internal bool NoRaster;          // 光栅化失败过：这个图块以后只走矢量
    internal int Epoch;              // "非追加"编辑的次数，用来作废过期的后台结果

    // 矢量模式（放大到位图会过大时）：每条笔画一个 DrawingVisual。
    internal bool Vector;

    public TileNode(int level, long key, double originX, double originY)
    {
        Level = level;
        Key = key;
        OriginX = originX;
        OriginY = originY;
    }
}

/// <summary>图片的位置和大小用世界坐标表示。移动、缩放和撤销都共享同一份冻结的原图。</summary>
internal sealed record PageImage(Guid Id, BitmapSource Bitmap, Rect Bounds);

/// <summary>一次可撤销的编辑：一批笔画，或图片层中一个位置的变化。</summary>
public sealed class EditOp
{
    public readonly InkStroke[] Added;
    public readonly InkStroke[] Removed;
    internal readonly int ImageIndex = -1;
    internal readonly PageImage? Before, After;

    public EditOp(InkStroke[] added, InkStroke[] removed)
    {
        Added = added;
        Removed = removed;
    }

    internal EditOp(int index, PageImage? before, PageImage? after)
        : this(Array.Empty<InkStroke>(), Array.Empty<InkStroke>())
    {
        ImageIndex = index;
        Before = before;
        After = after;
    }
}

/// <summary>
/// 一页无限画布：笔画数据 + 独立的视口状态 + 独立的撤销/重做栈。
///
/// 没有"画布尺寸"这个概念——笔画存放在以网格坐标为键的稀疏字典里，
/// 写到哪里，哪里才出现图块，所以四个方向都可以无限延伸。
///
/// 索引是多级网格：第 L 级的格子边长为 512·2^L。笔画放进"能装下它"的最小一级、
/// 中心点所在的格子里，因此任何笔画伸出自己格子的距离都不超过半个格子，
/// 矩形查询只需要把范围向外扩半格。
/// </summary>
public sealed class InkPage
{
    public const double TileSize = 512;
    public const int MaxLevel = 8;
    private const int MaxUndo = 400;

    public readonly string Id;

    // 视口：屏幕左上角对应的世界坐标 + 缩放倍率。每页独立保存。
    public double ViewX, ViewY, Zoom = 1.0;

    public int StrokeCount { get; private set; }
    public long NextZ = 1;

    // 图片按从下到上的次序排列，独立保存，写字不触发图片写盘。
    internal readonly List<PageImage> Images = new();
    internal readonly HashSet<Guid> RemovedImages = new();
    internal bool ImagesDirty;

    /// <summary>有尚未写盘的笔迹改动。</summary>
    public bool Dirty;

    /// <summary>笔迹是否已从磁盘载入到索引中。</summary>
    public bool Loaded;

    /// <summary>后台读取笔迹和图片的任务（载入完成后置空）。</summary>
    internal Task<(InkStroke[] Strokes, PageImage[] Images)>? LoadTask;

    private readonly Dictionary<long, TileNode>[] _levels;
    private readonly List<EditOp> _undo = new List<EditOp>();
    private readonly List<EditOp> _redo = new List<EditOp>();

    public InkPage(string id)
    {
        Id = id;
        _levels = new Dictionary<long, TileNode>[MaxLevel + 1];
        for (int i = 0; i <= MaxLevel; i++) _levels[i] = new Dictionary<long, TileNode>();
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>把笔画放进索引。index 返回它在图块内（按 Z 排序）的位置。</summary>
    public TileNode Add(InkStroke s, out int index)
    {
        double maxDim = Math.Max(s.Bounds.Width, s.Bounds.Height);
        int level = 0;
        double size = TileSize;
        while (maxDim > size && level < MaxLevel)
        {
            size *= 2;
            level++;
        }

        double cx = s.Bounds.X + s.Bounds.Width * 0.5;
        double cy = s.Bounds.Y + s.Bounds.Height * 0.5;
        int tx = (int)Math.Floor(cx / size);
        int ty = (int)Math.Floor(cy / size);
        long key = MakeKey(tx, ty);

        Dictionary<long, TileNode> dict = _levels[level];
        if (!dict.TryGetValue(key, out TileNode? node))
        {
            node = new TileNode(level, key, tx * size, ty * size);
            dict.Add(key, node);
        }

        List<InkStroke> list = node.Strokes;
        index = list.Count;
        if (index > 0 && list[^1].Z > s.Z)
        {
            int lo = 0;
            while (lo < index)
            {
                int mid = lo + (index - lo) / 2;
                if (list[mid].Z <= s.Z) lo = mid + 1;
                else index = mid;
            }
        }
        list.Insert(index, s);

        s.Owner = node;
        node.ContentBounds.Union(s.Bounds);
        if (s.Z > node.MaxZ) node.MaxZ = s.Z;
        StrokeCount++;
        return node;
    }

    public void Remove(InkStroke s)
    {
        TileNode? node = s.Owner;
        if (node == null) return;
        if (!node.Strokes.Remove(s)) return;

        s.Owner = null;
        StrokeCount--;

        // 删除内部笔画不影响包围盒。
        Rect box = node.ContentBounds;
        if (node.Strokes.Count > 0 && s.Bounds.Left > box.Left && s.Bounds.Right < box.Right
            && s.Bounds.Top > box.Top && s.Bounds.Bottom < box.Bottom)
        {
            node.MaxZ = node.Strokes[^1].Z;
            return;
        }
        UpdateBounds(node);
    }

    /// <summary>套索移动、大面积擦除时，每个受影响的图块只压缩列表、重算包围盒一次。</summary>
    internal void RemoveMany(IReadOnlyList<InkStroke> strokes, HashSet<TileNode> affected)
    {
        foreach (InkStroke s in strokes)
        {
            if (s.Owner == null) continue;
            affected.Add(s.Owner);
            s.Owner = null;
        }
        foreach (TileNode node in affected)
        {
            StrokeCount -= node.Strokes.RemoveAll(static s => s.Owner == null);
            UpdateBounds(node);
        }
    }

    private void UpdateBounds(TileNode node)
    {
        if (node.Strokes.Count == 0)
        {
            _levels[node.Level].Remove(node.Key);
            node.ContentBounds = Rect.Empty;
            node.MaxZ = 0;
            return;
        }

        Rect bounds = Rect.Empty;
        foreach (InkStroke other in node.Strokes)
            bounds.Union(other.Bounds);
        node.ContentBounds = bounds;
        node.MaxZ = node.Strokes[^1].Z;
    }

    /// <summary>找出内容与给定世界矩形相交的所有图块（追加到 result）。</summary>
    public void Query(Rect rect, List<TileNode> result)
    {
        for (int level = 0; level <= MaxLevel; level++)
        {
            Dictionary<long, TileNode> dict = _levels[level];
            if (dict.Count == 0) continue;

            if (level < MaxLevel)
            {
                double size = TileSize * (1 << level);
                double half = size * 0.5;
                long x0 = (long)Math.Floor((rect.Left - half) / size);
                long x1 = (long)Math.Floor((rect.Right + half) / size);
                long y0 = (long)Math.Floor((rect.Top - half) / size);
                long y1 = (long)Math.Floor((rect.Bottom + half) / size);
                long cells = (x1 - x0 + 1) * (y1 - y0 + 1);

                // 查询范围覆盖的格子比现有图块还少时，按格子坐标直接查字典。
                if (cells <= dict.Count)
                {
                    for (long ty = y0; ty <= y1; ty++)
                    {
                        for (long tx = x0; tx <= x1; tx++)
                        {
                            if (dict.TryGetValue(MakeKey((int)tx, (int)ty), out TileNode? n)
                                && n.ContentBounds.IntersectsWith(rect))
                            {
                                result.Add(n);
                            }
                        }
                    }
                    continue;
                }
            }

            // 否则（缩得很小、或最高一级里可能有超大笔画）直接遍历这一级。
            foreach (TileNode n in dict.Values)
            {
                if (n.ContentBounds.IntersectsWith(rect)) result.Add(n);
            }
        }
    }

    /// <summary>复制笔画引用，可把排序留给后台保存线程。</summary>
    public InkStroke[] Snapshot(bool sort = true)
    {
        var all = new InkStroke[StrokeCount];
        int i = 0;
        foreach (Dictionary<long, TileNode> dict in _levels)
        {
            foreach (TileNode node in dict.Values)
            {
                foreach (InkStroke s in node.Strokes) all[i++] = s;
            }
        }
        if (sort) SortByZ(all);
        return all;
    }

    internal static void SortByZ(InkStroke[] strokes) =>
        Array.Sort(strokes, static (a, b) => a.Z.CompareTo(b.Z));

    public void PushEdit(EditOp op)
    {
        _undo.Add(op);
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
    }

    public EditOp? PopUndo()
    {
        if (_undo.Count == 0) return null;
        EditOp op = _undo[_undo.Count - 1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(op);
        return op;
    }

    public EditOp? PopRedo()
    {
        if (_redo.Count == 0) return null;
        EditOp op = _redo[_redo.Count - 1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(op);
        return op;
    }

    private static long MakeKey(int tx, int ty) => ((long)tx << 32) | (uint)ty;
}
