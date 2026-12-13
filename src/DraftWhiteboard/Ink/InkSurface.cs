using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DraftWhiteboard.Ink;

public enum InkTool
{
    Pen,
    Eraser,
    Lasso
}

/// <summary>
/// 无限画布控件。负责：
///   · 输入分流：笔 → 书写/擦除；手指 → 平移/缩放；手掌 → 丢弃；鼠标 → 书写（备用）
///   · 视口变换与基于视口的图块实体化/剔除
///   · 笔画提交、整笔擦除、撤销/重做
/// 湿墨迹由 <see cref="WetInkRenderer"/> 在实时线程上绘制，这里只负责在抬笔的同一帧
/// 把最终笔画放进可视树。
/// </summary>
public sealed class InkSurface : FrameworkElement
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 8.0;

    private const double PrefetchMargin = 320;       // 视口外预实体化的边距（DIP）
    private const double KeepFactor = 2.5;           // 超出 PrefetchMargin×该系数才剔除（留滞回，来回滑不反复重建）
    private const double EraserRadius = 11;          // 橡皮半径（DIP）
    private const double MaxRasterScale = 2.5;       // 放大超过此倍率（含 DPI）时不再用位图，直接矢量渲染
    private const int MaxRasterPixels = 2800;        // 单个图块位图的边长上限（设备像素）
    private const int MaxOverlay = 64;               // 一个图块上最多攒多少条"未烘焙"的矢量笔画
    private const double WorldLimit = 4.0e7;         // ISF 坐标范围内的安全边界
    private const double PalmSize = 80;              // 触点宽/高超过此值视为手掌（DIP）
    private const int PenCooldownMs = 250;           // 笔离开后多久才重新接受触摸

    private enum Mode
    {
        None,
        Ink,
        Erase,
        Pan,
        Lasso,   // 正在画套索
        Move,    // 正在拖动选中的笔迹
        Idle     // 笔还贴着屏幕，但这次接触已经不再做任何事（擦到一半松开了橡皮键）
    }

    // ---- 可视树 -----------------------------------------------------------
    private readonly ContainerVisual _dryRoot = new ContainerVisual();
    private readonly DrawingVisual _ring = new DrawingVisual();
    private readonly WetInkRenderer _wet = new WetInkRenderer();

    // ---- 渲染状态 ---------------------------------------------------------
    private readonly StrokeTessellator _tess = new StrokeTessellator(GeometryTolerance);
    private readonly List<TileNode> _realized = new List<TileNode>();   // 与 _dryRoot.Children 顺序一致
    private readonly List<TileNode> _query = new List<TileNode>();
    private readonly List<TileNode> _eraseQuery = new List<TileNode>();
    private readonly List<InkStroke> _eraseHits = new List<InkStroke>();
    private readonly Dictionary<Color, SolidColorBrush> _brushes = new Dictionary<Color, SolidColorBrush>();
    private readonly DispatcherTimer _motionTimer;
    private readonly DispatcherTimer _foldTimer;
    private readonly List<TileNode> _dirty = new List<TileNode>();      // 位图需要立即重画的图块
    private double _rasterScale = 1.0;                                   // 当前出图倍率（设备像素/世界单位）
    private double _dpi = 1.0;
    private int _realizedStrokes;
    private bool _inMotion;
    private bool _backfillPending;

    // ---- 惯性滑动 ---------------------------------------------------------
    private Vector _inertiaVelocity;      // DIP / ms
    private long _inertiaLast;
    private bool _inertiaOn;

    // ---- 文档 / 工具 ------------------------------------------------------
    private InkPage? _page;
    private InkTool _tool = InkTool.Pen;
    private Color _color = Colors.Black;
    private double _size = 2.8;

    // ---- 正在进行的输入 ---------------------------------------------------
    private Mode _penMode = Mode.None;
    private Mode _mouseMode = Mode.None;
    private MouseButton _mouseButton;
    private bool _inking;
    private readonly List<Point> _pts = new List<Point>(256);
    private readonly List<float> _prs = new List<float>(256);
    private StrokeFilter _filter;
    private bool _hasTail;
    private Point _tail;
    private float _tailPressure;
    private List<InkStroke>? _erased;
    private Point _eraseLast;
    private Point _panLast;

    // ---- 套索选择 ---------------------------------------------------------
    private readonly ContainerVisual _selLayer = new ContainerVisual();    // 拖动时浮在上面的选中笔迹
    private readonly MatrixTransform _selTransform = new MatrixTransform();
    private readonly DrawingVisual _selOverlay = new DrawingVisual();      // 套索虚线 / 选框（屏幕坐标）
    private readonly List<Point> _lasso = new List<Point>();               // 套索路径（世界坐标）
    private Point _lassoLastScreen;
    private List<InkStroke> _sel = new List<InkStroke>();                  // 当前选中的笔画（按 Z 升序）
    private Rect _selBounds = Rect.Empty;                                  // 选区包围盒（世界坐标）
    private bool _selLifted;                                               // 选中笔画已从页面"拎起"，正在拖
    private Point _moveStart;
    private Vector _moveDelta;
    private static readonly Pen s_selPen = MakeSelectionPen();
    private static readonly Brush s_selFill = MakeFrozenBrush(Color.FromArgb(0x12, 0x25, 0x63, 0xEB));

    // ---- 笔 / 触摸状态 ----------------------------------------------------
    private bool _penDown, _penInRange, _penInverted;
    private bool _eraseByButton;          // 这次擦除是按住笔上的橡皮键触发的（而不是工具栏橡皮）
    private long _lastPenTick = -100000;
    private HashSet<int> _penTabletIds = new HashSet<int>();
    private readonly HashSet<int> _rejectedTouches = new HashSet<int>();
    private bool _manipulating, _manipBlocked;
    private long _manipStartTick;
    private double _manipViewX, _manipViewY, _manipZoom;

    /// <summary>笔迹内容发生变化（新增/擦除/撤销/重做）。</summary>
    public event Action? ContentChanged;

    /// <summary>撤销/重做可用状态可能变化。</summary>
    public event Action? HistoryChanged;

    /// <summary>开始/结束书写或擦除（用于让工具栏淡出避让）。</summary>
    public event Action<bool>? InkingChanged;

    /// <summary>平移/缩放停稳。</summary>
    public event Action? ViewSettled;

    public InkSurface()
    {
        ClipToBounds = true;
        Focusable = false;
        IsManipulationEnabled = true;
        Cursor = Cursors.Cross;

        // 关掉会给落笔引入延迟或干扰的系统手势
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);

        _selLayer.Transform = _selTransform;
        AddVisualChild(_dryRoot);
        AddVisualChild(_selLayer);
        AddVisualChild(_wet.RootVisual);
        AddVisualChild(_ring);
        AddVisualChild(_selOverlay);
        StylusPlugIns.Add(_wet);

        using (DrawingContext dc = _ring.RenderOpen())
        {
            var fill = new SolidColorBrush(Color.FromArgb(0x1E, 0, 0, 0));
            fill.Freeze();
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), 1.0);
            pen.Freeze();
            dc.DrawEllipse(fill, pen, new Point(0, 0), EraserRadius, EraserRadius);
        }
        _ring.Opacity = 0;

        _motionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(160) };
        _motionTimer.Tick += OnMotionSettled;

        // 写完一小会儿后，把刚写的矢量笔画烘进所在图块的位图。
        _foldTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _foldTimer.Tick += (_, _) =>
        {
            _foldTimer.Stop();
            if (_page != null && ActualWidth > 0) SyncRaster();
        };

        Loaded += (_, _) =>
        {
            _dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            RefreshPenTablets();
            if (_page != null)
            {
                SnapView();
                ApplyView();
            }
        };

        SyncRenderer();
    }

    // =======================================================================
    //  公共 API
    // =======================================================================

    public InkPage? Page => _page;

    public InkTool Tool
    {
        get => _tool;
        set
        {
            _tool = value;
            SyncRenderer();
        }
    }

    public Color PenColor
    {
        get => _color;
        set
        {
            _color = value;
            SyncRenderer();
        }
    }

    public double PenSize
    {
        get => _size;
        set
        {
            _size = value;
            SyncRenderer();
        }
    }

    public bool CanUndo => _page != null && _page.CanUndo;
    public bool CanRedo => _page != null && _page.CanRedo;

    private bool Busy => _penMode != Mode.None || _mouseMode != Mode.None;

    /// <summary>切换到另一页（秒切：旧页的 Visual 全部释放，新页只实体化视口内的图块）。</summary>
    public void SetPage(InkPage page)
    {
        FinishInput();
        ClearSelection();
        StopInertia();
        _motionTimer.Stop();
        _inMotion = false;

        foreach (TileNode node in _realized) ReleaseNode(node);
        _realized.Clear();
        _dryRoot.Children.Clear();
        _realizedStrokes = 0;
        _dirty.Clear();
        _foldTimer.Stop();

        _page = page;
        _wet.Zoom = page.Zoom;
        SnapView();
        ApplyView();
        HistoryChanged?.Invoke();
    }

    public void Undo()
    {
        if (_page == null || Busy) return;
        EditOp? op = _page.PopUndo();
        if (op == null) return;
        ClearSelection();
        foreach (InkStroke s in op.Added) DeleteStroke(s);
        foreach (InkStroke s in op.Removed) InsertStroke(s);
        FlushDirty();
        NotifyChanged();
    }

    public void Redo()
    {
        if (_page == null || Busy) return;
        EditOp? op = _page.PopRedo();
        if (op == null) return;
        ClearSelection();
        foreach (InkStroke s in op.Removed) DeleteStroke(s);
        foreach (InkStroke s in op.Added) InsertStroke(s);
        FlushDirty();
        NotifyChanged();
    }

    /// <summary>缩放回 100%（以视口中心为锚点）。</summary>
    public void ResetZoom()
    {
        if (_page == null || Busy) return;
        StopInertia();
        ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), 1.0 / _page.Zoom);
    }

    /// <summary>以视口中心为锚点按倍率缩放（键盘 Ctrl +/-）。</summary>
    public void ZoomBy(double factor)
    {
        if (_page == null || Busy) return;
        StopInertia();
        ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);
    }

    /// <summary>水平滚动（触控板双指横滑 / 倾斜滚轮）。</summary>
    public void ScrollHorizontal(int wheelDelta)
    {
        if (_page == null || Busy) return;
        StopInertia();
        PanBy(-wheelDelta * 0.8, 0);
    }

    /// <summary>结束并提交任何进行中的笔画（翻页、关闭窗口前调用）。</summary>
    public void FinishInput()
    {
        if (_penMode != Mode.None)
        {
            EndPenContact();
            ReleaseStylusCapture();
        }
        if (_mouseMode != Mode.None)
        {
            EndMouseAction();
            ReleaseMouseCapture();
        }
    }

    /// <summary>开发用：生成 count 条随机笔画做压力测试（--stress N）。</summary>
    public void AddRandomStrokes(int count)
    {
        if (_page == null) return;
        var rnd = new Random(12345);
        Color[] colors = { Colors.Black, Color.FromRgb(0x1E, 0x3A, 0x8A), Color.FromRgb(0xE0, 0x20, 0x2A) };
        const int perRow = 70;
        for (int i = 0; i < count; i++)
        {
            double baseX = 60 + (i % perRow) * 34 + rnd.NextDouble() * 6;
            double baseY = 90 + (i / perRow) * 46 + rnd.NextDouble() * 6;
            int n = 10 + rnd.Next(22);
            var pts = new Point[n];
            var prs = new float[n];
            double phase = rnd.NextDouble() * 6.28, fx = 0.3 + rnd.NextDouble() * 0.5, fy = 0.25 + rnd.NextDouble() * 0.6;
            for (int k = 0; k < n; k++)
            {
                double t = (double)k / (n - 1);
                pts[k] = new Point(baseX + t * 22 + 5 * Math.Sin(phase + k * fx),
                                   baseY + 13 * Math.Sin(phase * 0.7 + k * fy));
                prs[k] = (float)(0.15 + 0.6 * Math.Sin(Math.PI * t));
            }
            var s = new InkStroke(pts, prs, colors[rnd.Next(colors.Length)], 2.8) { Z = _page.NextZ++ };
            _page.Add(s, out _);
        }
        _page.Dirty = true;
        ApplyView();
        ContentChanged?.Invoke();
    }

    /// <summary>
    /// 开发用：自动来回平移当前页并统计帧间隔（--bench）。
    /// 每个缩放级别先向下滑 150 帧、再滑回 150 帧，每帧 18 DIP，相当于一次持续的快速拖动。
    /// </summary>
    public void RunPanBenchmark(Action<string> done)
    {
        InkPage? page = _page;
        if (page == null) { done("no page"); return; }

        double[] zooms = { 1.0, 0.5, 0.25 };
        const int frames = 300;
        var report = new System.Text.StringBuilder();
        var intervals = new List<double>(frames);
        int phase = 0, frame = 0, maxRealized = 0;
        long last = 0;

        void StartPhase()
        {
            page.Zoom = zooms[phase];
            page.ViewX = 0;
            page.ViewY = 0;
            _wet.Zoom = page.Zoom;
            MotionTick();
            frame = 0;
            maxRealized = 0;
            intervals.Clear();
            last = Stopwatch.GetTimestamp();
        }

        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - last) * 1000.0 / Stopwatch.Frequency;
            if (dt < 0.5) return;   // 同一帧内的重复回调
            last = now;

            long a0 = Stopwatch.GetTimestamp();
            PanBy(0, frame < frames / 2 ? -18 : 18);
            long a1 = Stopwatch.GetTimestamp() - a0;
            _dbgApplyTicks += a1;
            if (a1 > _dbgApplyMax) _dbgApplyMax = a1;
            if (frame >= 10) intervals.Add(dt);
            {
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                double pause = GC.GetTotalPauseDuration().TotalMilliseconds;
                if (frame >= 10 && dt > 25) _dbgSlow++;
                if (s_benchSpikes && frame >= 10 && dt > 28)
                    report.AppendLine(FormattableString.Invariant(
                        $"    spike f{frame} {dt:0.0} ms | prev frame: attached {_dbgPrevAttach} tiles, released {_dbgPrevRelease}, gc {g0 - _dbgG0}/{g1 - _dbgG1}/{g2 - _dbgG2} pause {pause - _dbgPause:0.0} ms"));
                _dbgG0 = g0; _dbgG1 = g1; _dbgG2 = g2; _dbgPause = pause;
                _dbgPrevAttach = _dbgRealizeCount - _dbgAttachMark;
                _dbgAttachMark = _dbgRealizeCount;
                _dbgPrevRelease = _dbgReleaseCount;
                _dbgReleaseCount = 0;
            }
            if (_realizedStrokes > maxRealized) maxRealized = _realizedStrokes;
            frame++;
            if (frame < frames) return;

            intervals.Sort();
            double sum = 0;
            foreach (double v in intervals) sum += v;
            double avg = sum / intervals.Count;
            double p95 = intervals[(int)(intervals.Count * 0.95)];
            double p99 = intervals[(int)(intervals.Count * 0.99)];
            double worst = intervals[intervals.Count - 1];
            report.AppendLine(FormattableString.Invariant(
                $"zoom {zooms[phase]:0.##}: strokes on page {page.StrokeCount}, realized (max) {maxRealized}, cache {(s_disableCache ? "off" : "on")} | frame avg {avg:0.00} ms ({1000 / avg:0} fps), p95 {p95:0.00}, p99 {p99:0.00}, worst {worst:0.00}, frames over 25 ms: {_dbgSlow}/{intervals.Count}"));
            _dbgSlow = 0;

            double ms = 1000.0 / Stopwatch.Frequency;
            report.AppendLine(FormattableString.Invariant(
                $"    UI: pan+apply avg {_dbgApplyTicks * ms / frames:0.00} ms, max {_dbgApplyMax * ms:0.00} ms | realized {_dbgRealizeCount} tiles / {_dbgRealizeStrokes} strokes in {_dbgRealizeTicks * ms:0} ms ({(_dbgRealizeStrokes > 0 ? _dbgRealizeTicks * ms * 1000 / _dbgRealizeStrokes : 0):0.0} us/stroke)"));
            _dbgApplyTicks = _dbgApplyMax = _dbgRealizeTicks = 0;
            _dbgRealizeCount = _dbgRealizeStrokes = 0;
            _dbgAttachMark = 0;

            phase++;
            if (phase < zooms.Length)
            {
                StartPhase();
            }
            else
            {
                CompositionTarget.Rendering -= onFrame;
                done(report.ToString());
            }
        };

        StartPhase();
        CompositionTarget.Rendering += onFrame;
    }

    // 开发用开关：WHITEBOARD_NOCACHE=1 时关闭图块位图缓存，用来对比效果。
    private static readonly bool s_disableCache = Environment.GetEnvironmentVariable("WHITEBOARD_NOCACHE") == "1";
    private static readonly bool s_benchSpikes = Environment.GetEnvironmentVariable("WHITEBOARD_SPIKES") == "1";

    // =======================================================================
    //  可视树
    // =======================================================================

    protected override int VisualChildrenCount => 5;

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _dryRoot,
        1 => _selLayer,
        2 => _wet.RootVisual,
        3 => _ring,
        4 => _selOverlay,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    protected override void OnRender(DrawingContext dc)
    {
        // 纯白背景；同时让整个区域可命中。
        dc.DrawRectangle(Brushes.White, null, new Rect(RenderSize));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ApplyView();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpi = newDpi.DpiScaleX;
        ApplyView();
    }

    private void SyncRenderer()
    {
        _wet.Size = _size;
        _wet.InkEnabled = _tool == InkTool.Pen && !_penInverted;
        double w = Math.Max(0.5, _size * (_page?.Zoom ?? 1.0));
        _wet.DrawingAttributes = new DrawingAttributes
        {
            Color = _color,
            Width = w,
            Height = w,
            FitToCurve = false,
            IgnorePressure = false
        };
    }

    // =======================================================================
    //  视口：平移 / 缩放 / 实体化 / 剔除
    // =======================================================================

    private Point ToWorld(double sx, double sy)
    {
        InkPage page = _page!;
        return new Point(page.ViewX + sx / page.Zoom, page.ViewY + sy / page.Zoom);
    }

    private void PanBy(double dxScreen, double dyScreen)
    {
        InkPage? page = _page;
        if (page == null) return;
        page.ViewX = Clamp(page.ViewX - dxScreen / page.Zoom, -WorldLimit, WorldLimit);
        page.ViewY = Clamp(page.ViewY - dyScreen / page.Zoom, -WorldLimit, WorldLimit);
        MotionTick();
    }

    private void ZoomAt(Point screen, double factor)
    {
        ApplyGesture(screen, new Vector(0, 0), factor);
    }

    /// <summary>一次手势增量：先平移 translation，再以 origin 为锚点缩放 scale。</summary>
    private void ApplyGesture(Point origin, Vector translation, double scale)
    {
        InkPage? page = _page;
        if (page == null) return;

        double z0 = page.Zoom;
        double z1 = Clamp(z0 * scale, MinZoom, MaxZoom);

        // 平移前位于 (origin - translation) 的世界点，平移缩放后应正好落在 origin 下。
        double wx = page.ViewX + (origin.X - translation.X) / z0;
        double wy = page.ViewY + (origin.Y - translation.Y) / z0;

        page.Zoom = z1;
        page.ViewX = Clamp(wx - origin.X / z1, -WorldLimit, WorldLimit);
        page.ViewY = Clamp(wy - origin.Y / z1, -WorldLimit, WorldLimit);
        _wet.Zoom = z1;
        MotionTick();
    }

    private void MotionTick()
    {
        _inMotion = true;
        _motionTimer.Stop();
        _motionTimer.Start();
        ApplyView();
    }

    private void OnMotionSettled(object? sender, EventArgs e)
    {
        _motionTimer.Stop();
        _inMotion = false;
        SnapView();
        ApplyView();   // 位图按最终缩放在后台重出一遍
        ViewSettled?.Invoke();
    }

    private Matrix NodeMatrix(TileNode node)
    {
        InkPage page = _page!;
        double z = page.Zoom;
        // 在 double 精度下直接算出"图块局部 → 屏幕"的矩阵，
        // 渲染线程里永远不会出现两个巨大坐标相减的情况。
        return new Matrix(z, 0, 0, z, (node.OriginX - page.ViewX) * z, (node.OriginY - page.ViewY) * z);
    }

    /// <summary>
    /// 把视口对齐到设备像素。图块位图的像素网格对齐在"世界坐标 × 倍率"的整数上，
    /// 视口也对齐后，贴图与屏幕像素 1:1，不经过双线性采样，和矢量渲染一样锐利。
    /// </summary>
    private void SnapView()
    {
        InkPage? page = _page;
        if (page == null) return;
        double s = page.Zoom * _dpi;
        page.ViewX = Math.Round(page.ViewX * s) / s;
        page.ViewY = Math.Round(page.ViewY * s) / s;
    }

    private Rect VisibleWorldRect()
    {
        InkPage page = _page!;
        return new Rect(page.ViewX, page.ViewY, ActualWidth / page.Zoom, ActualHeight / page.Zoom);
    }

    /// <summary>
    /// 让可视树与当前视口一致：剔除离开视口的图块、实体化进入视口的图块、更新变换。
    /// 每次平移/缩放增量都会同步调用（代价只是几百个矩阵赋值）。
    /// </summary>
    private void ApplyView()
    {
        InkPage? page = _page;
        if (page == null || ActualWidth <= 0 || ActualHeight <= 0) return;

        UpdateRasterScale();
        FlushDirty();
        Rect visible = VisibleWorldRect();
        double margin = PrefetchMargin / page.Zoom;
        Rect prefetch = Rect.Inflate(visible, margin, margin);
        Rect keep = Rect.Inflate(visible, margin * KeepFactor, margin * KeepFactor);

        // 1) 剔除：离视口足够远的图块，连同它的 Visual 和几何一起释放。
        for (int i = _realized.Count - 1; i >= 0; i--)
        {
            TileNode node = _realized[i];
            if (!node.ContentBounds.IntersectsWith(keep))
            {
                _realized.RemoveAt(i);
                _dryRoot.Children.RemoveAt(i);
                _realizedStrokes -= node.Strokes.Count;
                ReleaseNode(node);
                _dbgReleaseCount++;
            }
        }

        // 2) 实体化
        _query.Clear();
        page.Query(prefetch, _query);
        if (RealizePass(visible, 8)) ScheduleBackfill();

        // 3) 更新所有已实体化图块的变换。
        foreach (TileNode node in _realized)
            node.Transform!.Matrix = NodeMatrix(node);

        SyncRaster();

        // 选框 / 套索是画在屏幕坐标里的，视口动了要跟着重画。
        if (_sel.Count > 0 || _lasso.Count > 0)
        {
            if (_selLifted) UpdateSelectionTransform();
            UpdateSelectionOverlay();
        }
    }

    private void ScheduleBackfill()
    {
        if (_backfillPending) return;
        _backfillPending = true;
        CompositionTarget.Rendering += OnBackfillFrame;   // 下一帧再继续，天然按帧节流
    }

    private void OnBackfillFrame(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= OnBackfillFrame;
        Backfill();
    }

    /// <summary>分帧补齐尚未实体化的图块，每次最多占用几毫秒，避免长卡顿。</summary>
    private void Backfill()
    {
        _backfillPending = false;
        InkPage? page = _page;
        if (page == null || ActualWidth <= 0) return;

        UpdateRasterScale();
        Rect visible = VisibleWorldRect();
        double margin = PrefetchMargin / page.Zoom;
        Rect prefetch = Rect.Inflate(visible, margin, margin);

        _query.Clear();
        page.Query(prefetch, _query);
        bool more = RealizePass(visible, 4);

        foreach (TileNode node in _realized)
            if (node.Transform != null) node.Transform.Matrix = NodeMatrix(node);
        SyncRaster();
        if (more) ScheduleBackfill();
    }

    /// <summary>
    /// 对 _query 里尚未实体化的图块做一轮处理，返回是否还有"现在就能做但预算用完了"的工作。
    ///   · 几何已由后台算好的：直接挂上可视树（很便宜）
    ///   · 已经露在视口里但还没算好的：在 UI 线程同步算（受预算限制），不让用户看到空白
    ///   · 只在预取区里的：丢给线程池预计算，算完会回来触发 Backfill
    /// 平移时图块总是先进入预取区，所以正常滑动几乎全走第一条路径。
    /// </summary>
    private bool RealizePass(Rect visible, double budgetMs)
    {
        long start = Stopwatch.GetTimestamp();
        bool more = false;
        foreach (TileNode node in _query)
        {
            if (node.Visual != null) continue;
            bool vis = node.ContentBounds.IntersectsWith(visible);
            if (RasterOk(node))
            {
                // 位图模式：已露出的在预算内当场画（一块约 1~3ms），其余全部交给线程池，
                // 画好后回到 UI 线程只是贴一张图。
                if (vis && !node.Rastering && ElapsedMs(start) < budgetMs) RasterNow(node);
                else QueueRaster(node);
            }
            else if (node.Prepared || vis)
            {
                if (ElapsedMs(start) < budgetMs) RealizeVector(node);
                else more = true;
            }
            else
            {
                Prepare(node);
            }
        }
        return more;
    }

    [ThreadStatic] private static StrokeTessellator? t_backgroundTessellator;

    /// <summary>在线程池上为一个图块的所有笔画预先生成几何。</summary>
    private void Prepare(TileNode node)
    {
        if (node.Preparing || node.Prepared) return;
        node.Preparing = true;

        InkPage? page = _page;
        InkStroke[] strokes = node.Strokes.ToArray();
        double ox = node.OriginX, oy = node.OriginY;

        System.Threading.Tasks.Task.Run(() =>
        {
            StrokeTessellator tess = t_backgroundTessellator ??= new StrokeTessellator(GeometryTolerance);
            foreach (InkStroke s in strokes)
            {
                if (s.Geometry == null) s.Geometry = tess.Build(s.Points, s.Pressures, s.Size, ox, oy);
            }
        }).ContinueWith(_ => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            node.Preparing = false;
            if (node.Visual != null) return;

            // 算完时图块可能已经不需要了（翻页、滑远了）：把几何还回去。
            bool wanted = false;
            if (ReferenceEquals(_page, page) && page != null && ActualWidth > 0)
            {
                double m = PrefetchMargin * KeepFactor / page.Zoom;
                wanted = node.ContentBounds.IntersectsWith(Rect.Inflate(VisibleWorldRect(), m, m));
            }
            if (wanted)
            {
                node.Prepared = true;
                ScheduleBackfill();
            }
            else
            {
                foreach (InkStroke s in strokes) s.Geometry = null;
            }
        })));
    }

    private const double GeometryTolerance = 0.04;

    private static double ElapsedMs(long startTimestamp)
    {
        return (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
    }

    private long _dbgRealizeTicks, _dbgApplyTicks, _dbgApplyMax;
    private int _dbgRealizeCount, _dbgRealizeStrokes;
    private int _dbgG0, _dbgG1, _dbgG2, _dbgPrevAttach, _dbgAttachMark, _dbgPrevRelease, _dbgReleaseCount;
    private double _dbgPause;
    private int _dbgSlow;

    /// <summary>给图块建一个空的容器 Visual 并挂进可视树。</summary>
    private ContainerVisual AttachNode(TileNode node)
    {
        var cv = new ContainerVisual();
        var tf = new MatrixTransform(NodeMatrix(node));
        cv.Transform = tf;
        node.Visual = cv;
        node.Transform = tf;

        // 图块之间按"最近一次落笔"排序，尽量保证后写的压在先写的上面。
        int pos = _realized.Count;
        while (pos > 0 && _realized[pos - 1].MaxZ > node.MaxZ) pos--;
        _realized.Insert(pos, node);
        _dryRoot.Children.Insert(pos, cv);
        _realizedStrokes += node.Strokes.Count;
        _dbgRealizeCount++;
        _dbgRealizeStrokes += node.Strokes.Count;
        return cv;
    }

    /// <summary>矢量模式实体化：每条笔画一个 DrawingVisual（只在放得很大时使用）。</summary>
    private void RealizeVector(TileNode node)
    {
        long t0 = Stopwatch.GetTimestamp();
        VisualCollection kids = AttachNode(node).Children;
        node.Vector = true;
        foreach (InkStroke s in node.Strokes) kids.Add(MakeVisual(s, node));
        _dbgRealizeTicks += Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>把一个位图模式的图块改成矢量模式（放大到位图会过大时）。</summary>
    private void ConvertToVector(TileNode node)
    {
        VisualCollection kids = node.Visual!.Children;
        kids.Clear();
        node.Image = null;
        node.BitmapScale = 0;
        node.Overlay = 0;
        node.Vector = true;
        foreach (InkStroke s in node.Strokes) kids.Add(MakeVisual(s, node));
    }

    /// <summary>这个图块在当前出图倍率下能否用一张位图表示。</summary>
    private bool RasterOk(TileNode node)
    {
        double s = _rasterScale;
        return !s_disableCache && !node.NoRaster && s <= MaxRasterScale
               && node.ContentBounds.Width * s <= MaxRasterPixels
               && node.ContentBounds.Height * s <= MaxRasterPixels;
    }

    private void UpdateRasterScale()
    {
        double target = _page!.Zoom * _dpi;
        if (!_inMotion)
        {
            _rasterScale = target;
        }
        else
        {
            // 捏合缩放过程中先拉伸现有位图，变化够大了才重出一遍，避免每帧都重画。
            double ratio = target / _rasterScale;
            if (ratio > 1.35 || ratio < 0.7) _rasterScale = target;
        }
    }

    /// <summary>在 UI 线程上立刻把图块画成位图并贴上（落笔提交、擦除、撤销等必须当帧可见的情况）。</summary>
    private void RasterNow(TileNode node)
    {
        long t0 = Stopwatch.GetTimestamp();
        TileBitmap? bmp = TileRasterizer.Current.Render(node.Strokes, node.Strokes.Count, node.ContentBounds, _rasterScale, MaxRasterPixels);
        if (bmp != null)
        {
            ApplyBitmap(node, bmp, node.Strokes.Count);
        }
        else
        {
            node.NoRaster = true;
            if (node.Visual == null) RealizeVector(node);
            else ConvertToVector(node);
        }
        _dbgRealizeTicks += Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>在线程池上把图块画成位图，画完回到 UI 线程贴图。</summary>
    private void QueueRaster(TileNode node)
    {
        if (node.Rastering || node.Strokes.Count == 0) return;
        node.Rastering = true;

        InkPage? page = _page;
        InkStroke[] strokes = node.Strokes.ToArray();
        Rect bounds = node.ContentBounds;
        double scale = _rasterScale;
        int epoch = node.Epoch;

        System.Threading.Tasks.Task
            .Run(() => TileRasterizer.Current.Render(strokes, strokes.Length, bounds, scale, MaxRasterPixels))
            .ContinueWith(t => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                node.Rastering = false;
                if (!ReferenceEquals(_page, page) || page == null || node.Strokes.Count == 0 || ActualWidth <= 0) return;

                if (node.Visual == null)
                {
                    // 画完时图块可能已经滑远了：结果直接丢掉。
                    double m = PrefetchMargin * KeepFactor / page.Zoom;
                    if (!node.ContentBounds.IntersectsWith(Rect.Inflate(VisibleWorldRect(), m, m))) return;
                }

                TileBitmap? bmp = t.IsCompletedSuccessfully ? t.Result : null;
                if (bmp == null)
                    node.NoRaster = true;
                else if (epoch == node.Epoch && (!node.Vector || RasterOk(node)))
                    ApplyBitmap(node, bmp, strokes.Length);

                // 结果过期、倍率又变了、或还有没烘进去的笔画：下一帧统一检查并补排。
                ScheduleBackfill();
            })));
    }

    /// <summary>
    /// 把一张位图贴到图块上。位图包含 node.Strokes[0..baked)；其后的笔画（出图期间新写的）
    /// 继续以矢量形式叠在位图上面。
    /// </summary>
    private void ApplyBitmap(TileNode node, TileBitmap bmp, int baked)
    {
        ContainerVisual cv = node.Visual ?? AttachNode(node);
        VisualCollection kids = cv.Children;

        if (node.Vector)
        {
            kids.Clear();
            node.Vector = false;
            node.Image = null;
            node.Overlay = 0;
        }
        if (node.Image == null)
        {
            node.Image = new DrawingVisual();
            kids.Insert(0, node.Image);
        }

        using (DrawingContext dc = node.Image.RenderOpen())
            dc.DrawImage(bmp.Bitmap, new Rect(bmp.X - node.OriginX, bmp.Y - node.OriginY, bmp.Width, bmp.Height));
        node.BitmapScale = bmp.Scale;

        List<InkStroke> strokes = node.Strokes;
        int total = strokes.Count;
        if (baked > total) baked = total;
        int pending = total - baked;

        // 已经烘进位图的叠加笔画撤掉（最早写的排在最前面）。
        while (node.Overlay > pending)
        {
            kids.RemoveAt(1);
            node.Overlay--;
        }
        for (int i = 0; i < baked; i++)
        {
            strokes[i].Visual = null;
            strokes[i].Geometry = null;
        }
        // 位图里没有、也还没有矢量叠加的笔画补上。
        for (int i = total - pending + node.Overlay; i < total; i++)
        {
            kids.Add(MakeVisual(strokes[i], node));
            node.Overlay++;
        }
    }

    private void MarkDirty(TileNode node)
    {
        if (!_dirty.Contains(node)) _dirty.Add(node);
    }

    /// <summary>把被"非追加"编辑（擦除、撤销、移动）改动过的图块立刻重画，保证当帧可见。</summary>
    private void FlushDirty()
    {
        if (_dirty.Count == 0) return;
        foreach (TileNode node in _dirty)
        {
            if (node.Visual == null || node.Vector || node.Strokes.Count == 0) continue;
            if (RasterOk(node)) RasterNow(node);
            else ConvertToVector(node);
        }
        _dirty.Clear();
    }

    /// <summary>
    /// 让每个已实体化图块的表示方式跟上当前倍率：倍率变了的后台重出位图，
    /// 放得太大的改矢量，缩回来的改回位图，攒着的新笔画烘进位图。
    /// </summary>
    private void SyncRaster()
    {
        bool fold = !_foldTimer.IsEnabled;
        for (int i = 0; i < _realized.Count; i++)
        {
            TileNode node = _realized[i];
            bool raster = RasterOk(node);
            if (node.Vector)
            {
                if (raster) QueueRaster(node);
            }
            else if (!raster)
            {
                if (!_inMotion) ConvertToVector(node);   // 运动中先拉伸着用，停稳再换
            }
            else if (node.BitmapScale != _rasterScale || (fold && node.Overlay > 0))
            {
                QueueRaster(node);
            }
        }
    }

    private static void ReleaseNode(TileNode node)
    {
        foreach (InkStroke s in node.Strokes)
        {
            s.Visual = null;
            s.Geometry = null;
        }
        node.Prepared = false;
        node.Image = null;
        node.BitmapScale = 0;
        node.Overlay = 0;
        node.Vector = false;
        node.Visual = null;
        node.Transform = null;
    }

    private void UnrealizeNode(TileNode node)
    {
        int i = _realized.IndexOf(node);
        if (i >= 0)
        {
            _realized.RemoveAt(i);
            _dryRoot.Children.RemoveAt(i);
            _realizedStrokes -= node.Strokes.Count;
        }
        ReleaseNode(node);
    }

    private DrawingVisual MakeVisual(InkStroke s, TileNode node)
    {
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            Geometry g = s.Geometry ??= _tess.Build(s.Points, s.Pressures, s.Size, node.OriginX, node.OriginY);
            dc.DrawGeometry(BrushFor(s.Color), null, g);
        }
        s.Visual = dv;
        return dv;
    }

    private SolidColorBrush BrushFor(Color c)
    {
        if (!_brushes.TryGetValue(c, out SolidColorBrush? b))
        {
            b = new SolidColorBrush(c);
            b.Freeze();
            _brushes[c] = b;
        }
        return b;
    }

    // ---- 惯性 -------------------------------------------------------------

    private void StartInertia(Vector velocityDipPerMs)
    {
        if (velocityDipPerMs.Length < 0.12) return;
        _inertiaVelocity = velocityDipPerMs;
        _inertiaLast = Stopwatch.GetTimestamp();
        if (!_inertiaOn)
        {
            _inertiaOn = true;
            CompositionTarget.Rendering += OnInertiaFrame;
        }
    }

    private void StopInertia()
    {
        if (!_inertiaOn) return;
        _inertiaOn = false;
        CompositionTarget.Rendering -= OnInertiaFrame;
    }

    private void OnInertiaFrame(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _inertiaLast) * 1000.0 / Stopwatch.Frequency;
        if (dt <= 0) return;
        _inertiaLast = now;
        if (dt > 50) dt = 50;

        // 与显示器刷新同步的指数衰减，120Hz 屏上就是 120fps 的滑动。
        PanBy(_inertiaVelocity.X * dt, _inertiaVelocity.Y * dt);
        _inertiaVelocity *= Math.Exp(-dt / 320.0);
        if (_inertiaVelocity.Length < 0.02) StopInertia();
    }

    // =======================================================================
    //  笔画增删
    // =======================================================================

    private void InsertStroke(InkStroke s)
    {
        InkPage page = _page!;
        TileNode node = page.Add(s, out int index);

        bool appended = index == node.Strokes.Count - 1;
        if (!appended) node.Epoch++;   // 插到中间（撤销擦除、移动）：正在后台画的位图作废

        if (node.Visual != null)
        {
            _realizedStrokes++;
            if (node.Vector)
            {
                node.Visual.Children.Insert(index, MakeVisual(s, node));
            }
            else if (appended)
            {
                // 新写的一笔：先以矢量叠在位图上（O(1)），稍后在后台烘进位图。
                node.Visual.Children.Add(MakeVisual(s, node));
                node.Overlay++;
                if (node.Overlay > MaxOverlay && RasterOk(node))
                {
                    QueueRaster(node);
                }
                else
                {
                    _foldTimer.Stop();
                    _foldTimer.Start();
                }
            }
            else
            {
                MarkDirty(node);
            }

            // 刚写过的图块提到最上层
            int last = _realized.Count - 1;
            if (last >= 0 && !ReferenceEquals(_realized[last], node) && node.MaxZ > _realized[last].MaxZ)
            {
                int i = _realized.IndexOf(node);
                _realized.RemoveAt(i);
                _dryRoot.Children.RemoveAt(i);
                _realized.Add(node);
                _dryRoot.Children.Add(node.Visual);
            }
        }
        else if (ActualWidth > 0)
        {
            // 必须在当前帧内就进入可视树：湿墨迹会在下一次渲染完成后被撤掉。
            Rect visible = VisibleWorldRect();
            double margin = PrefetchMargin / page.Zoom;
            if (node.ContentBounds.IntersectsWith(Rect.Inflate(visible, margin, margin)))
            {
                if (RasterOk(node)) RasterNow(node);
                else RealizeVector(node);
            }
        }
    }

    private void DeleteStroke(InkStroke s)
    {
        TileNode? node = s.Owner;
        if (node == null) return;

        if (node.Visual != null)
        {
            _realizedStrokes--;
            if (s.Visual != null)
            {
                node.Visual.Children.Remove(s.Visual);
                if (!node.Vector) node.Overlay--;
            }
            else if (!node.Vector)
            {
                MarkDirty(node);   // 这一笔已经烘在位图里：图块需要重画
            }
        }
        s.Visual = null;
        s.Geometry = null;
        node.Epoch++;

        _page!.Remove(s);
        if (node.Strokes.Count == 0 && node.Visual != null) UnrealizeNode(node);
    }

    private void NotifyChanged()
    {
        if (_page != null) _page.Dirty = true;
        ContentChanged?.Invoke();
        HistoryChanged?.Invoke();
    }

    private void SetInking(bool value)
    {
        if (_inking == value) return;
        _inking = value;
        InkingChanged?.Invoke(value);
    }

    // ---- 套索选择 / 移动 --------------------------------------------------

    public bool HasSelection => _sel.Count > 0;

    private static Pen MakeSelectionPen()
    {
        var pen = new Pen(MakeFrozenBrush(Color.FromRgb(0x25, 0x63, 0xEB)), 1.3)
        {
            DashStyle = new DashStyle(new double[] { 4, 3 }, 0),
            DashCap = PenLineCap.Flat,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static Brush MakeFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>取消选择（不改动笔迹）。</summary>
    public void ClearSelection()
    {
        if (_selLifted) DropSelection();
        if (_sel.Count == 0 && _lasso.Count == 0) return;
        _sel.Clear();
        _selBounds = Rect.Empty;
        _lasso.Clear();
        UpdateSelectionOverlay();
    }

    /// <summary>删除选中的笔迹（Delete 键），可撤销。</summary>
    public void DeleteSelection()
    {
        if (_page == null || Busy || _sel.Count == 0) return;
        InkStroke[] removed = _sel.ToArray();
        _sel.Clear();
        _selBounds = Rect.Empty;
        foreach (InkStroke s in removed) DeleteStroke(s);
        FlushDirty();
        _page.PushEdit(new EditOp(Array.Empty<InkStroke>(), removed));
        UpdateSelectionOverlay();
        NotifyChanged();
    }

    /// <summary>屏幕上的这个点是否落在当前选区上（落在上面 = 拖动）。</summary>
    private bool HitsSelection(Point screen)
    {
        if (_sel.Count == 0 || _page == null) return false;
        double pad = 8 / _page.Zoom;
        return Rect.Inflate(_selBounds, pad, pad).Contains(ToWorld(screen.X, screen.Y));
    }

    private void BeginLasso(Point screen)
    {
        ClearSelection();
        _lasso.Add(ToWorld(screen.X, screen.Y));
        _lassoLastScreen = screen;
        SetInking(true);
        UpdateSelectionOverlay();
    }

    private void LassoTo(Point screen)
    {
        double dx = screen.X - _lassoLastScreen.X, dy = screen.Y - _lassoLastScreen.Y;
        if (dx * dx + dy * dy < 4) return;
        _lassoLastScreen = screen;
        _lasso.Add(ToWorld(screen.X, screen.Y));
        UpdateSelectionOverlay();
    }

    /// <summary>抬笔：套索自动闭合，圈住的笔画（一半以上的点在圈内）成为选区。</summary>
    private void EndLasso()
    {
        SetInking(false);
        InkPage? page = _page;
        List<Point> poly = _lasso;
        if (page != null && poly.Count >= 3)
        {
            Rect lb = Rect.Empty;
            foreach (Point p in poly) lb.Union(p);
            if (lb.Width * page.Zoom >= 6 || lb.Height * page.Zoom >= 6)
            {
                _eraseQuery.Clear();
                page.Query(lb, _eraseQuery);
                foreach (TileNode node in _eraseQuery)
                {
                    foreach (InkStroke s in node.Strokes)
                    {
                        if (s.Bounds.IntersectsWith(lb) && MostlyInside(s, poly))
                        {
                            _sel.Add(s);
                            _selBounds.Union(s.Bounds);
                        }
                    }
                }
                _sel.Sort(static (a, b) => a.Z.CompareTo(b.Z));
            }
        }
        _lasso.Clear();
        UpdateSelectionOverlay();
    }

    private static bool MostlyInside(InkStroke s, List<Point> poly)
    {
        Point[] pts = s.Points;
        int inside = 0;
        foreach (Point p in pts)
            if (InPolygon(p, poly)) inside++;
        return inside * 2 >= pts.Length && inside > 0;
    }

    private static bool InPolygon(Point p, List<Point> poly)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            Point a = poly[i], b = poly[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private void BeginMove(Point screen)
    {
        _moveStart = ToWorld(screen.X, screen.Y);
        _moveDelta = default;
        SetInking(true);
        LiftSelection();
    }

    private void MoveTo(Point screen)
    {
        if (!_selLifted) return;
        _moveDelta = ToWorld(screen.X, screen.Y) - _moveStart;
        UpdateSelectionTransform();
        UpdateSelectionOverlay();
    }

    private void EndMove()
    {
        SetInking(false);
        DropSelection();
    }

    /// <summary>
    /// 开始拖动：把选中的笔画从页面里拿出来，合成一张浮动贴图；拖动过程只改这张贴图的变换，
    /// 选了再多笔画也一样跟手。
    /// </summary>
    private void LiftSelection()
    {
        InkPage? page = _page;
        if (page == null || _selLifted || _sel.Count == 0) return;

        foreach (InkStroke s in _sel) DeleteStroke(s);
        FlushDirty();
        _selLifted = true;

        double ox = _selBounds.X, oy = _selBounds.Y;
        VisualCollection kids = _selLayer.Children;
        kids.Clear();
        TileBitmap? bmp = TileRasterizer.Current.Render(_sel, _sel.Count, _selBounds, page.Zoom * _dpi, 4096);
        if (bmp != null)
        {
            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
                dc.DrawImage(bmp.Bitmap, new Rect(bmp.X - ox, bmp.Y - oy, bmp.Width, bmp.Height));
            kids.Add(dv);
        }
        else
        {
            // 选区在当前倍率下太大，放不进一张贴图：退回逐笔矢量。
            foreach (InkStroke s in _sel)
            {
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                    dc.DrawGeometry(BrushFor(s.Color), null, _tess.Build(s.Points, s.Pressures, s.Size, ox, oy));
                kids.Add(dv);
            }
        }
        UpdateSelectionTransform();
    }

    /// <summary>放下：按位移生成新的笔画放回页面（保持原来的层次），并记一步可撤销的编辑。</summary>
    private void DropSelection()
    {
        if (!_selLifted) return;
        _selLifted = false;
        _selLayer.Children.Clear();

        InkPage? page = _page;
        Vector d = _moveDelta;
        _moveDelta = default;
        if (page == null) return;

        // 位移对齐到设备像素，放下后与拖动时看到的位置逐像素一致。
        double scale = page.Zoom * _dpi;
        d = new Vector(Math.Round(d.X * scale) / scale, Math.Round(d.Y * scale) / scale);

        if (d.X == 0 && d.Y == 0)
        {
            foreach (InkStroke s in _sel) InsertStroke(s);
            FlushDirty();
            UpdateSelectionOverlay();
            return;
        }

        InkStroke[] original = _sel.ToArray();
        var moved = new InkStroke[original.Length];
        for (int i = 0; i < original.Length; i++)
        {
            InkStroke s = original[i];
            var pts = new Point[s.Points.Length];
            for (int k = 0; k < pts.Length; k++) pts[k] = s.Points[k] + d;
            moved[i] = new InkStroke(pts, s.Pressures, s.Color, s.Size) { Z = s.Z };
            InsertStroke(moved[i]);
        }
        FlushDirty();
        page.PushEdit(new EditOp(moved, original));

        _sel = new List<InkStroke>(moved);
        _selBounds.Offset(d);
        UpdateSelectionOverlay();
        NotifyChanged();
    }

    private void UpdateSelectionTransform()
    {
        InkPage? page = _page;
        if (page == null) return;
        double z = page.Zoom;
        _selTransform.Matrix = new Matrix(z, 0, 0, z,
            (_selBounds.X + _moveDelta.X - page.ViewX) * z,
            (_selBounds.Y + _moveDelta.Y - page.ViewY) * z);
    }

    /// <summary>重画套索虚线或选框，并同步"落在选区上不出墨"的区域给湿墨迹渲染器。</summary>
    private void UpdateSelectionOverlay()
    {
        InkPage? page = _page;
        Rect? noInk = null;
        using (DrawingContext dc = _selOverlay.RenderOpen())
        {
            if (page == null) { /* 清空 */ }
            else if (_lasso.Count > 1)
            {
                double z = page.Zoom;
                var g = new StreamGeometry();
                using (StreamGeometryContext ctx = g.Open())
                {
                    ctx.BeginFigure(new Point((_lasso[0].X - page.ViewX) * z, (_lasso[0].Y - page.ViewY) * z), false, false);
                    for (int i = 1; i < _lasso.Count; i++)
                        ctx.LineTo(new Point((_lasso[i].X - page.ViewX) * z, (_lasso[i].Y - page.ViewY) * z), true, true);
                }
                g.Freeze();
                dc.DrawGeometry(null, s_selPen, g);
            }
            else if (_sel.Count > 0)
            {
                double z = page.Zoom;
                var r = new Rect((_selBounds.X + _moveDelta.X - page.ViewX) * z - 6,
                                 (_selBounds.Y + _moveDelta.Y - page.ViewY) * z - 6,
                                 _selBounds.Width * z + 12, _selBounds.Height * z + 12);
                dc.DrawRoundedRectangle(s_selFill, s_selPen, r, 6, 6);
                noInk = Rect.Inflate(r, 2, 2);
            }
        }
        _wet.SetNoInkRegion(noInk);
    }

    private void CancelStroke()
    {
        SetInking(false);
        _pts.Clear();
        _prs.Clear();
    }

    // ---- 书写 -------------------------------------------------------------

    private void BeginStroke()
    {
        _pts.Clear();
        _prs.Clear();
        _filter = new StrokeFilter(InkMath.MinPointDistance);
        _hasTail = false;
        SetInking(true);
    }

    private void AddStrokePoint(double sx, double sy, float rawPressure)
    {
        if (_filter.Accept(sx, sy, rawPressure, out float pressure))
        {
            _pts.Add(ToWorld(sx, sy));
            _prs.Add(pressure);
            _hasTail = false;
        }
        else
        {
            // 被过滤掉的点先记着：如果它是抬笔前最后一个点，笔画要一直画到这里。
            _tail = new Point(sx, sy);
            _tailPressure = pressure;
            _hasTail = true;
        }
    }

    private void EndStroke()
    {
        SetInking(false);
        InkPage? page = _page;
        if (page == null || _pts.Count == 0) return;

        if (_hasTail)
        {
            Point w = ToWorld(_tail.X, _tail.Y);
            Point last = _pts[_pts.Count - 1];
            double dx = w.X - last.X, dy = w.Y - last.Y;
            double minWorld = 0.05 / page.Zoom;
            if (dx * dx + dy * dy > minWorld * minWorld)
            {
                _pts.Add(w);
                _prs.Add(_tailPressure);
            }
        }

        var stroke = new InkStroke(_pts.ToArray(), _prs.ToArray(), _color, _size) { Z = page.NextZ++ };
        InsertStroke(stroke);
        page.PushEdit(new EditOp(new[] { stroke }, Array.Empty<InkStroke>()));
        _pts.Clear();
        _prs.Clear();
        NotifyChanged();
    }

    // ---- 整笔擦除 ---------------------------------------------------------

    private void BeginErase(Point screen)
    {
        _erased = new List<InkStroke>();
        _eraseLast = ToWorld(screen.X, screen.Y);
        _ring.Offset = new Vector(screen.X, screen.Y);
        _ring.Opacity = 1;
        SetInking(true);
        EraseSegment(_eraseLast, _eraseLast);
    }

    private void EraseTo(Point screen)
    {
        Point w = ToWorld(screen.X, screen.Y);
        EraseSegment(_eraseLast, w);
        _eraseLast = w;
        _ring.Offset = new Vector(screen.X, screen.Y);
    }

    private void EndErase()
    {
        _ring.Opacity = 0;
        SetInking(false);
        List<InkStroke>? erased = _erased;
        _erased = null;
        if (erased != null && erased.Count > 0 && _page != null)
        {
            _page.PushEdit(new EditOp(Array.Empty<InkStroke>(), erased.ToArray()));
            NotifyChanged();
        }
    }

    /// <summary>橡皮从 a 扫到 b（世界坐标）：碰到的笔画整条删除。</summary>
    private void EraseSegment(Point a, Point b)
    {
        InkPage page = _page!;
        double r = EraserRadius / page.Zoom;
        var rect = new Rect(a, b);
        rect.Inflate(r, r);

        _eraseQuery.Clear();
        _eraseHits.Clear();
        page.Query(rect, _eraseQuery);
        foreach (TileNode node in _eraseQuery)
        {
            foreach (InkStroke s in node.Strokes)
            {
                if (s.Bounds.IntersectsWith(rect) && Hits(s, a, b, r)) _eraseHits.Add(s);
            }
        }

        foreach (InkStroke s in _eraseHits)
        {
            DeleteStroke(s);
            _erased!.Add(s);
        }
        FlushDirty();
    }

    private static bool Hits(InkStroke s, Point a, Point b, double radius)
    {
        double reach = radius + s.MaxHalfWidth;
        double reachSq = reach * reach;
        Point[] p = s.Points;
        if (p.Length == 1) return PointSegDistSq(p[0], a, b) <= reachSq;
        for (int i = 0; i < p.Length - 1; i++)
        {
            if (SegSegDistSq(p[i], p[i + 1], a, b) <= reachSq) return true;
        }
        return false;
    }

    private static double PointSegDistSq(Point p, Point a, Point b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double wx = p.X - a.X, wy = p.Y - a.Y;
        double len = vx * vx + vy * vy;
        double t = len > 1e-12 ? (wx * vx + wy * vy) / len : 0;
        if (t < 0) t = 0;
        else if (t > 1) t = 1;
        double dx = wx - t * vx, dy = wy - t * vy;
        return dx * dx + dy * dy;
    }

    private static double SegSegDistSq(Point p1, Point p2, Point q1, Point q2)
    {
        double d1 = Cross(q2.X - q1.X, q2.Y - q1.Y, p1.X - q1.X, p1.Y - q1.Y);
        double d2 = Cross(q2.X - q1.X, q2.Y - q1.Y, p2.X - q1.X, p2.Y - q1.Y);
        double d3 = Cross(p2.X - p1.X, p2.Y - p1.Y, q1.X - p1.X, q1.Y - p1.Y);
        double d4 = Cross(p2.X - p1.X, p2.Y - p1.Y, q2.X - p1.X, q2.Y - p1.Y);
        if (d1 * d2 < 0 && d3 * d4 < 0) return 0;   // 相交

        double m = PointSegDistSq(p1, q1, q2);
        m = Math.Min(m, PointSegDistSq(p2, q1, q2));
        m = Math.Min(m, PointSegDistSq(q1, p1, p2));
        m = Math.Min(m, PointSegDistSq(q2, p1, p2));
        return m;
    }

    private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;

    private static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);

    // =======================================================================
    //  笔输入（UI 线程；湿墨迹已由实时线程画好）
    // =======================================================================

    private bool PenActive => _penDown || _penInRange || Environment.TickCount64 - _lastPenTick < PenCooldownMs;

    private static bool IsTouchDevice(StylusDevice? device)
    {
        TabletDevice? tablet = device?.TabletDevice;
        return tablet != null && tablet.Type == TabletDeviceType.Touch;
    }

    private void RefreshPenTablets()
    {
        var ids = new HashSet<int>();
        try
        {
            foreach (TabletDevice tablet in Tablet.TabletDevices)
            {
                if (tablet.Type == TabletDeviceType.Stylus) ids.Add(tablet.Id);
            }
        }
        catch (Exception)
        {
            // 没有数字化仪或枚举失败：保持空名单（只影响湿墨迹，不影响最终笔画）
        }
        _penTabletIds = ids;
        _wet.SetPenTablets(ids);
    }

    private void NotePen(StylusDevice device)
    {
        _lastPenTick = Environment.TickCount64;
        TabletDevice? tablet = device.TabletDevice;
        if (tablet != null && tablet.Type == TabletDeviceType.Stylus && !_penTabletIds.Contains(tablet.Id))
            RefreshPenTablets();
    }

    /// <summary>
    /// 读取笔身按键。ASUS Pen（MPP 协议）的两个侧键：
    ///   · 前侧键 = 橡皮键：按住时系统把整支笔报告为"橡皮端"（StylusDevice.Inverted），
    ///     个别驱动会改为上报一个独立的按键 —— 两种都当作橡皮（eraser）
    ///   · 后侧键 = 笔身键（BarrelButton，系统里的"右键"）—— 用作套索选择（barrel）
    /// </summary>
    private static void ReadPenButtons(StylusDevice device, out bool barrel, out bool eraser)
    {
        barrel = false;
        eraser = false;
        Guid tipId = StylusPointProperties.TipButton.Id;
        Guid barrelId = StylusPointProperties.BarrelButton.Id;
        foreach (StylusButton button in device.StylusButtons)
        {
            if (button.StylusButtonState != StylusButtonState.Down || button.Guid == tipId) continue;
            if (button.Guid == barrelId) barrel = true;
            else eraser = true;
        }
    }

    private void PenArrived(StylusEventArgs e)
    {
        NotePen(e.StylusDevice);
        _penInRange = true;
        _penInverted = e.Inverted;
        _wet.InkEnabled = _tool == InkTool.Pen && !_penInverted;
        if (Cursor != Cursors.None) Cursor = Cursors.None;   // 笔尖下不显示光标

        // 防误触：笔一靠近，立刻终止正在进行的手指/手掌拖拽。
        StopInertia();
        if (_manipulating && !_manipBlocked)
        {
            _manipBlocked = true;
            // 拖拽才刚开始就来了笔 → 基本可以确定是手掌先着屏，把画布恢复原位。
            if (_page != null && Environment.TickCount64 - _manipStartTick < 500)
            {
                _page.ViewX = _manipViewX;
                _page.ViewY = _manipViewY;
                _page.Zoom = _manipZoom;
                _wet.Zoom = _manipZoom;
                ApplyView();
            }
        }
    }

    protected override void OnPreviewStylusDown(StylusDownEventArgs e)
    {
        // 设备列表变化后（外接屏、旋转等）编号可能重排：发现触摸设备混进笔名单就重新枚举。
        TabletDevice? tablet = e.StylusDevice?.TabletDevice;
        if (tablet != null && tablet.Type == TabletDeviceType.Touch && _penTabletIds.Contains(tablet.Id))
            RefreshPenTablets();
        base.OnPreviewStylusDown(e);
    }

    protected override void OnStylusInRange(StylusEventArgs e)
    {
        base.OnStylusInRange(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        PenArrived(e);
    }

    protected override void OnStylusEnter(StylusEventArgs e)
    {
        base.OnStylusEnter(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        PenArrived(e);
    }

    protected override void OnStylusInAirMove(StylusEventArgs e)
    {
        base.OnStylusInAirMove(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        _penInRange = true;
        _lastPenTick = Environment.TickCount64;

        // 悬停时按下/松开橡皮键：马上同步给湿墨迹渲染器，
        // 保证"按住 = 橡皮、松开 = 立刻恢复写字"不依赖笔先离开再靠近。
        bool inverted = e.Inverted;
        if (inverted != _penInverted)
        {
            _penInverted = inverted;
            _wet.InkEnabled = _tool == InkTool.Pen && !inverted;
        }
    }

    protected override void OnStylusOutOfRange(StylusEventArgs e)
    {
        base.OnStylusOutOfRange(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        PenLeft();
    }

    protected override void OnStylusLeave(StylusEventArgs e)
    {
        base.OnStylusLeave(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        if (!_penDown) PenLeft();
    }

    private void PenLeft()
    {
        _penInRange = false;
        _penInverted = false;
        _lastPenTick = Environment.TickCount64;
        _wet.InkEnabled = _tool == InkTool.Pen;
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        base.OnStylusDown(e);
        if (IsTouchDevice(e.StylusDevice)) return;   // 手指：交给触摸/Manipulation 管线
        e.Handled = true;
        if (_page == null || _penMode != Mode.None) return;

        NotePen(e.StylusDevice);
        StopInertia();
        if (_mouseMode != Mode.None)
        {
            EndMouseAction();
            ReleaseMouseCapture();
        }

        _penDown = true;
        _penInRange = true;
        _penInverted = e.Inverted;

        StylusPointCollection pts = e.GetStylusPoints(this);
        if (pts.Count == 0) { _penDown = false; return; }

        // 这次落笔做什么：
        //   · 擦除 —— 工具栏橡皮，或笔报告为"橡皮端"（Inverted：笔尾橡皮 / 前侧的橡皮键）
        //   · 拖动 —— 落在当前选区上
        //   · 套索 —— 按着笔身侧键（后侧键，BarrelButton），或工具栏选了套索
        //   · 书写 —— 其余情况
        var p0 = new Point(pts[0].X, pts[0].Y);
        ReadPenButtons(e.StylusDevice, out bool barrel, out bool eraserButton);
        barrel |= WetInkRenderer.IsBarrelButtonDown(pts[0]);
        _eraseByButton = _tool != InkTool.Eraser && (e.Inverted || eraserButton);
        Mode mode;
        if (_tool == InkTool.Eraser || e.Inverted || eraserButton) mode = Mode.Erase;
        else if (HitsSelection(p0)) mode = Mode.Move;
        else if (barrel || _tool == InkTool.Lasso) mode = Mode.Lasso;
        else mode = Mode.Ink;

        CaptureStylus();
        if (mode != Mode.Ink && _wet.StrokeActive) _wet.AbortStroke();
        _penMode = mode;

        switch (mode)
        {
            case Mode.Erase:
                ClearSelection();
                BeginErase(p0);
                for (int i = 1; i < pts.Count; i++) EraseTo(new Point(pts[i].X, pts[i].Y));
                break;
            case Mode.Move:
                BeginMove(p0);
                MoveTo(new Point(pts[pts.Count - 1].X, pts[pts.Count - 1].Y));
                break;
            case Mode.Lasso:
                BeginLasso(p0);
                for (int i = 1; i < pts.Count; i++) LassoTo(new Point(pts[i].X, pts[i].Y));
                break;
            default:
                ClearSelection();
                BeginStroke();
                for (int i = 0; i < pts.Count; i++) AddStrokePoint(pts[i].X, pts[i].Y, pts[i].PressureFactor);
                break;
        }
    }

    /// <summary>把笔的后续数据包按当前模式处理（擦除 / 套索 / 拖动）。</summary>
    private void FeedPen(StylusPointCollection pts)
    {
        if (pts.Count == 0) return;
        switch (_penMode)
        {
            case Mode.Erase:
                for (int i = 0; i < pts.Count; i++) EraseTo(new Point(pts[i].X, pts[i].Y));
                break;
            case Mode.Lasso:
                for (int i = 0; i < pts.Count; i++) LassoTo(new Point(pts[i].X, pts[i].Y));
                break;
            case Mode.Move:
                MoveTo(new Point(pts[pts.Count - 1].X, pts[pts.Count - 1].Y));
                break;
        }
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        base.OnStylusMove(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        e.Handled = true;
        _lastPenTick = Environment.TickCount64;
        if (_penMode == Mode.None || _page == null) return;

        StylusPointCollection pts = e.GetStylusPoints(this);
        if (pts.Count == 0) return;

        if (_penMode == Mode.Ink)
        {
            ReadPenButtons(e.StylusDevice, out bool barrel, out bool eraserButton);
            if (e.Inverted || eraserButton)
            {
                SwitchInkToErase(new Point(pts[0].X, pts[0].Y));
            }
            else if (barrel || WetInkRenderer.IsBarrelButtonDown(pts[pts.Count - 1]))
            {
                SwitchInkToLasso(new Point(pts[0].X, pts[0].Y));
            }
            else
            {
                for (int i = 0; i < pts.Count; i++) AddStrokePoint(pts[i].X, pts[i].Y, pts[i].PressureFactor);
                return;
            }
        }
        else if (_penMode == Mode.Erase && _eraseByButton)
        {
            // 擦到一半松开了橡皮键：立刻停止擦除。这次接触剩下的部分什么也不做，
            // 抬笔后再落笔就是正常书写（避免松键和抬笔的先后差几毫秒时留下一小截墨迹）。
            ReadPenButtons(e.StylusDevice, out _, out bool eraserButton);
            if (!e.Inverted && !eraserButton)
            {
                EndErase();
                _penMode = Mode.Idle;
                return;
            }
        }

        FeedPen(pts);
    }

    protected override void OnStylusButtonDown(StylusButtonEventArgs e)
    {
        base.OnStylusButtonDown(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        if (_penMode != Mode.Ink) return;
        Guid id = e.StylusButton.Guid;
        if (id == StylusPointProperties.TipButton.Id) return;

        // 书写途中按下后侧键：改为画套索；按下前侧（橡皮）键：改为擦除。
        Point p = e.GetPosition(this);
        if (id == StylusPointProperties.BarrelButton.Id) SwitchInkToLasso(p);
        else SwitchInkToErase(p);
    }

    private void SwitchInkToErase(Point screen)
    {
        if (_pts.Count <= 8) CancelStroke();
        else EndStroke();
        _wet.AbortStroke();
        _penMode = Mode.Erase;
        _eraseByButton = true;
        ClearSelection();
        BeginErase(screen);
    }

    private void SwitchInkToLasso(Point screen)
    {
        // 侧键往往比笔尖晚按下几毫秒：刚起头的那一小截墨迹直接丢掉，已经写了一段的才保留。
        if (_pts.Count <= 8) CancelStroke();
        else EndStroke();
        _wet.AbortStroke();
        _penMode = Mode.Lasso;
        BeginLasso(screen);
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        base.OnStylusUp(e);
        if (IsTouchDevice(e.StylusDevice)) return;
        e.Handled = true;
        _lastPenTick = Environment.TickCount64;
        if (_penMode == Mode.None) { _penDown = false; return; }

        StylusPointCollection pts = e.GetStylusPoints(this);
        if (_page != null)
        {
            if (_penMode == Mode.Ink)
            {
                for (int i = 0; i < pts.Count; i++) AddStrokePoint(pts[i].X, pts[i].Y, pts[i].PressureFactor);
            }
            else
            {
                FeedPen(pts);
            }
        }

        EndPenContact();
        ReleaseStylusCapture();
    }

    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        base.OnLostStylusCapture(e);
        if (_penMode != Mode.None) EndPenContact();
    }

    private void EndPenContact()
    {
        Mode mode = _penMode;
        _penMode = Mode.None;
        _penDown = false;
        _lastPenTick = Environment.TickCount64;
        EndAction(mode);
    }

    private void EndAction(Mode mode)
    {
        switch (mode)
        {
            case Mode.Ink: EndStroke(); break;
            case Mode.Erase: EndErase(); break;
            case Mode.Lasso: EndLasso(); break;
            case Mode.Move: EndMove(); break;
        }
    }

    // =======================================================================
    //  触摸：单指平移、双指缩放、手掌屏蔽
    // =======================================================================

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        int id = e.TouchDevice.Id;
        _rejectedTouches.Remove(id);
        StopInertia();   // 手指按住即停

        Rect contact = e.GetTouchPoint(this).Bounds;
        bool palm = contact.Width > PalmSize || contact.Height > PalmSize;

        // 笔在屏幕附近（悬停/书写/刚离开）时，所有触点一律丢弃；大面积触点视为手掌。
        if (PenActive || palm || _mouseMode != Mode.None)
        {
            _rejectedTouches.Add(id);
            e.Handled = true;    // 标记已处理 → 不会进入 Manipulation，也不会被提升为鼠标事件
            return;
        }
        base.OnPreviewTouchDown(e);
    }

    protected override void OnPreviewTouchMove(TouchEventArgs e)
    {
        if (_rejectedTouches.Contains(e.TouchDevice.Id))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewTouchMove(e);
    }

    protected override void OnPreviewTouchUp(TouchEventArgs e)
    {
        if (_rejectedTouches.Remove(e.TouchDevice.Id))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewTouchUp(e);
    }

    protected override void OnManipulationStarting(ManipulationStartingEventArgs e)
    {
        e.ManipulationContainer = this;
        e.Mode = ManipulationModes.Translate | ManipulationModes.Scale;
        e.Handled = true;
        base.OnManipulationStarting(e);
    }

    protected override void OnManipulationStarted(ManipulationStartedEventArgs e)
    {
        StopInertia();
        _manipulating = true;
        _manipBlocked = PenActive || Busy || _page == null;
        _manipStartTick = Environment.TickCount64;
        if (_page != null)
        {
            _manipViewX = _page.ViewX;
            _manipViewY = _page.ViewY;
            _manipZoom = _page.Zoom;
        }
        e.Handled = true;
        base.OnManipulationStarted(e);
    }

    protected override void OnManipulationDelta(ManipulationDeltaEventArgs e)
    {
        e.Handled = true;
        if (_page == null || _manipBlocked || e.IsInertial || Busy)
        {
            e.Complete();
            return;
        }

        ManipulationDelta delta = e.DeltaManipulation;
        // 单指：只有 Translation；双指：Translation + Scale（以两指中心为锚点无级缩放）
        ApplyGesture(e.ManipulationOrigin, delta.Translation, delta.Scale.X);
    }

    protected override void OnManipulationInertiaStarting(ManipulationInertiaStartingEventArgs e)
    {
        // 不用 WPF 内置的惯性（定时器驱动、不跟刷新率），改用自己按帧同步的惯性。
        Vector velocity = e.InitialVelocities.LinearVelocity;
        e.TranslationBehavior.DesiredDeceleration = 10.0;
        e.ExpansionBehavior.DesiredDeceleration = 10.0;
        e.RotationBehavior.DesiredDeceleration = 10.0;
        e.Handled = true;
        if (!_manipBlocked && !PenActive && !Busy) StartInertia(velocity);
    }

    protected override void OnManipulationCompleted(ManipulationCompletedEventArgs e)
    {
        _manipulating = false;
        _manipBlocked = false;
        e.Handled = true;
        base.OnManipulationCompleted(e);
    }

    // =======================================================================
    //  鼠标 / 触控板（没有笔时的备用输入；由笔或触摸"提升"来的鼠标事件一律忽略）
    // =======================================================================

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.StylusDevice != null) return;
        if (_page == null || Busy) return;

        StopInertia();
        Point p = e.GetPosition(this);
        if (e.ChangedButton == MouseButton.Left)
        {
            if (_tool == InkTool.Eraser)
            {
                ClearSelection();
                _mouseMode = Mode.Erase;
                BeginErase(p);
            }
            else if (HitsSelection(p))
            {
                _mouseMode = Mode.Move;
                BeginMove(p);
            }
            else if (_tool == InkTool.Lasso)
            {
                _mouseMode = Mode.Lasso;
                BeginLasso(p);
            }
            else
            {
                ClearSelection();
                _mouseMode = Mode.Ink;
                BeginStroke();
                AddStrokePoint(p.X, p.Y, 0.5f);
            }
        }
        else if (e.ChangedButton == MouseButton.Right)
        {
            ClearSelection();
            _mouseMode = Mode.Erase;
            BeginErase(p);
        }
        else if (e.ChangedButton == MouseButton.Middle)
        {
            _mouseMode = Mode.Pan;
            _panLast = p;
        }
        else
        {
            return;
        }

        _mouseButton = e.ChangedButton;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.StylusDevice != null) return;
        if (Cursor != Cursors.Cross) Cursor = Cursors.Cross;
        if (_mouseMode == Mode.None || _page == null) return;

        Point p = e.GetPosition(this);
        switch (_mouseMode)
        {
            case Mode.Ink:
                AddStrokePoint(p.X, p.Y, 0.5f);
                break;
            case Mode.Erase:
                EraseTo(p);
                break;
            case Mode.Lasso:
                LassoTo(p);
                break;
            case Mode.Move:
                MoveTo(p);
                break;
            case Mode.Pan:
                PanBy(p.X - _panLast.X, p.Y - _panLast.Y);
                _panLast = p;
                break;
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.StylusDevice != null) return;
        if (_mouseMode == Mode.None || e.ChangedButton != _mouseButton) return;

        if (_mouseMode == Mode.Ink && _page != null)
        {
            Point p = e.GetPosition(this);
            AddStrokePoint(p.X, p.Y, 0.5f);
        }
        EndMouseAction();
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_mouseMode != Mode.None) EndMouseAction();
    }

    private void EndMouseAction()
    {
        Mode mode = _mouseMode;
        _mouseMode = Mode.None;
        EndAction(mode);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_page == null || Busy) return;
        StopInertia();

        ModifierKeys mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Control) != 0)
            ZoomAt(e.GetPosition(this), Math.Pow(1.0016, e.Delta));   // 触控板捏合也走这里
        else if ((mods & ModifierKeys.Shift) != 0)
            PanBy(e.Delta * 0.8, 0);
        else
            PanBy(0, e.Delta * 0.8);
        e.Handled = true;
    }
}
