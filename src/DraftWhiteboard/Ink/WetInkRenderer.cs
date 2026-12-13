using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Input;
using System.Windows.Input.StylusPlugIns;
using System.Windows.Media;

namespace DraftWhiteboard.Ink;

/// <summary>
/// 低延迟"湿墨迹"渲染器。
///
/// WPF 的 StylusPlugIn 在独立的实时笔线程上直接收到数字化仪数据包，
/// DynamicRenderer 再把增量笔迹画到一条专用渲染线程的 HostVisual 上——
/// 整条路径完全绕开 UI 线程，所以即使 UI 线程在忙（布局、保存、GC），
/// 笔尖下的墨迹也照样跟手。
///
/// 这里做了两件事：
/// 1. 手笔分离的第一道闸门：在笔线程上就判定"这个数据包来自笔吗"，
///    手指/手掌的触点根本不会开始湿墨迹。
/// 2. 重写 OnDraw，用和最终笔画完全相同的算法（最小间距过滤 + 压感平滑 +
///    中点二次贝塞尔 + 变宽轮廓）增量绘制，取代默认的折线段渲染。
/// </summary>
public sealed class WetInkRenderer : DynamicRenderer
{
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;

    // 由 UI 线程整体替换（copy-on-write），笔线程只读。
    private volatile HashSet<int> _penTabletIds = new HashSet<int>();
    private volatile bool _inkEnabled = true;
    private volatile bool _strokeActive;
    private double _zoom = 1.0;
    private double _size = 2.8;

    // 以下状态只在 OnDraw 里访问（墨迹渲染线程；鼠标输入时是 UI 线程），用锁兜底。
    private readonly object _drawLock = new object();
    private readonly StrokeTessellator _tess = new StrokeTessellator(0.08);
    private Brush? _strokeBrush;
    private StrokeFilter _filter;
    private int _count;
    private double _px, _py, _pw;   // 上一个已接受的点
    private double _mx, _my, _mw;   // 上一段曲线的终点（中点）
    private double _strokeZoom = 1.0, _strokeSize = 2.8;

    /// <summary>是否允许开始新的湿墨迹（橡皮擦工具、笔尾橡皮时为 false）。</summary>
    public bool InkEnabled
    {
        get => _inkEnabled;
        set => _inkEnabled = value;
    }

    /// <summary>当前这次落笔是否已经启动了湿墨迹。</summary>
    public bool StrokeActive => _strokeActive;

    public double Zoom
    {
        get => Volatile.Read(ref _zoom);
        set => Volatile.Write(ref _zoom, value);
    }

    /// <summary>名义笔宽（世界单位）。屏幕上的宽度 = Size × Zoom × 压感曲线。</summary>
    public double Size
    {
        get => Volatile.Read(ref _size);
        set => Volatile.Write(ref _size, value);
    }

    /// <summary>登记哪些数字化仪是"笔"。不在名单里的设备（触摸屏）一律不出墨。</summary>
    public void SetPenTablets(IEnumerable<int> tabletIds)
    {
        _penTabletIds = new HashSet<int>(tabletIds);
    }

    /// <summary>立刻丢弃正在进行的湿墨迹（例如书写途中按下侧键切换为擦除）。仅 UI 线程调用。</summary>
    public void AbortStroke()
    {
        _strokeActive = false;
        // DynamicRenderer 在 Enabled 变为 false 时会中止所有进行中的笔画。
        Enabled = false;
        Enabled = true;
    }

    protected override void OnStylusDown(RawStylusInput rawStylusInput)
    {
        if (!ShouldInk(rawStylusInput)) return;
        _strokeActive = true;
        base.OnStylusDown(rawStylusInput);
    }

    protected override void OnStylusUp(RawStylusInput rawStylusInput)
    {
        _strokeActive = false;
        base.OnStylusUp(rawStylusInput);
    }

    private bool ShouldInk(RawStylusInput raw)
    {
        if (!_inkEnabled) return false;

        StylusPointCollection pts = raw.GetStylusPoints();

        // 落在当前选区上 = 拖动选中的笔迹，不出墨。
        NoInkRegion? block = _noInk;
        if (block != null && pts.Count > 0 && block.Rect.Contains(pts[0].X, pts[0].Y)) return false;

        // 鼠标输入由 WPF 在 UI 线程上转发给插件；笔/触摸则来自实时笔线程。
        if (Environment.CurrentManagedThreadId == _uiThreadId) return true;

        // 手笔分离：只有来自"笔"类数字化仪的数据包才允许出墨。
        if (!_penTabletIds.Contains(raw.TabletDeviceId)) return false;

        // 按着笔身侧键落笔 = 套索选择，不出墨。
        if (pts.Count > 0 && IsBarrelButtonDown(pts[0])) return false;

        return true;
    }

    private sealed class NoInkRegion
    {
        public readonly System.Windows.Rect Rect;
        public NoInkRegion(System.Windows.Rect rect) => Rect = rect;
    }

    private volatile NoInkRegion? _noInk;

    /// <summary>设置一块"落笔不出墨"的屏幕区域（当前选区）；传 null 取消。UI 线程调用，笔线程读取。</summary>
    public void SetNoInkRegion(System.Windows.Rect? rect)
    {
        _noInk = rect.HasValue ? new NoInkRegion(rect.Value) : null;
    }

    internal static bool IsBarrelButtonDown(StylusPoint p)
    {
        try
        {
            return p.Description.HasProperty(StylusPointProperties.BarrelButton)
                   && p.GetPropertyValue(StylusPointProperties.BarrelButton) != 0;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    protected override void OnDraw(DrawingContext drawingContext, StylusPointCollection stylusPoints,
                                   Geometry geometry, Brush fillBrush)
    {
        // 忽略基类算好的折线几何，改画自己的平滑变宽笔迹。
        lock (_drawLock)
        {
            // DynamicRenderer 为每一笔新建一个冻结的画刷，借它的引用识别"新的一笔"。
            if (!ReferenceEquals(fillBrush, _strokeBrush))
            {
                _strokeBrush = fillBrush;
                _filter = new StrokeFilter(InkMath.MinPointDistance);
                _count = 0;
                _strokeZoom = Zoom;
                _strokeSize = Size;
            }

            StreamGeometry? g = null;
            StreamGeometryContext? ctx = null;

            for (int i = 0; i < stylusPoints.Count; i++)
            {
                StylusPoint sp = stylusPoints[i];
                double x = sp.X, y = sp.Y;
                if (!_filter.Accept(x, y, sp.PressureFactor, out float pressure)) continue;

                double w = InkMath.HalfWidth(_strokeSize, pressure) * _strokeZoom;

                if (ctx == null)
                {
                    g = new StreamGeometry { FillRule = FillRule.Nonzero };
                    ctx = g.Open();
                }

                _tess.Reset();
                if (_count == 0)
                {
                    // 落笔点：先画一个圆点，保证一触即显
                    _tess.Add(x, y, w);
                }
                else if (_count == 1)
                {
                    // P0 → 第一个中点
                    double mx = (_px + x) * 0.5, my = (_py + y) * 0.5, mw = (_pw + w) * 0.5;
                    _tess.Add(_px, _py, _pw);
                    _tess.Add(mx, my, mw);
                    _mx = mx; _my = my; _mw = mw;
                }
                else
                {
                    // 上一个中点 → 新中点，上一个原始点作控制点
                    double mx = (_px + x) * 0.5, my = (_py + y) * 0.5, mw = (_pw + w) * 0.5;
                    _tess.Add(_mx, _my, _mw);
                    _tess.AddQuad(_mx, _my, _mw, _px, _py, _pw, mx, my, mw);
                    _mx = mx; _my = my; _mw = mw;
                }
                _tess.Emit(ctx);

                _px = x; _py = y; _pw = w;
                _count++;
            }

            if (ctx != null && g != null)
            {
                ctx.Close();
                g.Freeze();
                drawingContext.DrawGeometry(fillBrush, null, g);
            }
        }
    }
}
