using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DraftWhiteboard.Ink;

public sealed partial class InkSurface
{
    private enum ImagePart { None, Body, TopLeft, TopRight, BottomRight, BottomLeft }

    // 与墨迹共用视口变换。选框和四角手柄在屏幕坐标里绘制，不随画布缩放。
    private readonly DrawingGroup _imageLayer = new();
    private Rect _imageCoverage = Rect.Empty;
    private static readonly Pen s_imageBorder = MakeImageBorder();
    private const double HandleHitSize = 13;
    private int _imageIndex = -1;
    private ImagePart _imagePart;
    private Point _imageStart;
    private Rect _imagePreview;
    private bool _mouseStroke, _dismissImageOnTap;
    private bool _touchImagePinch, _touchMayTap;
    private Point _touchStart;

    public bool HasImageSelection => _imageIndex >= 0;
    public event Action<bool>? ImageSelectionChanged;
    private PageImage SelectedImage => _page!.Images[_imageIndex];
    private Rect ImageBounds => _imagePart == ImagePart.None ? SelectedImage.Bounds : _imagePreview;

    internal bool PasteImage(BitmapSource bitmap)
    {
        if (_page == null || Busy || _touch.Active || ActualWidth <= 0 || ActualHeight <= 0) return false;
        StopInertia();
        ClearSelection();
        // 保留截图的像素分辨率，大图先放进当前视口，并在周围留出书写空间。
        double scale = Math.Min(1 / _dpi, Math.Min(ActualWidth * 0.75 / bitmap.PixelWidth,
                                                  ActualHeight * 0.65 / bitmap.PixelHeight));
        double w = bitmap.PixelWidth * scale, h = bitmap.PixelHeight * scale;
        Point origin = ToWorld((ActualWidth - w) / 2, (ActualHeight - h) / 2);
        var bounds = new Rect(origin, new Size(w / _page.Zoom, h / _page.Zoom));
        CommitImageEdit(_page.Images.Count, null, new PageImage(Guid.NewGuid(), bitmap, bounds));
        return true;
    }

    private void CommitImageEdit(int index, PageImage? before, PageImage? after)
    {
        var op = new EditOp(index, before, after);
        _page!.PushEdit(op);
        ApplyImageEdit(op, undo: false);
    }

    private void ApplyImageEdit(EditOp op, bool undo)
    {
        var images = _page!.Images;
        PageImage? before = undo ? op.After : op.Before;
        PageImage? after = undo ? op.Before : op.After;
        if (after == null)
        {
            _page.RemovedImages.Add(images[op.ImageIndex].Id);
            images.RemoveAt(op.ImageIndex);
        }
        else if (before == null)
        {
            _page.RemovedImages.Remove(after.Id);
            images.Insert(op.ImageIndex, after);
        }
        else images[op.ImageIndex] = after;
        SelectImage(after == null ? -1 : op.ImageIndex);
        RedrawImages();
        NotifyChanged(images: true);
    }

    private void RedrawImages()
    {
        if (_page == null || (_page.Images.Count == 0 && _imageLayer.Children.Count == 0)) return;
        double margin = PrefetchMargin / _page.Zoom;
        _imageCoverage = Rect.Inflate(VisibleWorldRect(), margin, margin);
        using DrawingContext dc = _imageLayer.Open();
        for (int i = 0; i < _page.Images.Count; i++)
        {
            PageImage image = _page.Images[i];
            Rect r = i == _imageIndex ? ImageBounds : image.Bounds;
            if (!r.IntersectsWith(_imageCoverage)) continue;
            r.Offset(-_baseX, -_baseY);
            dc.DrawImage(image.Bitmap, r);
        }
    }

    private void SelectImage(int index)
    {
        bool wasSelected = HasImageSelection;
        _imageIndex = index;
        UpdateSelectionOverlay();
        if (wasSelected != HasImageSelection) ImageSelectionChanged?.Invoke(HasImageSelection);
    }

    private int ImageAt(Point world)
    {
        for (int i = _page!.Images.Count - 1; i >= 0; i--)
            if (_page.Images[i].Bounds.Contains(world)) return i;
        return -1;
    }

    private bool SelectImageAt(Point world)
    {
        int index = ImageAt(world);
        if (index < 0) return false;
        ClearSelection();
        SelectImage(index);
        return true;
    }

    private Rect ImageOnScreen()
    {
        Rect r = ImageBounds;
        r.Offset(-_page!.ViewX, -_page.ViewY);
        r.Scale(_page.Zoom, _page.Zoom);
        return r;
    }

    private static Pen MakeImageBorder()
    {
        var pen = new Pen(MakeFrozenBrush(Color.FromRgb(0x25, 0x63, 0xEB)), 1.8);
        pen.Freeze();
        return pen;
    }

    private Rect DrawImageSelection(DrawingContext dc)
    {
        Rect r = ImageOnScreen();
        dc.DrawRectangle(null, s_imageBorder, r);
        dc.DrawEllipse(Brushes.White, s_imageBorder, r.TopLeft, 5.5, 5.5);
        dc.DrawEllipse(Brushes.White, s_imageBorder, r.TopRight, 5.5, 5.5);
        dc.DrawEllipse(Brushes.White, s_imageBorder, r.BottomLeft, 5.5, 5.5);
        dc.DrawEllipse(Brushes.White, s_imageBorder, r.BottomRight, 5.5, 5.5);
        return Rect.Inflate(r, HandleHitSize, HandleHitSize);
    }

    private ImagePart HitImage(Point screen)
    {
        if (!HasImageSelection) return ImagePart.None;
        Rect r = ImageOnScreen();
        if (!Rect.Inflate(r, HandleHitSize, HandleHitSize).Contains(screen)) return ImagePart.None;
        bool left = screen.X < r.Left + r.Width / 2;
        bool top = screen.Y < r.Top + r.Height / 2;
        // 即使图片在缩小的画布上很小，也给中心留出移动区域。
        double radius = Math.Min(HandleHitSize, Math.Max(r.Width, r.Height) / 3);
        if (Math.Abs(screen.X - (left ? r.Left : r.Right)) > radius ||
            Math.Abs(screen.Y - (top ? r.Top : r.Bottom)) > radius) return ImagePart.Body;
        if (top) return left ? ImagePart.TopLeft : ImagePart.TopRight;
        return left ? ImagePart.BottomLeft : ImagePart.BottomRight;
    }

    private Cursor ImageCursor(Point screen) =>
        (_imagePart == ImagePart.None ? HitImage(screen) : _imagePart) switch
        {
            ImagePart.Body => Cursors.SizeAll,
            ImagePart.TopLeft or ImagePart.BottomRight => Cursors.SizeNWSE,
            ImagePart.TopRight or ImagePart.BottomLeft => Cursors.SizeNESW,
            _ => Cursors.Cross
        };

    private void BeginImageDrag(Point screen)
    {
        _imagePart = HitImage(screen);
        _imageStart = screen;
        _imagePreview = SelectedImage.Bounds;
        _touchImagePinch = false;
        SetInking(true);
    }

    // 只改变预览，放手时才提交一条编辑。拖角时以对角为锚点，投影到对角线上以保持宽高比。
    private void MoveImageTo(Point screen)
    {
        if (_imagePart == ImagePart.None) return;
        Rect r = SelectedImage.Bounds;
        Vector delta = screen - _imageStart;
        if (delta.LengthSquared < 9) delta = default;
        delta /= _page!.Zoom;
        if (_imagePart == ImagePart.Body)
        {
            r.Offset(delta);
        }
        else
        {
            Point anchor = _imagePart switch
            {
                ImagePart.TopLeft => r.BottomRight,
                ImagePart.TopRight => r.BottomLeft,
                ImagePart.BottomLeft => r.TopRight,
                _ => r.TopLeft
            };
            Vector diagonal = r.TopLeft - anchor + (r.BottomRight - anchor);
            r = ScaleImage(r, anchor, 1 + (delta * diagonal) / diagonal.LengthSquared);
        }
        PreviewImage(r);
    }

    private Rect ScaleImage(Rect r, Point anchor, double factor)
    {
        double length = Math.Max(r.Width, r.Height);
        factor = Math.Clamp(factor, Math.Min(1, 48 / (_page!.Zoom * length)), Math.Max(1, 100000 / length));
        if (factor == 1) return r;
        return new Rect(anchor + (r.TopLeft - anchor) * factor, new Size(r.Width * factor, r.Height * factor));
    }

    internal void ResizeSelectedImage(double factor)
    {
        if (!HasImageSelection || Busy) return;
        Rect r = SelectedImage.Bounds;
        Rect resized = ScaleImage(r, r.TopLeft + (r.BottomRight - r.TopLeft) / 2, factor);
        if (resized != r) CommitImageEdit(_imageIndex, SelectedImage, SelectedImage with { Bounds = resized });
    }

    private void PreviewImage(Rect r)
    {
        if (_imagePreview == r) return;
        _imagePreview = r;
        RedrawImages();
        UpdateSelectionOverlay();
    }

    private void EndImageDrag(bool cancel = false)
    {
        if (_imagePart == ImagePart.None) return;
        _imagePart = ImagePart.None;
        SetInking(false);
        if (cancel)
        {
            RedrawImages();
            UpdateSelectionOverlay();
        }
        else if (_imagePreview != SelectedImage.Bounds)
        {
            CommitImageEdit(_imageIndex, SelectedImage, SelectedImage with { Bounds = _imagePreview });
        }
    }
}
