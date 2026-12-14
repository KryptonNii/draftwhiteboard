using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DraftWhiteboard.Ink;
using DraftWhiteboard.Storage;

namespace DraftWhiteboard;

public partial class MainWindow : Window
{
    // 纯黑、深蓝、正红、墨绿、亮橙、紫色
    private static readonly Color[] Presets =
    {
        Color.FromRgb(0x00, 0x00, 0x00),
        Color.FromRgb(0x1B, 0x3A, 0x8C),
        Color.FromRgb(0xE5, 0x1C, 0x23),
        Color.FromRgb(0x12, 0x6B, 0x3C),
        Color.FromRgb(0xFF, 0x8A, 0x00),
        Color.FromRgb(0x7B, 0x2F, 0xD6),
    };

    // 细 / 中 / 粗（名义笔宽，实际随压感在约 0.35x–1.4x 之间变化）
    private static readonly double[] Sizes = { 1.6, 2.8, 5.0 };

    private const int CustomColorIndex = 6;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private readonly Library _library = new Library();
    private NotebookStore _store = null!;   // 当前打开的文件
    private readonly RadioButton[] _colorDots = new RadioButton[Presets.Length];
    private readonly DispatcherTimer _undimTimer;
    private readonly DispatcherTimer _settingsTimer;
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private bool _initializing = true;

    public MainWindow(string[] args)
    {
        InitializeComponent();
        BuildColorDots();

        _undimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _undimTimer.Tick += (_, _) =>
        {
            _undimTimer.Stop();
            FadeChrome(1.0, 220);
        };

        _settingsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _settingsTimer.Tick += (_, _) =>
        {
            _settingsTimer.Stop();
            _library.Save();
        };

        _library.Load();

        // 这些事件始终转发给"当前文件"的存储
        Surface.ContentChanged += () => _store.MarkDirty();
        Surface.ViewSettled += () => _store.MarkMetaDirty();
        Surface.HistoryChanged += UpdateHistoryButtons;
        Surface.InkingChanged += OnInkingChanged;
        Surface.ImageSelectionChanged += selected =>
        {
            ImageBar.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (selected)
            {
                EraserButton.IsChecked = false;
                LassoButton.IsChecked = false;
            }
        };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            Notice.Visibility = Visibility.Collapsed;
        };
        Picker.ColorChanged += OnCustomColorPicked;

        // 还原上次的笔设置
        CustomDot.Background = new SolidColorBrush(_library.CustomColor);
        RadioButton[] sizeButtons = { Size0, Size1, Size2 };
        sizeButtons[_library.SizeIndex].IsChecked = true;
        Surface.PenSize = Sizes[_library.SizeIndex];
        if (_library.ColorIndex == CustomColorIndex)
        {
            CustomDot.IsChecked = true;
            Surface.PenColor = _library.CustomColor;
        }
        else
        {
            _colorDots[_library.ColorIndex].IsChecked = true;
            Surface.PenColor = Presets[_library.ColorIndex];
        }
        _initializing = false;

        // 打开上次的文件、上次的那一页
        OpenFile(_library.Current);

        // 开发用压力测试：DraftWhiteboard.exe --stress 30000
        int stress = ParseStress(args);
        if (stress > 0)
            Loaded += (_, _) => Surface.AddRandomStrokes(stress);

        // 开发用平移基准：DraftWhiteboard.exe --stress 30000 --bench（结果写入数据目录的 bench.txt 后自动退出）
        if (Array.IndexOf(args, "--bench") >= 0)
        {
            Loaded += (_, _) =>
            {
                var delay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                delay.Tick += (_, _) =>
                {
                    delay.Stop();
                    Surface.RunPanBenchmark(result =>
                    {
                        System.IO.File.AppendAllText(
                            System.IO.Path.Combine(NotebookStore.ResolveDirectory(), "bench.txt"), result);
                        Close();
                    });
                };
                delay.Start();
            };
        }

        PreviewKeyDown += OnPreviewKeyDown;
        Deactivated += (_, _) => Surface.FinishInput();
    }

    private static int ParseStress(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--stress" && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                return Math.Clamp(n, 0, 200000);
        }
        return 0;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // WPF 不处理横向滚轮消息：手动接上，触控板双指横滑即可水平平移画布。
        HwndSource? source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL)
        {
            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            Surface.ScrollHorizontal(delta);
            handled = true;
        }
        return IntPtr.Zero;
    }

    // 关闭窗口：提交未完成的笔画，把当前文件完整写盘后再退出
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        Surface.FinishInput();
        _store.Flush();
        _settingsTimer.Stop();
        _library.Save();
    }

    // ------------------------------------------------------------ 文件（每个文件含任意多页）

    private void OpenFile(NoteFile file)
    {
        _store = new NotebookStore(_library.DirectoryOf(file));
        _store.Load();
        FileNameText.Text = file.Name;
        ShowPage(_store.CurrentIndex);
    }

    /// <summary>离开当前文件前：收尾并立即保存。</summary>
    private void SaveCurrentFile()
    {
        Surface.FinishInput();
        _store.Flush();
    }

    private void FileButton_Click(object sender, RoutedEventArgs e)
    {
        RebuildFileList();
        FilePopup.IsOpen = true;
    }

    private void NewFile_Click(object sender, RoutedEventArgs e)
    {
        FilePopup.IsOpen = false;
        SaveCurrentFile();
        OpenFile(_library.Create());
    }

    private void SwitchToFile(NoteFile file)
    {
        FilePopup.IsOpen = false;
        if (ReferenceEquals(file, _library.Current)) return;
        SaveCurrentFile();
        _library.SetCurrent(file);
        OpenFile(file);
    }

    private void DeleteFile(NoteFile file)
    {
        FilePopup.IsOpen = false;
        MessageBoxResult answer = MessageBox.Show(this,
            "永久删除「" + file.Name + "」及其所有页面？\n此操作无法撤销。",
            "删除文件", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        if (ReferenceEquals(file, _library.Current))
        {
            // 正在打开的文件：先停掉它的自动保存，再删文件夹，然后打开相邻文件（没有则新建空白）
            Surface.FinishInput();
            _store.Abandon();
            _library.Delete(file);
            OpenFile(_library.Current);
        }
        else
        {
            _library.Delete(file);
        }
    }

    private void RebuildFileList()
    {
        FileList.Children.Clear();
        var rowStyle = (Style)FindResource("RowButton");
        var iconStyle = (Style)FindResource("IconButton");
        var subtle = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));

        // 最近创建的排在最上面
        for (int i = _library.Files.Count - 1; i >= 0; i--)
        {
            NoteFile file = _library.Files[i];
            bool current = ReferenceEquals(file, _library.Current);

            var text = new StackPanel();
            text.Children.Add(new TextBlock
            {
                Text = file.Name,
                FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            text.Children.Add(new TextBlock
            {
                Text = (current ? "当前 · " : "") + _library.LastModified(file).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                FontSize = 11,
                Foreground = subtle,
                Margin = new Thickness(0, 2, 0, 0)
            });

            var open = new Button { Style = rowStyle, Content = text, HorizontalAlignment = HorizontalAlignment.Stretch };
            open.Click += (_, _) => SwitchToFile(file);

            var delete = new Button
            {
                Style = iconStyle,
                Content = "",
                FontSize = 13,
                ToolTip = "删除这个文件",
                VerticalAlignment = VerticalAlignment.Center
            };
            delete.Click += (_, _) => DeleteFile(file);

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(open, 0);
            Grid.SetColumn(delete, 1);
            row.Children.Add(open);
            row.Children.Add(delete);
            FileList.Children.Add(row);
        }
    }

    // ------------------------------------------------------------ 工具栏

    private void BuildColorDots()
    {
        var style = (Style)FindResource("ColorDot");
        for (int i = 0; i < Presets.Length; i++)
        {
            var brush = new SolidColorBrush(Presets[i]);
            brush.Freeze();
            var dot = new RadioButton
            {
                Style = style,
                GroupName = "PenColor",
                Background = brush,
                BorderBrush = brush,
                Tag = i
            };
            dot.Checked += PresetDot_Checked;
            _colorDots[i] = dot;
            ColorPanel.Children.Add(dot);
        }
    }

    private void PresetDot_Checked(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        int index = (int)((RadioButton)sender).Tag;
        SelectPenColor(Presets[index], index);
    }

    private void CustomDot_Click(object sender, RoutedEventArgs e)
    {
        SelectPenColor(_library.CustomColor, CustomColorIndex);
        Picker.Color = _library.CustomColor;
        ColorPopup.IsOpen = true;
    }

    private void OnCustomColorPicked(Color color)
    {
        _library.CustomColor = color;
        CustomDot.Background = new SolidColorBrush(color);
        SelectPenColor(color, CustomColorIndex);
    }

    private void SelectPenColor(Color color, int index)
    {
        if (Surface.HasImageSelection) Surface.ClearSelection();
        Surface.PenColor = color;
        _library.ColorIndex = index;
        SettingsChanged();
        EraserButton.IsChecked = false;   // 选颜色即回到书写
        LassoButton.IsChecked = false;
    }

    private void Size_Checked(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (Surface.HasImageSelection) Surface.ClearSelection();
        int index = ReferenceEquals(sender, Size0) ? 0 : ReferenceEquals(sender, Size1) ? 1 : 2;
        Surface.PenSize = Sizes[index];
        _library.SizeIndex = index;
        SettingsChanged();
        EraserButton.IsChecked = false;
        LassoButton.IsChecked = false;
    }

    private void SettingsChanged()
    {
        _settingsTimer.Stop();
        _settingsTimer.Start();
    }

    private void Eraser_Changed(object sender, RoutedEventArgs e)
    {
        if (EraserButton.IsChecked == true) LassoButton.IsChecked = false;
        SyncTool();
    }

    private void Lasso_Changed(object sender, RoutedEventArgs e)
    {
        if (LassoButton.IsChecked == true) EraserButton.IsChecked = false;
        SyncTool();
    }

    private void SyncTool()
    {
        if (Surface.HasImageSelection && (EraserButton.IsChecked == true || LassoButton.IsChecked == true))
            Surface.ClearSelection();
        Surface.Tool = EraserButton.IsChecked == true ? InkTool.Eraser
                     : LassoButton.IsChecked == true ? InkTool.Lasso
                     : InkTool.Pen;
    }

    private void Paste_Click(object sender, RoutedEventArgs e) => PasteImage();

    private void PasteImage()
    {
        BitmapSource? image;
        try
        {
            image = ImageReader.ReadClipboard(Clipboard.GetDataObject());
        }
        catch (Exception ex) when (ImageReader.IsImageError(ex))
        {
            ShowNotice("暂时无法读取图片，请重新复制后再试");
            return;
        }
        if (image == null) ShowNotice("请先截图或复制一张图片，再粘贴到白板");
        else if (Surface.PasteImage(image)) Notice.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string message)
    {
        NoticeText.Text = message;
        Notice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    private void ShrinkImage_Click(object sender, RoutedEventArgs e) => Surface.ResizeSelectedImage(0.8);
    private void EnlargeImage_Click(object sender, RoutedEventArgs e) => Surface.ResizeSelectedImage(1.25);
    private void DeleteImage_Click(object sender, RoutedEventArgs e) => Surface.DeleteSelection();
    private void FinishImage_Click(object sender, RoutedEventArgs e) => Surface.ClearSelection();

    private void Undo_Click(object sender, RoutedEventArgs e) => Surface.Undo();

    private void Redo_Click(object sender, RoutedEventArgs e) => Surface.Redo();

    private void UpdateHistoryButtons()
    {
        UndoButton.IsEnabled = Surface.CanUndo;
        RedoButton.IsEnabled = Surface.CanRedo;
    }

    // 书写时所有悬浮控件淡出避让，停笔后恢复
    private void OnInkingChanged(bool inking)
    {
        _store.Editing = inking;
        _undimTimer.Stop();
        if (inking) FadeChrome(0.18, 120);
        else _undimTimer.Start();
    }

    private void FadeChrome(double to, int milliseconds)
    {
        var animation = new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds));
        Toolbar.BeginAnimation(OpacityProperty, animation);
        ImageBar.BeginAnimation(OpacityProperty, animation);
        Pager.BeginAnimation(OpacityProperty, animation);
        FileBar.BeginAnimation(OpacityProperty, animation);
    }

    // ------------------------------------------------------------ 多页

    private void ShowPage(int index)
    {
        index = Math.Clamp(index, 0, _store.Pages.Count - 1);
        InkPage page = _store.Pages[index];
        _store.EnsureLoaded(page);
        _store.CurrentIndex = index;
        Surface.SetPage(page);

        PageText.Text = (index + 1).ToString(CultureInfo.InvariantCulture) + " / "
                        + _store.Pages.Count.ToString(CultureInfo.InvariantCulture);
        PrevButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index < _store.Pages.Count - 1;
        UpdateHistoryButtons();
        _store.MarkMetaDirty();
    }

    private void Prev_Click(object sender, RoutedEventArgs e) => ShowPage(_store.CurrentIndex - 1);

    private void Next_Click(object sender, RoutedEventArgs e) => ShowPage(_store.CurrentIndex + 1);

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        int index = _store.CurrentIndex + 1;
        _store.InsertPage(index);
        ShowPage(index);
    }

    // ------------------------------------------------------------ 快捷键

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && e.Key == Key.V) { if (!e.IsRepeat) PasteImage(); e.Handled = true; }
        else if (ctrl && e.Key == Key.Z && !shift) { Surface.Undo(); e.Handled = true; }
        else if (ctrl && (e.Key == Key.Y || (e.Key == Key.Z && shift))) { Surface.Redo(); e.Handled = true; }
        else if (ctrl && (e.Key == Key.D0 || e.Key == Key.NumPad0)) { Surface.ResetZoom(); e.Handled = true; }
        else if (ctrl && (e.Key == Key.OemPlus || e.Key == Key.Add)) { Surface.ZoomBy(1.25); e.Handled = true; }
        else if (ctrl && (e.Key == Key.OemMinus || e.Key == Key.Subtract)) { Surface.ZoomBy(0.8); e.Handled = true; }
        else if ((e.Key == Key.Delete || e.Key == Key.Back) && Surface.HasSelection) { Surface.DeleteSelection(); e.Handled = true; }
        else if (e.Key == Key.Escape && Surface.HasSelection) { Surface.ClearSelection(); e.Handled = true; }
        else if (e.Key == Key.PageUp) { if (_store.CurrentIndex > 0) ShowPage(_store.CurrentIndex - 1); e.Handled = true; }
        else if (e.Key == Key.PageDown) { if (_store.CurrentIndex < _store.Pages.Count - 1) ShowPage(_store.CurrentIndex + 1); e.Handled = true; }
    }
}
