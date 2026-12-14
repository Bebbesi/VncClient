using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vnc.Protocol;

namespace Vnc.App;

public partial class RemoteWindow : ChromeWindow
{
    private readonly VncClient _client;
    private readonly KeyboardForwarder _keyboard;
    private readonly ScreenShortcuts _shortcuts;
    private readonly Settings _settings = Settings.Current;
    private readonly bool _viewOnly;
    private WriteableBitmap _bitmap = null!;
    private WindowState _restoreState;
    private bool _fullScreen, _connected = true;
    private int _buttons, _wheel;
    private string _clipboard = "";

    public RemoteWindow(VncClient client, bool viewOnly)
    {
        InitializeComponent();
        _client = client;
        _viewOnly = viewOnly;
        _shortcuts = new ScreenShortcuts(client.SendKey, () => client.Screens?.Names.Count ?? 0, client.SelectScreen);
        _keyboard = new KeyboardForwarder(_shortcuts, () => Dispatcher.BeginInvoke(ToggleFullScreen))
        {
            SystemKeys = _settings.SystemKeys,
        };

        Title = $"{client.Name} - VNC";
        NameText.Text = client.Name + (viewOnly ? "  (view only)" : "") + "   ";
        FitButton.IsChecked = _settings.FitToWindow;
        SystemKeysButton.IsChecked = _settings.SystemKeys;
        SystemKeysButton.Visibility = SasButton.Visibility = viewOnly ? Visibility.Collapsed : Visibility.Visible;
        CreateBitmap(client.Width, client.Height);

        var area = SystemParameters.WorkArea;
        // Not Math.Clamp: on small or heavily scaled screens the limit is below the preferred minimum.
        Width = Math.Min(Math.Max(client.Width, 900), area.Width * 0.9);
        Height = Math.Min(Math.Max(client.Height + 37, 560), area.Height * 0.9);

        if (!viewOnly)
        {
            Surface.Cursor = DotCursor.Create();
            Surface.MouseMove += OnMouse;
            Surface.MouseDown += OnMouse;
            Surface.MouseUp += OnMouse;
            Surface.MouseWheel += OnWheel;
        }
        PreviewMouseMove += RevealBar;
        Activated += OnActivated;
        Deactivated += OnDeactivated;
        DpiChanged += (_, _) => ApplyScaling();

        client.Updated += rects => Dispatcher.Invoke(() => Draw(rects));
        client.ScreensChanged += () => Dispatcher.BeginInvoke(ShowScreens);
        client.Resized += () => Dispatcher.Invoke(() => CreateBitmap(client.Width, client.Height));
        client.ClipboardReceived += text => Dispatcher.BeginInvoke(() => SetClipboard(text));
        client.Bell += () => System.Media.SystemSounds.Beep.Play();
        client.Closed += error => Dispatcher.BeginInvoke(() => OnLost(error));
        client.Start();
    }

    public static void Open(VncClient client, bool viewOnly)
    {
        try
        {
            new RemoteWindow(client, viewOnly).Show();
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private void CreateBitmap(int width, int height)
    {
        _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
        Surface.Source = _bitmap;
        SizeText.Text = $"{width} × {height}";
        ApplyScaling();
    }

    private void Draw(IReadOnlyList<RfbRect> rects)
    {
        foreach (var r in rects)
        {
            if (r.Width > 0 && r.Height > 0)
                _bitmap.WritePixels(new Int32Rect(r.X, r.Y, r.Width, r.Height),
                    _client.Framebuffer, _client.Width * 4, r.X, r.Y);
        }
    }

    private void ApplyScaling()
    {
        bool fit = _settings.FitToWindow;
        var dpi = VisualTreeHelper.GetDpi(this);
        Viewport.HorizontalScrollBarVisibility = Viewport.VerticalScrollBarVisibility =
            fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        // At actual size one remote pixel covers exactly one physical pixel.
        Surface.Width = fit ? double.NaN : _bitmap.PixelWidth / dpi.DpiScaleX;
        Surface.Height = fit ? double.NaN : _bitmap.PixelHeight / dpi.DpiScaleY;
        Surface.Stretch = fit ? Stretch.Uniform : Stretch.Fill;
        RenderOptions.SetBitmapScalingMode(Surface, fit ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
    }

    // Toolbar

    private void ShowScreens()
    {
        var screens = _client.Screens;
        ScreenBar.Children.Clear();
        ScreenBar.Visibility = screens is { Names.Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;
        if (screens is not { Names.Count: > 1 }) return;

        void Add(int index, string label, string tip)
        {
            var button = new ToggleButton
            {
                Style = (Style)FindResource("ToolToggle"), Content = label, MinWidth = 30, Focusable = false,
                IsChecked = screens.Current == index, ToolTip = tip,
            };
            button.Click += (_, _) =>
            {
                button.IsChecked = screens.Current == index; // the host's next list moves the mark
                _client.SelectScreen(index);
            };
            ScreenBar.Children.Add(button);
        }

        if (screens.HasAll) Add(-1, "All", "All screens at once");
        for (int i = 0; i < screens.Names.Count; i++)
            Add(i, $"{i + 1}", i < 9 && !_viewOnly ? $"{screens.Names[i]}\nWindows key + {i + 1}" : screens.Names[i]);
    }

    private void OnFit(object sender, RoutedEventArgs e)
    {
        _settings.FitToWindow = FitButton.IsChecked == true;
        _settings.Save();
        ApplyScaling();
    }

    private void OnSystemKeys(object sender, RoutedEventArgs e)
    {
        _keyboard.ReleaseAll();
        _settings.SystemKeys = _keyboard.SystemKeys = SystemKeysButton.IsChecked == true;
        _settings.Save();
    }

    private void OnCtrlAltDel(object sender, RoutedEventArgs e)
    {
        uint[] keys = [Keysym.ControlL, Keysym.AltL, Keysym.Delete];
        foreach (uint key in keys) _client.SendKey(key, true);
        foreach (uint key in keys.Reverse()) _client.SendKey(key, false);
    }

    private void OnFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen)
        {
            _restoreState = WindowState;
            // Leaving maximised first makes Windows size the borderless window over the taskbar.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _restoreState;
        }
        Grid.SetRow(Viewport, _fullScreen ? 0 : 1);
        Grid.SetRowSpan(Viewport, _fullScreen ? 2 : 1);
        Bar.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        CaptionButtons.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        FullScreenButton.Content = _fullScreen ? "Exit full screen" : "Full screen";
        FitToScreen();
    }

    private void RevealBar(object sender, MouseEventArgs e)
    {
        if (!_fullScreen) return;
        double y = e.GetPosition(this).Y;
        if (y <= 2) Bar.Visibility = Visibility.Visible;
        else if (y > Bar.Height + 8) Bar.Visibility = Visibility.Collapsed;
    }

    // Pointer

    private bool TryMap(MouseEventArgs e, out int x, out int y)
    {
        x = y = 0;
        if (!_connected || Surface.ActualWidth <= 0 || Surface.ActualHeight <= 0) return false;
        var p = e.GetPosition(Surface);
        x = (int)(p.X * _bitmap.PixelWidth / Surface.ActualWidth);
        y = (int)(p.Y * _bitmap.PixelHeight / Surface.ActualHeight);
        return true;
    }

    private void OnMouse(object sender, MouseEventArgs e)
    {
        int buttons = (e.LeftButton == MouseButtonState.Pressed ? 1 : 0)
                    | (e.MiddleButton == MouseButtonState.Pressed ? 2 : 0)
                    | (e.RightButton == MouseButtonState.Pressed ? 4 : 0);
        // Capture keeps a drag going when the pointer leaves the picture.
        if (buttons != 0 && _buttons == 0) Surface.CaptureMouse();
        else if (buttons == 0 && Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
        _buttons = buttons;
        if (buttons != 0) _shortcuts.Flush(); // Super+drag needs Super down on the host
        if (TryMap(e, out int x, out int y)) _client.SendPointer(x, y, buttons);
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (!TryMap(e, out int x, out int y)) return;
        _shortcuts.Flush();
        // Touchpads report many small deltas; one notch is sent per 120.
        if (Math.Sign(e.Delta) != Math.Sign(_wheel)) _wheel = 0;
        _wheel += e.Delta;
        int button = _wheel > 0 ? 8 : 16;
        int notches = Math.Abs(_wheel) / 120;
        _wheel %= 120;
        for (; notches > 0; notches--)
        {
            _client.SendPointer(x, y, _buttons | button);
            _client.SendPointer(x, y, _buttons);
        }
    }

    // Focus and clipboard

    private void OnActivated(object? sender, EventArgs e)
    {
        if (_viewOnly || !_connected) return;
        _keyboard.Start();
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() is { } text && text != _clipboard && text.Length <= 1 << 20)
            {
                _clipboard = text;
                _client.SendClipboard(text);
            }
        }
        catch (ExternalException) { } // another program is holding the clipboard
    }

    private void OnDeactivated(object? sender, EventArgs e) => _keyboard.Stop();

    private void SetClipboard(string text)
    {
        text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (text.Length == 0 || text == _clipboard) return;
        _clipboard = text;
        try
        {
            Clipboard.SetDataObject(text, true);
        }
        catch (ExternalException) { }
    }

    private void OnLost(string? error)
    {
        _connected = false;
        _keyboard.Stop();
        if (error is null) return; // closed from this side
        LostText.Text = error;
        Lost.Visibility = Visibility.Visible;
        Bar.Visibility = Visibility.Visible;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _connected = false;
        _keyboard.Dispose();
        _client.Dispose();
    }
}
