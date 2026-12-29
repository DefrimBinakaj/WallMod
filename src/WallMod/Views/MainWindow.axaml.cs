using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using WallMod.Helpers;
using WallMod.Helpers.History;
using WallMod.Models;
using WallMod.State;
using WallMod.ViewModels;

namespace WallMod.Views;

/**
 * Code behind for main application functionality
 *
 * NOTE: messy code for dragging rect functionality
 */
public partial class MainWindow : Window
{

    private readonly UniversalAppStore uniVM = App.Services!.GetRequiredService<UniversalAppStore>();

    private bool _isResizing;
    private Avalonia.Point _dragStart;
    private double _rectStartX, _rectStartY;
    private double _rectStartWidth, _rectStartHeight;
    private Avalonia.Size rectPreviewSize;
    private bool enlarging;

    private const double HandleSize = 30; // same as Border.rectHandle in axaml
    private readonly List<Border> monitorHandles = new List<Border>(); // up/down arrow of each monitor (All only), Tag = its MonitorInfo

    private readonly UIHistoryHelper uiHistoryHelper = new();

    public MainWindow(MainWindowViewModel vm)
    {
        InitializeComponent();

        AppIcon.IsVisible = !OperatingSystem.IsMacOS(); // macOS compat - it puts its window buttons in that corner

        DataContext = vm;

        this.SizeChanged += OnWindowSizeChanged;

        this.AddHandler(KeyDownEvent, OnGalleryKeyDown, RoutingStrategies.Tunnel); // fixes arrow key navig

        // preview decodes at the pane's real pixel width (image width = pane width, whatever the image)
        PreviewImage.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty && PreviewImage.Bounds.Width > 0)
            {
                vm.PreviewPixelWidth = (int)Math.Ceiling(PreviewImage.Bounds.Width * RenderScaling);
                OnPreviewResized();
            }
        };

        DetectMonitors();
    }

    // app window section ---------------------------------------------------------
    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ResetRectangle();
        UnselectAllPreviewMonitors();
    }

    // UI state persistence according to Avalonia docs
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var state = uiHistoryHelper.Load();

        // size -> position -> window state (order matters in Avalonia)
        Width = state.WindowWidth;
        Height = state.WindowHeight;

        if (state.WindowLeft is int left && state.WindowTop is int top)
        {
            var pt = new PixelPoint(left, top);
            if (Screens.All.Any(s => s.Bounds.Contains(pt)))   // monitor may have been unplugged
                Position = pt;
        }

        if (state.IsMaximized)
            WindowState = WindowState.Maximized;

        MainGrid.ColumnDefinitions[0].Width = new GridLength(state.LeftColumnStars, GridUnitType.Star);
        MainGrid.ColumnDefinitions[2].Width = new GridLength(state.RightColumnStars, GridUnitType.Star);

        if (DataContext is MainWindowViewModel vm && uniVM.RememberThumbnailZoomLevel)
            vm.ThumbnailZoomLevel = state.ThumbnailZoomLevel;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        var state = uiHistoryHelper.Load();

        state.IsMaximized = WindowState == WindowState.Maximized;

        if (WindowState == WindowState.Normal)
        {
            state.WindowWidth = Width;
            state.WindowHeight = Height;
            state.WindowLeft = Position.X;
            state.WindowTop = Position.Y;
            state.LeftColumnStars = MainGrid.ColumnDefinitions[0].Width.Value;
            state.RightColumnStars = MainGrid.ColumnDefinitions[2].Width.Value;
        }

        if (DataContext is MainWindowViewModel vm)
            state.ThumbnailZoomLevel = vm.ThumbnailZoomLevel;

        uiHistoryHelper.Save(state);
        base.OnClosing(e);
    }



    // gallery section ---------------------------------------------------------

    // use arrows or hjkl to navig through image gallery (used LLM for some of this)
    private void OnGalleryKeyDown(object? sender, KeyEventArgs e)
    {
        var lb = ImageViewControl;
        if (DataContext is not MainWindowViewModel vm || !lb.IsVisible || lb.ItemCount == 0) return;

        // only handle nav/activation keys
        bool isNav = e.Key is Key.Left or Key.Right or Key.Up or Key.Down
                           or Key.H or Key.L or Key.K or Key.J
                           or Key.Enter or Key.Space;
        if (!isNav) return;

        // nothing selected (e.g. just entered a folder) -> focus list, select top-left
        if (lb.SelectedIndex < 0)
        {
            lb.SelectedIndex = 0;
            lb.ScrollIntoView(lb.SelectedItem);
            lb.Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter || e.Key == Key.Space)
        {
            if (lb.SelectedItem is Wallpaper wp) vm.ImageDoubleTapped(wp);
            e.Handled = true;
            return;
        }

        int count = lb.ItemCount;
        int current = lb.SelectedIndex;
        int perRow = CalcItemsPerRow(lb);
        int target = current;

        switch (e.Key)
        {
            case Key.Left: case Key.H: target = current - 1; break;
            case Key.Right: case Key.L: target = current + 1; break;
            case Key.Up: case Key.K: target = current - perRow; break;
            case Key.Down: case Key.J: target = current + perRow; break;
        }

        e.Handled = true;
        target = Math.Clamp(target, 0, count - 1);
        if (target != current)
        {
            lb.SelectedIndex = target;
            lb.ScrollIntoView(lb.SelectedItem);
        }
    }

    // count how many items actually sit on the same visual row as the first item
    private int CalcItemsPerRow(ListBox lb)
    {
        var wrapPanel = lb.GetVisualDescendants().OfType<WrapPanel>().FirstOrDefault();
        if (wrapPanel == null) return 1;

        var first = wrapPanel.GetVisualChildren().OfType<Control>().FirstOrDefault(c => c.Bounds.Width > 0);
        if (first == null) return 1;

        // full item width including its margin (that's what the wrap panel actually steps by)
        double itemWidth = first.Bounds.Width + first.Margin.Left + first.Margin.Right;
        if (itemWidth <= 0) return 1;

        return Math.Max(1, (int)(wrapPanel.Bounds.Width / itemWidth));
    }


    // single-click OR keyboard navigation selects an item -> preview it
    private async void OnGallerySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: Wallpaper wallpaper }) await HandleImageSelected(wallpaper);
    }

    // double-click (or double-tap) a folder -> enter it; an image -> apply to selected monitor
    private void OnImageDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is ListBox { SelectedItem: Wallpaper wallpaper } && DataContext is MainWindowViewModel vm) vm.ImageDoubleTapped(wallpaper);
    }

    // also used by HistoryView
    public async Task HandleImageSelected(Wallpaper wallpaper)
    {
        if (DataContext is MainWindowViewModel vm) await vm.ImageTapped(wallpaper);
        UpdatePendingCropInVm(); // rect stays, but the new image has its own pixel size
    }

    // jump to top / bottom (buttons)
    public void JumpToTopClicked(object? sender, RoutedEventArgs e) => ImageGalleryScrollView.ScrollToHome();
    public void JumpToBottomClicked(object? sender, RoutedEventArgs e) => ImageGalleryScrollView.ScrollToEnd();

    // scrolling while hovering on thumbnail-size slider
    private void OnZoomSliderScroll(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        // scroll up = zoom in ; scroll down = zoom out
        if (e.Delta.Y > 0) vm.HotkeyPlus();
        else if (e.Delta.Y < 0) vm.HotkeyMinus();

        e.Handled = true; // stop the scroll from bubbling to the gallery scrollviewer
    }


    // select a random image from filtered img gallery
    public void SelectRandImg()
    {
        if (DataContext is not MainWindowViewModel vm || !ImageViewControl.IsEffectivelyVisible) return;

        var images = vm.DisplayWallpaperList.Where(w => w.IsDirectory == false).ToList();
        if (images.Count == 0) return;

        ImageViewControl.SelectedItem = images[Random.Shared.Next(images.Count)];
        ImageViewControl.ScrollIntoView(ImageViewControl.SelectedItem);
    }



    // HOTKEYS --------------------

    // jump hotkeys
    public void HotkeyG() => ImageGalleryScrollView.ScrollToHome();
    public void HotkeyShiftG() => ImageGalleryScrollView.ScrollToEnd();


    // im feeling lucky (rng) hotkey
    public void HotkeyRandomImage() => SelectRandImg();


    // horizontally shift vertical splitter hotkeys
    public void HotkeySqBraceLeft() => ShiftSplitter(10);
    public void HotkeySqBraceRight() => ShiftSplitter(-10);

    private void ShiftSplitter(double shiftAmount)
    {
        ColumnDefinition leftCol = MainGrid.ColumnDefinitions[0];
        ColumnDefinition rightCol = MainGrid.ColumnDefinitions[2];

        // shift, but never below either column's min width
        double newLeftPixels = Math.Max(leftCol.ActualWidth - shiftAmount, leftCol.MinWidth);
        double newRightPixels = Math.Max(rightCol.ActualWidth + shiftAmount, rightCol.MinWidth);

        // derive new star values based on the new pixel ratio
        double totalStars = leftCol.Width.Value + rightCol.Width.Value;
        double newLeftColStars = newLeftPixels / (newLeftPixels + newRightPixels) * totalStars;

        leftCol.Width = new GridLength(newLeftColStars, GridUnitType.Star);
        rightCol.Width = new GridLength(totalStars - newLeftColStars, GridUnitType.Star);
    }



    private void GridSplitterDragExec(object? sender, VectorEventArgs e)
    {
        ResetRectangle();
        UnselectAllPreviewMonitors();
    }


    // moves the preview (image + rect) into a fullscreen window on this monitor, and back once it closes
    private async void EnlargePreviewImg(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || vm.CurrentWallpaperPreview == null || PreviewHost.Child == null) return;

        PreviewHost.MinHeight = PreviewHost.Bounds.Height; // keeps its space in the panel
        PreviewHost.Child = null;

        var bg = vm.SelectedBackgroundColour;
        var holder = new Border
        {
            Child = PreviewArea,
            Background = new SolidColorBrush(Color.FromRgb(bg.R, bg.G, bg.B), Math.Min(1, 46.0 / bg.A)), // lower alpha = stronger tint
        };

        var fullscreen = new Window
        {
            Title = "WallMod",
            DataContext = vm,
            Content = holder,
            Background = Brush.Parse("#535353"),
            WindowState = WindowState.FullScreen,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, // = the monitor this window is on
            ShowInTaskbar = false,
        };
        // Esc, or a click outside the rect, closes it
        fullscreen.PointerPressed += (_, _) => { if (!OverlayCanvas.IsPointerOver) fullscreen.Close(); };
        fullscreen.KeyDown += (_, k) => { if (k.Key == Key.Escape) fullscreen.Close(); };
        await fullscreen.ShowDialog(this);

        holder.Child = null;
        PreviewHost.Child = PreviewArea;
        PreviewHost.MinHeight = 0;
    }



    // draggable rect section ------------------------------------
    private static GeometryGroup BuildMonitorShape(IEnumerable<MonitorInfo> monitors)
    {
        var shape = new GeometryGroup { FillRule = FillRule.NonZero };
        foreach (var mon in monitors) shape.Children.Add(new RectangleGeometry(mon.SpanBounds.ToRect(1)));
        return shape;
    }

    // takes the shape of the given monitors, as big as fits in the preview
    public void ShowDraggableRectangle(params MonitorInfo[] monitors)
    {
        var preview = PreviewImage.Bounds;
        if (monitors.Length == 0 || preview.Width <= 0 || preview.Height <= 0) return;

        rectPreviewSize = preview.Size;

        var shape = BuildMonitorShape(monitors);
        double scale = Math.Min(preview.Width / shape.Bounds.Width, preview.Height / shape.Bounds.Height);

        DragRect.Data = shape;
        DragRect.Width = shape.Bounds.Width * scale;
        DragRect.Height = shape.Bounds.Height * scale;
        Canvas.SetLeft(DragRect, (preview.Width - DragRect.Width) / 2);
        Canvas.SetTop(DragRect, (preview.Height - DragRect.Height) / 2);

        OverlayCanvas.Children.RemoveAll(monitorHandles);
        monitorHandles.Clear();
        if (monitors.Length > 1)
            foreach (var mon in monitors)
            {
                AddMonitorHandle(mon, false);
                AddMonitorHandle(mon, true);
            }

        DragRect.IsVisible = DragRectHandle.IsVisible = true;
        UpdateDragRectHandle();
        UpdatePendingCropInVm();
    }

    // (re)draws the rect for what's selected: one monitor, or the shape of all of them
    private void RefitRectangle()
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (vm.AllMonitorsMode && vm.SelectedWallpaperStyle == "Custom Span") ShowDraggableRectangle(vm.MonitorList.ToArray());
        else if (!vm.AllMonitorsMode && vm.SelectedWallpaperStyle == "Custom Area" && vm.LastSelMonitor != null) ShowDraggableRectangle(vm.LastSelMonitor);
    }

    // same image shape (enlarged / back) = the rect scales with it, different shape = redraw it
    private void OnPreviewResized()
    {
        var size = PreviewImage.Bounds.Size;
        double zoomX = size.Width / rectPreviewSize.Width, zoomY = size.Height / rectPreviewSize.Height;

        if (!DragRect.IsVisible || Math.Abs(zoomX / zoomY - 1) > 0.01)
        {
            RefitRectangle();
            return;
        }

        rectPreviewSize = size;
        DragRect.Width *= zoomX;
        DragRect.Height *= zoomY;
        Canvas.SetLeft(DragRect, Canvas.GetLeft(DragRect) * zoomX);
        Canvas.SetTop(DragRect, Canvas.GetTop(DragRect) * zoomY);
        UpdateDragRectHandle();
        UpdatePendingCropInVm();
    }

    public void ResetRectangle()
    {
        OverlayCanvas.Children.RemoveAll(monitorHandles);
        DragRect.IsVisible = DragRectHandle.IsVisible = false;
        (DataContext as MainWindowViewModel)?.ClearPendingCrop();
    }

    // up/down arrow on a monitor's top-left, left/right arrow on its top-right
    private void AddMonitorHandle(MonitorInfo mon, bool sideways)
    {
        var handle = new Border
        {
            Classes = { "rectHandle" },
            Tag = (mon, sideways),
            Cursor = new Cursor(sideways ? StandardCursorType.SizeWestEast : StandardCursorType.SizeNorthSouth),
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(sideways
                    ? "M 3,17 L 9.5,22.5 L 9.5,18.5 L 16.5,18.5 L 16.5,22.5 L 23,17 L 16.5,11.5 L 16.5,15.5 L 9.5,15.5 L 9.5,11.5 Z"
                    : "M 15,7 L 20.5,13.5 L 16.5,13.5 L 16.5,20.5 L 20.5,20.5 L 15,27 L 9.5,20.5 L 13.5,20.5 L 13.5,13.5 L 9.5,13.5 Z")
            },
        };
        handle.PointerPressed += (_, e) => { e.Handled = true; e.Pointer.Capture(handle); };
        handle.PointerMoved += (_, e) => { if (e.Pointer.Captured == handle) MoveMonitor(mon, sideways, e.GetPosition(OverlayCanvas)); };
        handle.PointerReleased += (_, _) => UpdatePendingCropInVm();

        monitorHandles.Add(handle);
        OverlayCanvas.Children.Add(handle);
    }

    // keeps the handles glued to DragRect
    private void UpdateDragRectHandle()
    {
        var shape = (GeometryGroup)DragRect.Data!;
        double left = Canvas.GetLeft(DragRect), top = Canvas.GetTop(DragRect);
        double scale = DragRect.Width / shape.Bounds.Width; // preview px per monitor px

        // resize handle: bottom-right of the right-most monitor
        var corner = shape.Children.Select(m => m.Bounds).OrderBy(b => b.Right).ThenBy(b => b.Bottom).Last();
        Canvas.SetLeft(DragRectHandle, left + DragRect.Width - HandleSize);
        Canvas.SetTop(DragRectHandle, top + (corner.Bottom - shape.Bounds.Y) * scale - HandleSize);

        foreach (var handle in monitorHandles)
        {
            var (monitor, sideways) = ((MonitorInfo, bool))handle.Tag!;
            var mon = monitor.SpanBounds;
            Canvas.SetLeft(handle, sideways ? left + (mon.Right - shape.Bounds.X) * scale - HandleSize : left + (mon.X - shape.Bounds.X) * scale);
            Canvas.SetTop(handle, top + (mon.Y - shape.Bounds.Y) * scale);
        }

        // frame just inside each monitor, and darken everything else
        var offset = new Vector(left - shape.Bounds.X * scale, top - shape.Bounds.Y * scale);
        var frames = new GeometryGroup { FillRule = FillRule.NonZero };
        foreach (var m in shape.Children) frames.Children.Add(new RectangleGeometry((m.Bounds * scale).Translate(offset).Deflate(2)));
        DragRectFrame.Data = frames;
        DragRectDim.Data = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Avalonia.Rect(PreviewImage.Bounds.Size)), frames);
    }

    // moves one monitor up/down or left/right (pointer = in the preview) ; the others stay where they are
    private void MoveMonitor(MonitorInfo mon, bool sideways, Avalonia.Point pointer)
    {
        double scale = DragRect.Width / DragRect.Data!.Bounds.Width;
        // where monitor 0,0 is in the preview
        double originX = Canvas.GetLeft(DragRect) - DragRect.Data.Bounds.X * scale;
        double originY = Canvas.GetTop(DragRect) - DragRect.Data.Bounds.Y * scale;

        // handle follows the pointer, monitor stays inside the image
        if (sideways)
        {
            double width = mon.Bounds.Width * scale;
            double left = Math.Max(0, Math.Min(pointer.X + HandleSize / 2 - width, OverlayCanvas.Bounds.Width - width));
            mon.SpanOffsetX = (int)Math.Round((left - originX) / scale) - mon.Bounds.X;
        }
        else
        {
            double top = Math.Max(0, Math.Min(pointer.Y - HandleSize / 2, OverlayCanvas.Bounds.Height - mon.Bounds.Height * scale));
            mon.SpanOffsetY = (int)Math.Round((top - originY) / scale) - mon.Bounds.Y;
        }

        DragRect.Data = BuildMonitorShape(uniVM.MonitorList);
        DragRect.Width = DragRect.Data.Bounds.Width * scale;
        DragRect.Height = DragRect.Data.Bounds.Height * scale;
        Canvas.SetLeft(DragRect, originX + DragRect.Data.Bounds.X * scale);
        Canvas.SetTop(DragRect, originY + DragRect.Data.Bounds.Y * scale);
        UpdateDragRectHandle();
    }

    // puts every monitor back where it really is
    public void ResetMonitorPositions()
    {
        foreach (var mon in uniVM.MonitorList) mon.SpanOffsetX = mon.SpanOffsetY = 0;
        RefitRectangle();
    }

    // resize handle = resize, anywhere else = drag
    private void DragRect_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;

        e.Pointer.Capture(DragRect);
        _isResizing = sender == DragRectHandle;

        _dragStart = e.GetPosition(OverlayCanvas);
        _rectStartX = Canvas.GetLeft(DragRect);
        _rectStartY = Canvas.GetTop(DragRect);
        _rectStartWidth = DragRect.Width;
        _rectStartHeight = DragRect.Height;
    }

    private void DragRect_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Captured != DragRect) return;
        var moved = e.GetPosition(OverlayCanvas) - _dragStart;
        if (_isResizing) DoResizing(moved.X);
        else DoDragging(moved.X, moved.Y);
    }

    private void DragRect_PointerReleased(object? sender, PointerReleasedEventArgs e) => UpdatePendingCropInVm();

    private void DoDragging(double dx, double dy)
    {
        // Max(0): rounding can make the rect a hair bigger than the canvas, and Clamp throws if max < min
        double maxX = Math.Max(0, OverlayCanvas.Bounds.Width - DragRect.Width);
        double maxY = Math.Max(0, OverlayCanvas.Bounds.Height - DragRect.Height);

        Canvas.SetLeft(DragRect, Math.Clamp(_rectStartX + dx, 0, maxX));
        Canvas.SetTop(DragRect, Math.Clamp(_rectStartY + dy, 0, maxY));
        UpdateDragRectHandle();
    }

    // keeps the shape, and stays inside the image
    private void DoResizing(double dx)
    {
        double ratio = _rectStartWidth / _rectStartHeight;
        double maxW = Math.Min(OverlayCanvas.Bounds.Width - _rectStartX, (OverlayCanvas.Bounds.Height - _rectStartY) * ratio);

        DragRect.Width = Math.Min(Math.Max(_rectStartWidth + dx, 10), maxW);
        DragRect.Height = DragRect.Width / ratio;
        UpdateDragRectHandle();
    }

    // only the Custom styles use the drag rect ; every other style is drawn into the image when set
    private void OnWallpaperStyleChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: string style } || DataContext is not MainWindowViewModel vm) return;

        if (style is not ("Custom Area" or "Custom Span")) ResetRectangle();
        else if (vm.AllMonitorsMode) ShowDraggableRectangle(vm.MonitorList.ToArray());
        else if (vm.LastSelMonitor != null) ShowDraggableRectangle(vm.LastSelMonitor);
    }





    // monitor section ------------------------------------

    private void OnPreviewMonitorTapped(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: MonitorInfo monitor }) SelectMonitor(monitor);
    }

    // one-monitor mode + highlight it + size the drag rect to its real aspect ratio ; picking it again unselects it
    private void SelectMonitor(MonitorInfo monitor)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (vm.LastSelMonitor == monitor)
        {
            ResetRectangle();
            UnselectAllPreviewMonitors();
            return;
        }

        SelectOneToggle.IsChecked = true; // flip first
        vm.MonitorTapped(monitor);        // also enables the set button
        RefitRectangle();
    }

    // "One" clicked: same as clicking the selected monitor again
    public void ClearSelectedMonitor()
    {
        ResetRectangle();
        UnselectAllPreviewMonitors();
    }

    private void UnselectAllPreviewMonitors()
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (!vm.AllMonitorsMode) { vm.UnselectAllMonitors(); return; }

        // All Monitors: nothing to unselect, so keep them all highlighted
        vm.AllMonitorsSelected();
        RefitRectangle();
    }

    private void OnSelectOneMonitorToggleChecked(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } || DataContext is not MainWindowViewModel vm) return;

        vm.AllMonitorsMode = false;
        UnselectAllPreviewMonitors();
        ResetRectangle();
    }

    private void OnSelectAllMonitorsToggleChecked(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } || DataContext is not MainWindowViewModel vm) return;

        uniVM.SetBackgroundButtonEnabled = true;
        ResetRectangle();
        vm.AllMonitorsMode = true;
        vm.AllMonitorsSelected();
        RefitRectangle();
    }

    // redetect/refresh monitors
    public void DetectMonitors()
    {
        try
        {
            var monitors = MonitorHelper.GetMonitors(this);
            uniVM.MonitorList.Clear();
            foreach (var mon in monitors)
            {
                uniVM.MonitorList.Add(mon);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("ERROR --" + ex);
        }
        UnselectAllPreviewMonitors();
        ResetRectangle();
    }



    // setting the wallpaper ------------------------------------

    private async void OnSetWallpaperClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        uniVM.SetBackgroundButtonEnabled = false; // disable button to ensure no spamming

        if (!DragRect.IsVisible) // all monitors, or one monitor with a drawn style (Fit/Tile/...)
        {
            vm.SetWallpaperWithoutCrop();
        }
        else
        {
            UpdatePendingCropInVm(); // DragRect -> original-image pixels
            vm.SetWallpaperWithCrop();
        }

        // delay button enable by a second ; helps users intuitively understand that the button worked
        await Task.Delay(1000);
        uniVM.SetBackgroundButtonEnabled = vm.AllMonitorsMode || vm.LastSelMonitor != null;
    }


    // DragRect -> original-image pixels, stored in the vm so add-to-queue can use it
    private void UpdatePendingCropInVm()
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (!DragRect.IsVisible ||
            (!vm.AllMonitorsMode && vm.LastSelMonitor == null) ||
            vm.LastSelectedWallpaper is not { ImageWidth: int imgW, ImageHeight: int imgH } ||
            imgW <= 0 || imgH <= 0 ||
            PreviewImage.Bounds.Width <= 0 || PreviewImage.Bounds.Height <= 0)
        {
            vm.ClearPendingCrop();
            return;
        }

        double sx = imgW / PreviewImage.Bounds.Width;   // same ratios as SetCroppedWallpaper
        double sy = imgH / PreviewImage.Bounds.Height;

        vm.SetPendingCrop(
            (int)(Canvas.GetLeft(DragRect) * sx),
            (int)(Canvas.GetTop(DragRect) * sy),
            (int)(DragRect.Width * sx),
            (int)(DragRect.Height * sy),
            vm.AllMonitorsMode ? null : vm.LastSelMonitor.MonitorIdPath); // null = spans all monitors
    }



    // HOTKEY STUFF ====================================================================

    // set as background (same flow as clicking the button, incl. anti-spam delay)
    public void HotkeySetBackground()
    {
        if (!uniVM.SetBackgroundButtonEnabled) return;
        OnSetWallpaperClicked(null, null!);
    }

    // Esc - close whatever is "on top", in priority order:
    // enlarged preview -> filter popup -> settings -> autoset tray
    public void HotkeyEscape()
    {
        if (DataContext is not MainWindowViewModel vm) return;

        if (vm.EnlargeRequested) { vm.CloseEnlarged(); return; } // also cancels one still loading
        if (vm.IsFilterOpen) { vm.IsFilterOpen = false; return; }
        if (vm.SettingsViewVisibility) { vm.settingsButton(); return; }
        if (vm.IsAutoSetVisible) { vm.IsAutoSetVisible = false; return; }
    }

    // toggle between One / All monitor mode
    public void HotkeyToggleMonitorMode()
    {
        if (SelectOneToggle.IsChecked == true) SelectAllToggle.IsChecked = true;
        else SelectOneToggle.IsChecked = true;
    }

    // 1-4 - select monitor N directly (same flow as tapping its rectangle)
    public void HotkeySelectMonitor(object? parameter)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (int.TryParse(parameter?.ToString(), out int idx) && idx >= 1 && idx <= vm.MonitorList.Count)
        {
            SelectMonitor(vm.MonitorList[idx - 1]);
        }
    }

}