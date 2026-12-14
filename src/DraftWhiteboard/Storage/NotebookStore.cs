using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DraftWhiteboard.Ink;

namespace DraftWhiteboard.Storage;

/// <summary>
/// 单个笔记文件的本地自动保存（一个文件 = 一个文件夹）。
///   notebook.json   —— 页面顺序、当前页、每页的视口位置/缩放
///   page-{id}.isf   —— 每页一份标准 ISF 墨迹流（Windows Ink 原生格式，带压感）
///   page-{id}.images/ —— 图片原图与独立的 layout.json
///
/// 写盘全部在后台线程进行：UI 线程只负责在停笔约 1.5 秒后拍一个"笔画引用数组"快照
/// （笔画对象不可变），序列化、压缩、落盘都不占用书写线程。
/// 文件先写到 .tmp 再原子替换，断电也不会留下半截文件。
/// </summary>
public sealed class NotebookStore
{
    private sealed class PageMeta
    {
        public string Id { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
        public double Zoom { get; set; } = 1.0;
    }

    private sealed class Meta
    {
        public int Current { get; set; }
        public List<PageMeta> Pages { get; set; } = new List<PageMeta>();
    }

    private readonly string _dir;
    private readonly DispatcherTimer _timer;
    private Task _chain = Task.CompletedTask;
    private bool _metaDirty;

    public List<InkPage> Pages { get; } = new List<InkPage>();
    public int CurrentIndex { get; set; }

    public string Directory => _dir;

    public NotebookStore(string directory)
    {
        _dir = directory;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1500) };
        // 上一轮尚未写完时合并后续修改，避免慢磁盘导致整页快照在内存里排长队。
        _timer.Tick += (_, _) =>
        {
            if (_chain.IsCompleted && !Editing) SaveNow();
        };
    }

    // 拖动选区时笔画暂时离开页面，不能把这一中间状态保存到磁盘。
    public bool Editing { get; set; }

    /// <summary>数据根目录：默认 %LOCALAPPDATA%\DraftWhiteboard，可用环境变量 WHITEBOARD_DATA 覆盖。</summary>
    public static string ResolveDirectory()
    {
        string? custom = Environment.GetEnvironmentVariable("WHITEBOARD_DATA");
        if (!string.IsNullOrWhiteSpace(custom)) return Path.GetFullPath(custom);

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(local, "DraftWhiteboard");

        // 改名之前的版本把笔记存在 %LOCALAPPDATA%\Whiteboard：那里已有笔记就继续原地使用，不搬动任何文件。
        string legacy = Path.Combine(local, "Whiteboard");
        if (!System.IO.Directory.Exists(root) && File.Exists(Path.Combine(legacy, "library.json"))) return legacy;
        return root;
    }

    private string MetaPath => Path.Combine(_dir, "notebook.json");
    private string PagePath(string id) => Path.Combine(_dir, "page-" + id + ".isf");
    private string ImageDirectory(string id) => Path.Combine(_dir, "page-" + id + ".images");

    internal static IEnumerable<string> SavedPages(string directory) =>
        System.IO.Directory.EnumerateFileSystemEntries(directory, "page-*")
            .Where(path => (path.EndsWith(".isf", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) ||
                           (path.EndsWith(".images", StringComparison.OrdinalIgnoreCase) &&
                            File.Exists(Path.Combine(path, "layout.json"))));

    // ---------------------------------------------------------------- 载入

    public void Load()
    {
        System.IO.Directory.CreateDirectory(_dir);

        Meta? meta = null;
        try
        {
            if (File.Exists(MetaPath))
                meta = JsonSerializer.Deserialize<Meta>(File.ReadAllText(MetaPath));
        }
        catch (Exception ex)
        {
            Log("notebook.json unreadable: " + ex.Message);
        }

        if (meta == null || meta.Pages.Count == 0)
        {
            // 索引丢失时也要找回只有图片的页面。
            meta ??= new Meta();
            meta.Pages.Clear();
            foreach (string file in SavedPages(_dir).OrderBy(File.GetCreationTimeUtc))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                meta.Pages.Add(new PageMeta { Id = name.Substring("page-".Length) });
            }
        }

        foreach (PageMeta pm in meta.Pages)
        {
            if (string.IsNullOrWhiteSpace(pm.Id) || pm.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Pages.Any(p => p.Id == pm.Id)) continue;
            var page = new InkPage(pm.Id)
            {
                ViewX = Finite(pm.X),
                ViewY = Finite(pm.Y),
                Zoom = Math.Clamp(Finite(pm.Zoom, 1.0), InkSurface.MinZoom, InkSurface.MaxZoom)
            };
            Pages.Add(page);
        }

        if (Pages.Count == 0)
        {
            Pages.Add(new InkPage(NewId()) { Loaded = true });
            _metaDirty = true;
        }

        CurrentIndex = Math.Clamp(meta.Current, 0, Pages.Count - 1);
        StartLoading(Pages[CurrentIndex]);
    }

    private void StartLoading(InkPage page)
    {
        if (page.Loaded || page.LoadTask != null) return;
        string path = PagePath(page.Id);
        string images = ImageDirectory(page.Id);
        page.LoadTask = Task.Run(() => (ReadIsf(path), ReadImages(images)));
    }

    /// <summary>确保该页的笔迹已进入内存索引（UI 线程调用）。</summary>
    public void EnsureLoaded(InkPage page)
    {
        // 只预读相邻页，不让大笔记本的所有页面同时解码并长驻内存。
        StartLoading(page);
        int index = Pages.IndexOf(page);
        if (index > 0) StartLoading(Pages[index - 1]);
        if (index >= 0 && index + 1 < Pages.Count) StartLoading(Pages[index + 1]);
        if (page.Loaded) return;
        var (strokes, images) = page.LoadTask!.GetAwaiter().GetResult();
        page.LoadTask = null;
        page.Images.AddRange(images);
        foreach (InkStroke s in strokes)
        {
            s.Z = page.NextZ++;
            page.Add(s, out _);
        }
        page.Loaded = true;
    }

    /// <summary>在 index 处插入一页空白页。</summary>
    public InkPage InsertPage(int index)
    {
        var page = new InkPage(NewId()) { Loaded = true };
        Pages.Insert(Math.Clamp(index, 0, Pages.Count), page);
        MarkMetaDirty();
        return page;
    }

    private static string NewId() => Guid.NewGuid().ToString("N").Substring(0, 10);

    // ---------------------------------------------------------------- 保存

    /// <summary>有页面笔迹变了（page.Dirty 已由画布置位）：重新开始倒计时。</summary>
    public void MarkDirty()
    {
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>页码、视口、工具设置变了。</summary>
    public void MarkMetaDirty()
    {
        _metaDirty = true;
        _timer.Stop();
        _timer.Start();
    }

    private void SaveNow()
    {
        _timer.Stop();

        foreach (InkPage page in Pages)
        {
            if (!page.Loaded) continue;
            if (page.Dirty)
            {
                page.Dirty = false;
                InkStroke[] snapshot = page.Snapshot(sort: false);
                string path = PagePath(page.Id);
                Enqueue(() => WriteIsf(path, snapshot));
            }
            if (page.ImagesDirty)
            {
                page.ImagesDirty = false;
                PageImage[] images = page.Images.ToArray();
                Guid[] removed = page.RemovedImages.ToArray();
                page.RemovedImages.Clear();
                string directory = ImageDirectory(page.Id);
                Enqueue(() => WriteImages(directory, images, removed));
            }
        }

        if (_metaDirty)
        {
            _metaDirty = false;
            var meta = new Meta
            {
                Current = CurrentIndex,
                Pages = Pages.Select(p => new PageMeta { Id = p.Id, X = p.ViewX, Y = p.ViewY, Zoom = p.Zoom }).ToList()
            };
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(meta, new JsonSerializerOptions { WriteIndented = true });
            string path = MetaPath;
            Enqueue(() => WriteAtomic(path, stream => stream.Write(json, 0, json.Length)));
        }
    }

    /// <summary>立即保存并等待写盘完成（关闭窗口时调用）。</summary>
    public void Flush()
    {
        _metaDirty = true;
        SaveNow();
        try
        {
            _chain.Wait(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            Log("flush failed: " + ex.Message);
        }
    }

    /// <summary>放弃尚未保存的改动并等待已排队的写盘结束（删除该文件前调用）。</summary>
    public void Abandon()
    {
        _timer.Stop();
        _metaDirty = false;
        foreach (InkPage page in Pages) page.Dirty = page.ImagesDirty = false;
        try
        {
            _chain.Wait(TimeSpan.FromSeconds(30));
            foreach (InkPage page in Pages) page.LoadTask?.Wait(TimeSpan.FromSeconds(30));
        }
        catch (Exception)
        {
            // 忽略
        }
    }

    // 所有写盘操作串成一条链：同一文件永远不会被两个线程同时写。
    private void Enqueue(Action work)
    {
        _chain = _chain.ContinueWith(_ =>
        {
            Thread current = Thread.CurrentThread;
            ThreadPriority old = current.Priority;
            try
            {
                current.Priority = ThreadPriority.BelowNormal;   // 不和书写抢 CPU
                work();
            }
            catch (Exception ex)
            {
                Log("save failed: " + ex);
            }
            finally
            {
                current.Priority = old;
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    // ---------------------------------------------------------------- 图片读写（任意线程）

    private sealed record Placement(Guid Id, double X, double Y, double Width);

    private static void WriteImages(string directory, PageImage[] images, Guid[] removed)
    {
        string layout = Path.Combine(directory, "layout.json");
        var placements = new List<Placement>(images.Length);
        foreach (PageImage image in images)
        {
            Rect r = image.Bounds;
            placements.Add(new Placement(image.Id, r.X, r.Y, r.Width));
            string path = Path.Combine(directory, $"{image.Id:N}.png");
            if (File.Exists(path)) continue;
            WriteAtomic(path, stream =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image.Bitmap));
                encoder.Save(stream);
            });
        }

        // 原图先落盘，移动/缩放只替换布局。布局提交成功后才清理已删除的原图。
        if (placements.Count > 0)
            WriteAtomic(layout, stream => JsonSerializer.Serialize(stream, placements));
        else if (File.Exists(layout))
            File.Delete(layout);

        // 只清理显式删除的图片，单张图片加载失败时保留其原始文件。
        foreach (Guid id in removed)
        {
            string path = Path.Combine(directory, $"{id:N}.png");
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static PageImage[] ReadImages(string directory)
    {
        string layout = Path.Combine(directory, "layout.json");
        if (!File.Exists(layout)) return Array.Empty<PageImage>();
        var images = new List<PageImage>();
        try
        {
            using FileStream stream = File.OpenRead(layout);
            foreach (Placement p in JsonSerializer.Deserialize<Placement[]>(stream) ?? [])
            {
                if (p == null || !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                    !double.IsFinite(p.Width) || p.Width <= 0) continue;
                string path = Path.Combine(directory, $"{p.Id:N}.png");
                try
                {
                    using FileStream file = File.OpenRead(path);
                    BitmapSource bitmap = ImageReader.Decode(file);
                    var bounds = new Rect(p.X, p.Y, p.Width, p.Width * bitmap.PixelHeight / bitmap.PixelWidth);
                    images.Add(new PageImage(p.Id, bitmap, bounds));
                }
                catch (Exception ex) { Log("cannot read " + path + ": " + ex.Message); }
            }
        }
        catch (Exception ex) { Log("cannot read " + layout + ": " + ex.Message); }
        return images.ToArray();
    }

    // ---------------------------------------------------------------- ISF 读写（任意线程）

    private static void WriteIsf(string path, InkStroke[] strokes)
    {
        if (strokes.Length == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        InkPage.SortByZ(strokes);
        var attrCache = new Dictionary<(Color, double), DrawingAttributes>();
        var list = new List<Stroke>(strokes.Length);
        foreach (InkStroke s in strokes)
        {
            var points = new StylusPointCollection(s.Points.Length);
            for (int i = 0; i < s.Points.Length; i++)
            {
                float p = s.Pressures[i];
                if (!(p >= 0f)) p = 0f;
                else if (p > 1f) p = 1f;
                points.Add(new StylusPoint(s.Points[i].X, s.Points[i].Y, p));
            }

            if (!attrCache.TryGetValue((s.Color, s.Size), out DrawingAttributes? da))
            {
                da = new DrawingAttributes
                {
                    Color = s.Color,
                    Width = s.Size,
                    Height = s.Size,
                    StylusTip = StylusTip.Ellipse,
                    FitToCurve = false,
                    IgnorePressure = false
                };
                attrCache[(s.Color, s.Size)] = da;
            }
            list.Add(new Stroke(points, da));
        }

        var collection = new StrokeCollection(list);
        WriteAtomic(path, stream => collection.Save(stream));
    }

    private static InkStroke[] ReadIsf(string path)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<InkStroke>();

            StrokeCollection collection;
            using (FileStream fs = File.OpenRead(path))
                collection = new StrokeCollection(fs);

            var result = new List<InkStroke>(collection.Count);
            foreach (Stroke stroke in collection)
            {
                StylusPointCollection sp = stroke.StylusPoints;
                int n = sp.Count;
                if (n == 0) continue;
                var pts = new Point[n];
                var prs = new float[n];
                for (int i = 0; i < n; i++)
                {
                    StylusPoint p = sp[i];
                    pts[i] = new Point(p.X, p.Y);
                    prs[i] = p.PressureFactor;
                }
                DrawingAttributes da = stroke.DrawingAttributes;
                result.Add(new InkStroke(pts, prs, da.Color, da.Width));
            }
            return result.ToArray();
        }
        catch (Exception ex)
        {
            Log("cannot read " + path + ": " + ex.Message);
            try
            {
                // 留一份损坏文件的备份，避免被后续保存覆盖。
                File.Move(path, path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), true);
            }
            catch (Exception)
            {
                // 忽略
            }
            return Array.Empty<InkStroke>();
        }
    }

    private static void WriteAtomic(string path, Action<Stream> write)
    {
        string? folder = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(folder)) System.IO.Directory.CreateDirectory(folder);
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            write(fs);
            fs.Flush(true);
        }
        File.Move(tmp, path, true);
    }

    private static double Finite(double v, double fallback = 0) => double.IsFinite(v) ? v : fallback;

    private static void Log(string message)
    {
        try
        {
            string file = Path.Combine(ResolveDirectory(), "whiteboard.log");
            File.AppendAllText(file, DateTime.Now.ToString("s", CultureInfo.InvariantCulture) + "  " + message + Environment.NewLine);
        }
        catch (Exception)
        {
            // 日志失败不影响使用
        }
    }
}
