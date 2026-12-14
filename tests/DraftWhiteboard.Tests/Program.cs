using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DraftWhiteboard.Ink;
using DraftWhiteboard.Storage;

namespace DraftWhiteboard.Tests;

// 仅使用 .NET 和 WPF，在独立临时目录和不可见的本地窗口里测试。
internal static partial class Program
{
    private static int _checks;

    [STAThread]
    public static void Main(string[] args)
    {
        string folder = Directory.CreateTempSubdirectory("DraftWhiteboard-tests-").FullName;
        Environment.SetEnvironmentVariable("WHITEBOARD_DATA", folder);
        try
        {
            Shapes();
            Gestures();
            using var source = new HwndSource(new HwndSourceParameters("Ink tests", 800, 600)
            {
                WindowStyle = unchecked((int)0x80000000) // WS_POPUP, without WS_VISIBLE
            });
            var surface = new InkSurface();
            source.RootVisual = surface;
            surface.Measure(new Size(800, 600));
            surface.Arrange(new Rect(0, 0, 800, 600));
            surface.SetPage(new InkPage("touch"));
            Pump(50);
            TouchInput(surface, source);
            HoldAndSave(surface, folder);
            ImageTests(surface, source, Path.Combine(folder, "images"));
            Stress(surface);
            if (args.Contains("--soak")) Soak(surface, source);
            Console.WriteLine($"PASS  {_checks} checks");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new InvalidOperationException(message);
    }

    private static Point[] Trace(params Point[] vertices)
    {
        var points = new List<Point>();
        for (int i = 1; i < vertices.Length; i++)
            for (int j = 0; j < 24; j++)
                points.Add(vertices[i - 1] + (vertices[i] - vertices[i - 1]) * (j / 24.0));
        points.Add(vertices[^1]);
        return points.ToArray();
    }

    private static Point[] Oval(double a, double b) => Enumerable.Range(0, 100)
        .Select(i => new Point(a * Math.Cos(i * 0.062), b * Math.Sin(i * 0.062))).ToArray();

    private static readonly Point[] Square = Trace(new(42, 0), new(101, 3), new(98, 96),
        new(1, 99), new(-2, 0), new(38, -1));

    private static void Shapes()
    {
        var triangle = Trace(new(0, 0), new(100, 1), new(48, 85), new(-1, 4));
        var rectangle = Trace(new(0, 0), new(176, -2), new(181, 71), new(2, 74), new(3, 5));
        var line = Trace(new(0, 0), new(40, 2), new(150, 4));
        var circle = Oval(74, 72);
        var oval = Oval(103, 48);
        var rnd = new Random(421);
        foreach (double zoom in new[] { 0.1, 0.75, 1, 3, 8 })
        foreach (double rotation in new[] { 0, 0.42, 0.785, 1.61 })
        foreach (Point[] source in new[] { triangle, Square, rectangle, circle, oval, line })
        {
            var input = source.Select(p =>
            {
                double x = p.X + rnd.NextDouble() * 2 - 1, y = p.Y + rnd.NextDouble() * 2 - 1;
                return new Point(123456 + (x * Math.Cos(rotation) - y * Math.Sin(rotation)) / zoom,
                                -345678 + (x * Math.Sin(rotation) + y * Math.Cos(rotation)) / zoom);
            }).ToArray();
            if (zoom > 1) Array.Reverse(input);
            var result = ShapeRecognizer.Fit(input, input.Length, zoom);
            string info = $"samples={source.Length} zoom={zoom} rotation={rotation}";
            Check(result != null, "recognition " + info);
            var fit = result!;
            if (source == line) { Check(fit.Length == 2, "line"); continue; }
            Check(fit[0] == fit[^1], "closed " + info);
            if (source == triangle || source == Square || source == rectangle)
            {
                int sides = source == triangle ? 3 : 4;
                Check(fit.Length == sides * 9 + 1, "corner count " + info);
                Vector a = fit[9] - fit[0], b = fit[18] - fit[9];
                if (sides == 4) Check(Math.Abs(a * b) < 1e-5, "right angle");
                Check((Math.Abs(a.Length - b.Length) < 1e-6) == (source != rectangle), "side lengths");
            }
            else
            {
                var center = new Point(fit.Take(fit.Length - 1).Average(p => p.X),
                                       fit.Take(fit.Length - 1).Average(p => p.Y));
                var radii = fit.Select(p => (p - center).Length);
                Check(fit.Length >= 65 && (radii.Min() / radii.Max() > 0.999) == (source == circle), "radii");
            }
        }
        foreach (var input in new[]
        {
            new[] { new Point(1, 2) }, Oval(6, 6), circle.Take(52).ToArray(), circle.Concat(circle).ToArray(),
            Trace(new(0, 0), new(0, 100), new(45, 100), new(15, 30)),
            Trace(new(0, 0), new(100, 100), new(100, 0), new(0, 100), new(0, 0)),
            Trace(new(0, 0), new(90, 25), new(10, 40), new(80, 80), new(0, 0))
        }) Check(ShapeRecognizer.Fit(input, input.Length, 1) == null, "keep freehand");
    }

    private static void Gestures()
    {
        var touch = new TouchNavigation();
        touch.Begin(1, new Point(0, 0), 0);
        touch.Move(1, new Point(1, 0), 1, out _, out Vector d, out _);
        Check(d == new Vector(1, 0), "first pixel");
        touch.Begin(2, new Point(101, 0), 2);
        Check(!touch.Begin(3, new Point(100, 100), 3), "ignore third finger");
        touch.Move(2, new Point(151, 0), 4, out Point center, out d, out double scale);
        Check(center == new Point(76, 0) && d.X == 25 && scale == 1.5, "pinch");
        Check(touch.End(1, 5) == default && touch.Active, "no inertia on pinch");
        touch.Move(2, new Point(156, 0), 7, out _, out d, out scale);
        Check(d.X == 5 && scale == 1, "continuous transition to one finger");
        Check(touch.End(2, 300) == default && !touch.Active, "no inertia after pause");
        touch.Begin(1, new Point(0, 0), 0);
        for (int i = 1; i <= 120; i++)
            touch.Move(1, new Point(i * 4, 0), i * 4, out _, out _, out _);
        Check(touch.End(1, 480).X == 1, "fling velocity");
    }

    private sealed class Finger : TouchDevice
    {
        private Point _point;
        private TouchAction _action;
        public Finger(int id, PresentationSource source) : base(id)
        {
            SetActiveSource(source);
            Activate();
        }

        public override TouchPoint GetTouchPoint(IInputElement? relativeTo) =>
            new(this, _point, new Rect(_point, new Size(10, 10)), _action);
        public override TouchPointCollection GetIntermediateTouchPoints(IInputElement? relativeTo) => new();

        public void Send(InkSurface surface, TouchAction action, double x, double y)
        {
            _point = new Point(x, y);
            _action = action;
            var args = new TouchEventArgs(this, Environment.TickCount)
            {
                RoutedEvent = action == TouchAction.Down ? UIElement.PreviewTouchDownEvent :
                    action == TouchAction.Move ? UIElement.PreviewTouchMoveEvent : UIElement.PreviewTouchUpEvent
            };
            surface.RaiseEvent(args);
            if (action == TouchAction.Up) Deactivate();
        }
    }

    private static void TouchInput(InkSurface surface, PresentationSource source)
    {
        var f1 = new Finger(41, source);
        var f2 = new Finger(42, source);
        f1.Send(surface, TouchAction.Down, 100, 90);
        f1.Send(surface, TouchAction.Move, 101, 95);
        InkPage page = surface.Page!;
        Check(page.ViewX == -1 && page.ViewY == -5, "direct WPF touch pan");
        f2.Send(surface, TouchAction.Down, 201, 95);
        f2.Send(surface, TouchAction.Move, 301, 95);
        Check(page.Zoom == 2 && page.ViewX + 101 / page.Zoom == 100, "stationary finger stays anchored");
        f1.Send(surface, TouchAction.Up, 101, 95);
        double x = page.ViewX;
        f2.Send(surface, TouchAction.Move, 303, 95);
        Check(page.ViewX == x - 1, "second finger continues dragging");
        f2.Send(surface, TouchAction.Up, 303, 95);
        Check(page.StrokeCount == 0 && f1.Captured == null && f2.Captured == null, "touch does not draw");
    }

    private static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void HoldAndSave(InkSurface surface, string folder)
    {
        var store = new NotebookStore(folder);
        store.Load();
        var page = store.Pages[0];
        surface.SetPage(page);
        surface.PenColor = Colors.RoyalBlue;
        // 在控件的输入边界模拟同一次持续接触，不向桌面发送鼠标或笔事件。
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var mode = typeof(InkSurface).GetField("_mouseMode", flags)!;
        void Call(string method, params object[] args) =>
            typeof(InkSurface).GetMethod(method, flags)!.Invoke(surface, args);
        void Draw()
        {
            mode.SetValue(surface, Enum.Parse(mode.FieldType, "Ink"));
            Call("BeginStroke");
            foreach (var p in Square) Call("AddStrokePoint", p.X, p.Y, 0.5f);
        }
        Draw();
        Call("EndMouseAction");
        Check(page.Snapshot().Single().Points.Length == Square.Length, "early release preserves ink");
        surface.Undo();
        Draw();
        Pump(1300);
        Call("AddStrokePoint", 44.0, 0.0, 0.5f);
        Pump(950);
        Check(page.StrokeCount == 0, "movement resets hold");
        Call("AddStrokePoint", 45.0, 0.0, 0.5f);
        Pump(1250);
        Check(page.StrokeCount == 1, "shape visible while held despite slight jitter");
        Call("EndMouseAction");
        var shape = page.Snapshot().Single();
        Check(shape.Points.Length == 37 && shape.Color == Colors.RoyalBlue, "one standard square");
        surface.Undo();
        Check(page.StrokeCount == 0, "single undo");
        surface.Redo();
        store.Flush();
        var reopened = new NotebookStore(folder);
        reopened.Load();
        reopened.EnsureLoaded(reopened.Pages[0]);
        var saved = reopened.Pages[0].Snapshot().Single();
        Check(saved.Points.Length == 37 && saved.Points[0] == saved.Points[^1], "ISF round trip");
    }

    private static void Stress(InkSurface surface)
    {
        var page = new InkPage("stress");
        surface.SetPage(page);
        surface.AddRandomStrokes(30000);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 12000; i++)
        {
            surface.ScrollHorizontal(i % 400 < 200 ? -13 : 13);
            if (i % 100 == 0) surface.ZoomBy(i % 1600 < 800 ? 1.25 : 0.8);
        }
        Console.WriteLine($"30k strokes, 12k pan + 120 zoom inputs in {sw.Elapsed.TotalMilliseconds:F1} ms");
        surface.SetPage(new InkPage("empty"));
        Pump(400);
        Check(((ContainerVisual)VisualTreeHelper.GetChild(surface, 0)).Children.Count == 0, "stale tiles after page switch");
        surface.SetPage(page);
        Pump(600);
        Check(((ContainerVisual)VisualTreeHelper.GetChild(surface, 0)).Children.Count > 0, "rebuilding the original page");

        var before = page.Snapshot();
        var batch = before.Where((_, i) => i % 2 == 0).ToArray();
        page.PushEdit(new EditOp(batch, Array.Empty<InkStroke>()));
        surface.Undo();
        Check(page.StrokeCount == 15000 && batch.All(s => s.Owner == null), "large batch undo");
        surface.Redo();
        Check(page.Snapshot().SequenceEqual(before), "z order after batch redo");
        surface.Undo();
        surface.Redo();
        Pump(500);
        Check(page.Snapshot().SequenceEqual(before), "edits during rasterization");
    }

    private static void Soak(InkSurface surface, HwndSource source)
    {
        var page = surface.Page!;
        var root = (ContainerVisual)VisualTreeHelper.GetChild(surface, 0);
        var all = new List<TileNode>();
        page.Query(new Rect(-100, -100, 10000, 50000), all);
        using var process = Process.GetCurrentProcess();
        int peakTiles = 0, peakJobs = 0;
        long peakPrivate = 0;
        for (int cycle = 0; cycle < 12; cycle++)
        {
            surface.ResetZoom();
            surface.ZoomBy(new[] { 0.25, 0.5, 1, 4 }[cycle % 4]);
            var finger = new Finger(57, source);
            finger.Send(surface, TouchAction.Down, 400, 300);
            for (int frame = 0; frame < 120; frame++)
            {
                double distance = Math.Min(frame + 1, 119 - frame) * 38;
                finger.Send(surface, TouchAction.Move, 400, 300 - distance);
                Pump(10);
                peakTiles = Math.Max(peakTiles, root.Children.Count);
                peakJobs = Math.Max(peakJobs, all.Count(n => n.Rastering));
                if (frame % 8 == 0)
                {
                    process.Refresh();
                    peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                }
            }
            finger.Send(surface, TouchAction.Up, 400, 300);
            surface.FinishInput();
            Pump(350);
            Check(all.All(n => !n.Rastering), "idle workers after pan");
            Check(all.Count(n => n.Visual != null) == root.Children.Count, "no detached visuals retained");
            var visible = new List<TileNode>();
            page.Query(new Rect(page.ViewX, page.ViewY, 800 / page.Zoom, 600 / page.Zoom), visible);
            Check(visible.Count > 0 && visible.All(n => n.Image != null || n.Vector), "no missing tiles");
            process.Refresh();
            Console.WriteLine($"cycle {cycle + 1}: zoom {page.Zoom}, {root.Children.Count} tiles, " +
                $"{process.PrivateMemorySize64 / 1048576} MiB private, {GC.GetTotalMemory(false) / 1048576} MiB managed");
        }
        Check(peakJobs is > 0 and <= 3, "bounded concurrency");
        Console.WriteLine($"peak: {peakTiles} tiles, {peakJobs} jobs, {peakPrivate / 1048576} MiB private");
    }
}
