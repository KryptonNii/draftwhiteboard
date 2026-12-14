using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DraftWhiteboard.Ink;
using DraftWhiteboard.Storage;

namespace DraftWhiteboard.Tests;

internal static partial class Program
{
    private const uint Blue = 0xff2244dd;

    private static uint Pixel(BitmapSource image, int x, int y)
    {
        var pixel = new uint[1];
        image.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel[0];
    }

    private static BitmapSource Render(FrameworkElement element)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight,
                                            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        return bitmap;
    }

    private static BitmapSource ReadClipboardImage(string folder)
    {
        // 使用内存中的 WPF 数据对象，不读写用户的剪贴板。
        var bitmap = BitmapSource.Create(400, 200, 96, 96, PixelFormats.Bgra32, null,
                                         Enumerable.Repeat(Blue, 400 * 200).ToArray(), 400 * 4);
        var data = new DataObject();
        data.SetImage(bitmap);
        var result = ImageReader.ReadClipboard(data)!;
        Check(result.IsFrozen && Pixel(result, 0, 0) == Blue, "Windows bitmap clipboard");
        var reserved = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new[] { 0x002244dd }, 4);
        var windows = new DataObject(DataFormats.Bitmap, reserved);
        Check(ImageReader.ReadClipboard(windows)?.Format == PixelFormats.Bgr32, "reserved alpha on Windows bitmap");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        var encoded = new DataObject("PNG", png);
        result = ImageReader.ReadClipboard(encoded)!;
        Check(result.IsFrozen && Pixel(result, 0, 0) == Blue && result.PixelWidth == 400, "clipboard PNG");
        data.SetData("PNG", new MemoryStream(new byte[] { 0, 1 }), false);
        Check(ImageReader.ReadClipboard(data)?.PixelWidth == 400, "broken PNG falls back to bitmap");
        string path = Path.Combine(folder, "source.png");
        File.WriteAllBytes(path, png.ToArray());
        result = ImageReader.ReadClipboard(new DataObject(DataFormats.FileDrop, new[] { path }))!;
        File.Delete(path);
        Check(Pixel(result, 0, 0) == Blue, "file paste survives source deletion");
        using var photo = new MemoryStream();
        var jpeg = new JpegBitmapEncoder();
        jpeg.Frames.Add(BitmapFrame.Create(bitmap));
        jpeg.Save(photo);
        photo.Position = 0;
        Check(ImageReader.Decode(photo).PixelWidth == 400, "JPEG without EXIF orientation");
        Check(ImageReader.ReadClipboard(new DataObject("just text")) == null, "ignore text");
        return result;
    }

    private static void ImageTests(InkSurface surface, PresentationSource source, string folder)
    {
        var store = new NotebookStore(folder);
        store.Load();
        var bitmap = ReadClipboardImage(folder);
        var page = store.Pages[0];
        page.ViewX = 12300;
        page.ViewY = -3700;
        page.Zoom = 2;
        surface.SetPage(page);
        var view = (page.ViewX, page.ViewY, page.Zoom);
        Point Screen(Point p) => new((p.X - page.ViewX) * page.Zoom, (p.Y - page.ViewY) * page.Zoom);
        Point Center(Rect r) => r.TopLeft + (r.BottomRight - r.TopLeft) / 2;
        Rect Bounds() => page.Images.Single().Bounds;
        void Drag(Point start, Point end)
        {
            var finger = new Finger(51, source);
            finger.Send(surface, TouchAction.Down, start.X, start.Y);
            finger.Send(surface, TouchAction.Move, end.X, end.Y);
            finger.Send(surface, TouchAction.Up, end.X, end.Y);
        }

        Check(surface.PasteImage(bitmap) && surface.HasImageSelection, "paste selects image");
        Rect original = Bounds();
        Point center = Screen(Center(original));
        Check((center - new Point(surface.ActualWidth / 2, surface.ActualHeight / 2)).Length < 1e-6 &&
              original.Width == 2 * original.Height, "paste centered in zoomed viewport");
        Check(Pixel(Render(surface), (int)center.X, (int)center.Y) == Blue, "visible at paste");
        Check(page.ImagesDirty && !page.Dirty && page.StrokeCount == 0, "no ink save on paste");
        surface.Undo();
        Check(!surface.HasSelection && page.Images.Count == 0, "undo paste");
        surface.Redo();
        Check(Bounds() == original && surface.HasImageSelection, "redo paste");

        var offset = new Vector(40, -22);
        Drag(center, center + offset);
        Rect moved = Bounds();
        Check(moved == Rect.Offset(original, offset / page.Zoom), "finger drag uses world units");
        surface.Undo();
        Check(Bounds() == original, "single undo per drag");
        surface.Redo();
        Check(Bounds() == moved, "redo drag");
        store.Flush();
        string directory = Directory.GetDirectories(folder, "*.images").Single();
        string png = Directory.GetFiles(directory, "*.png").Single();
        DateTime savedAt = File.GetLastWriteTimeUtc(png);

        foreach (Point corner in new[] { moved.TopLeft, moved.TopRight, moved.BottomLeft, moved.BottomRight })
        {
            Point anchor = Center(moved) + (Center(moved) - corner);
            double factor = corner.X == moved.Left ? 0.8 : 1.25;
            Point target = anchor + (corner - anchor) * factor;
            Drag(Screen(corner), Screen(target));
            Rect r = Bounds();
            Check((r.TopLeft - new Rect(anchor, target).TopLeft).Length < 1e-6 &&
                  Math.Abs(r.Width - moved.Width * factor) < 1e-6 && r.Width == 2 * r.Height,
                  "resize anchors opposite corner and keeps aspect ratio");
            surface.Undo();
            Check(Bounds() == moved, "undo corner resize");
        }
        center = Screen(Center(moved));
        var a = new Finger(52, source);
        var b = new Finger(53, source);
        a.Send(surface, TouchAction.Down, center.X - 30, center.Y);
        b.Send(surface, TouchAction.Down, center.X + 30, center.Y);
        b.Send(surface, TouchAction.Move, center.X + 60, center.Y);
        a.Send(surface, TouchAction.Up, center.X - 30, center.Y);
        b.Send(surface, TouchAction.Up, center.X + 66, center.Y);
        Rect zoomed = Bounds();
        Check(Math.Abs(zoomed.Width - moved.Width * 1.5) < 1e-6 &&
              (Screen(Center(zoomed)) - center - new Vector(21, 0)).Length < 1e-6, "image pinch then drag");
        Check(view == (page.ViewX, page.ViewY, page.Zoom), "image edits leave viewport unchanged");
        surface.Undo();
        Check(Bounds() == moved, "entire pinch is one undo");
        surface.Redo();
        surface.ResizeSelectedImage(0.8);
        Check(Math.Abs(Bounds().Width / zoomed.Width - 0.8) < 1e-6 &&
              (Center(Bounds()) - Center(zoomed)).Length < 1e-6, "toolbar zoom around center");
        store.Flush();
        Check(File.GetLastWriteTimeUtc(png) == savedAt, "resizing does not reencode PNG");

        Drag(new Point(20, 20), new Point(21, 20));
        Check(!surface.HasSelection, "tap background deselects");
        center = Screen(Center(Bounds()));
        Drag(center, center);
        Check(surface.HasImageSelection, "tap image reselects");
        surface.ClearSelection();
        WriteOnImage(surface, center);
        Check(page.StrokeCount == 1 && !surface.HasSelection, "annotate image");
        Check(Pixel(Render(surface), (int)center.X, (int)center.Y) == 0xff000000, "ink above image");
        surface.Undo();
        Check(page.StrokeCount == 0 && page.Images.Count == 1, "undo annotation keeps image");
        surface.Redo();
        store.Flush();

        Rect savedBounds = Bounds();
        var second = store.InsertPage(1);
        surface.SetPage(second);
        Check(!surface.HasSelection && Pixel(Render(surface), (int)center.X, (int)center.Y) == 0xffffffff,
              "switching pages hides old image");
        surface.PasteImage(bitmap);
        Guid bottomId = second.Images[0].Id;
        surface.PasteImage(bitmap);
        Guid topId = second.Images[1].Id;
        surface.ClearSelection();
        Point middle = new(surface.ActualWidth / 2, surface.ActualHeight / 2);
        Drag(middle, middle);
        surface.DeleteSelection();
        Check(second.Images.Single().Id == bottomId, "tap selects uppermost of overlapping images");
        surface.Undo();
        Check(second.Images[1].Id == topId, "undo restores image layer order");
        surface.ClearSelection();
        surface.ScrollHorizontal(7000);
        Check(Pixel(Render(surface), (int)middle.X, (int)middle.Y) == 0xffffffff, "pan far past images");
        surface.ScrollHorizontal(-7000);
        Check(Pixel(Render(surface), (int)middle.X, (int)middle.Y) == Blue, "images return after viewport rebase");
        for (int i = 0; i < 10; i++)
        {
            surface.SetPage(page);
            surface.SetPage(second);
        }
        Check(second.Images.Count == 2 && page.StrokeCount == 1 && page.Images.Count == 1, "repeated page switches");
        store.Flush();
        var reopened = new NotebookStore(folder);
        reopened.Load();
        reopened.EnsureLoaded(reopened.Pages[0]);
        reopened.EnsureLoaded(reopened.Pages[1]);
        var restored = reopened.Pages[0].Images.Single();
        Check(restored.Bitmap.IsFrozen && Pixel(restored.Bitmap, 50, 80) == Blue &&
              restored.Bounds == savedBounds && reopened.Pages[0].StrokeCount == 1, "image and ink round trip");
        Check(reopened.Pages[1].Images.Select(i => i.Id).SequenceEqual(new[] { bottomId, topId }) &&
              reopened.Pages[1].StrokeCount == 0, "image-only page");
        surface.SetPage(reopened.Pages[0]);
        Drag(center, center);
        surface.DeleteSelection();
        reopened.Flush();
        Check(!File.Exists(png) && surface.Page!.StrokeCount == 1, "delete image only");
        surface.Undo();
        reopened.Flush();
        Check(File.Exists(png) && surface.HasImageSelection, "undo delete restores saved image");
        surface.Redo();
        Check(surface.Page!.Images.Count == 0, "redo delete");
        reopened.Flush();
        File.Delete(Path.Combine(folder, "notebook.json"));
        var recovered = new NotebookStore(folder);
        recovered.Load();
        foreach (var item in recovered.Pages) recovered.EnsureLoaded(item);
        Check(recovered.Pages.Count == 2 && recovered.Pages.Sum(item => item.Images.Count) == 2,
              "recover image-only page without index");
        ImageBarTest(bitmap);
    }

    private static void WriteOnImage(InkSurface surface, Point center)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var mode = typeof(InkSurface).GetField("_mouseMode", flags)!;
        void Call(string method, params object[] args) =>
            typeof(InkSurface).GetMethod(method, flags)!.Invoke(surface, args);
        void MouseStroke(double width)
        {
            mode.SetValue(surface, Enum.Parse(mode.FieldType, "Ink"));
            Call("BeginStroke");
            Call("AddStrokePoint", center.X - width, center.Y, 0.5f);
            Call("AddStrokePoint", center.X + width, center.Y, 0.5f);
            Call("EndMouseAction");
        }
        MouseStroke(0);
        Check(surface.HasImageSelection && surface.Page!.StrokeCount == 0, "mouse click selects without dot");
        surface.ClearSelection();
        Call("BeginLasso", center);
        Call("EndLasso");
        Check(surface.HasImageSelection && surface.Page!.StrokeCount == 0, "pen lasso tap selects");
        surface.ClearSelection();
        surface.PenColor = Colors.Black;
        MouseStroke(50);
    }

    private static void ImageBarTest(BitmapSource bitmap)
    {
        var window = new MainWindow([]);
        var grid = (Grid)window.Content;
        grid.Measure(new Size(1100, 700));
        grid.Arrange(new Rect(0, 0, 1100, 700));
        Check(window.Surface.PasteImage(bitmap) && window.ImageBar.Visibility == Visibility.Visible, "show image controls");
        grid.UpdateLayout();
        Check(window.ImageBar.ActualWidth > 0 && window.PasteButton.ActualWidth > 0, "toolbar layout");
        var buttons = ((StackPanel)window.ImageBar.Child).Children.OfType<Button>().ToArray();
        double width = window.Surface.Page!.Images.Single().Bounds.Width;
        buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(window.Surface.Page.Images.Single().Bounds.Width < width, "shrink button");
        buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(Math.Abs(window.Surface.Page.Images.Single().Bounds.Width - width) < 1e-6, "enlarge button");
        buttons[^1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(window.ImageBar.Visibility == Visibility.Collapsed && !window.Surface.HasSelection, "finish editing");
        window.Close();
    }
}
