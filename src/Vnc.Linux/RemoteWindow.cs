using System.Text;
using Vnc.App;
using Vnc.Protocol;
using static Vnc.Linux.Gtk;
using static Vnc.Linux.Ui;

namespace Vnc.Linux;

internal sealed class RemoteWindow
{
    private const uint ReturnKey = 0xFF0D, ControlMask = 4, AltMask = 8;

    private readonly VncClient _client;
    private readonly Settings _settings = Settings.Current;
    private readonly bool _viewOnly;
    private readonly nint _window, _bar, _title, _pages, _scrolled, _picture, _lostText, _fullScreenButton, _screenBar;
    private readonly ScreenShortcuts _shortcuts;
    private readonly Dictionary<uint, uint> _held = []; // hardware keycode to the keysym sent
    private readonly object _frameLock = new();
    private readonly Gtk.AsyncReady _clipboardRead;
    private uint[] _front = [];
    private int _width, _height;
    private bool _framePending, _fullScreen, _closed, _connected = true;
    private int _buttons;
    private double _pointerX, _pointerY, _wheelX, _wheelY;
    private uint _dead;
    private string _clipboard = "";

    /// <summary>Frames put on screen so far, for the self-test.</summary>
    public int Frames { get; private set; }

    public static RemoteWindow Open(VncClient client, bool viewOnly)
    {
        try
        {
            return new RemoteWindow(client, viewOnly);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private RemoteWindow(VncClient client, bool viewOnly)
    {
        _client = client;
        _viewOnly = viewOnly;
        _shortcuts = new ScreenShortcuts(client.SendKey, () => client.Screens?.Names.Count ?? 0, client.SelectScreen);
        _clipboardRead = OnClipboardRead;
        _window = Window($"{client.Name} - VNC", Math.Clamp(client.Width, 900, 1600),
            Math.Clamp(client.Height + 37, 560, 960), Closed);

        _bar = HeaderBar();
        _title = Label("", "title");
        gtk_label_set_ellipsize(_title, 3);
        gtk_header_bar_pack_start(_bar, _title);
        gtk_header_bar_set_title_widget(_bar, Label(""));

        _fullScreenButton = Button("Full screen", ToggleFullScreen);
        gtk_widget_set_tooltip_text(_fullScreenButton, "Ctrl+Alt+Enter");
        var tools = new List<nint> { Button("Disconnect", () => gtk_window_close(_window)) };
        if (!viewOnly)
        {
            tools.Add(Button("Ctrl+Alt+Del", SendCtrlAltDel));
            tools.Add(Toggle("System keys", _settings.SystemKeys, SetSystemKeys));
        }
        tools.Add(_fullScreenButton);
        tools.Add(Toggle("Fit to window", _settings.FitToWindow, fit =>
        {
            _settings.FitToWindow = fit;
            _settings.Save();
            ApplyScaling();
        }));
        foreach (nint tool in tools) // packed from the right
        {
            gtk_widget_set_focusable(tool, 0);
            gtk_header_bar_pack_end(_bar, tool);
        }
        _screenBar = Box(Horizontal, 0);
        gtk_widget_set_margin_end(_screenBar, 16);
        gtk_header_bar_pack_end(_bar, _screenBar);

        _picture = gtk_picture_new();
        _scrolled = Expanding(Scrolled(_picture), vertical: true);
        gtk_widget_add_css_class(_scrolled, "view");

        _lostText = Label("", "muted", wrap: true);
        nint lost = Box(Vertical, 10, Label("Disconnected", "heading"), _lostText,
            Button("Close", () => gtk_window_close(_window)));
        gtk_widget_set_halign(lost, AlignCenter);
        gtk_widget_set_valign(lost, AlignCenter);

        _pages = Expanding(gtk_stack_new(), vertical: true);
        gtk_stack_add_named(_pages, _scrolled, "view");
        gtk_stack_add_named(_pages, lost, "lost");
        gtk_window_set_child(_window, Box(Vertical, 0, _bar, _pages));

        Resize();
        AddControllers();
        Connect<ObjectSignal>(_window, "notify::is-active", (_, _, _) => OnActiveChanged());

        client.Updated += OnUpdated;
        client.ScreensChanged += () => Post(ShowScreens);
        client.Resized += () => Post(Resize);
        client.ClipboardReceived += text => Post(() => SetClipboard(text));
        client.Bell += () => Post(() => gdk_display_beep(gdk_display_get_default()));
        client.Closed += error => Post(() => OnLost(error));

        gtk_window_present(_window);
        if (_settings.SystemKeys) SetSystemKeys(true);
        client.Start();
    }

    // Frames

    /// <summary>Runs on the receive thread: copy what changed, and ask for one redraw.</summary>
    private void OnUpdated(IReadOnlyList<RfbRect> rects)
    {
        lock (_frameLock)
        {
            var source = _client.Framebuffer;
            if (_front.Length != source.Length)
            {
                _front = new uint[source.Length];
                Array.Fill(_front, 0xFF000000u);
            }
            (_width, _height) = (_client.Width, _client.Height);
            foreach (var r in rects)
            for (int y = r.Y; y < r.Y + r.Height; y++)
            {
                int start = y * _width + r.X;
                for (int i = start; i < start + r.Width; i++)
                    _front[i] = source[i] | 0xFF000000u;
            }
            if (_framePending) return;
            _framePending = true;
        }
        Post(Present);
    }

    private unsafe void Present()
    {
        nint texture;
        lock (_frameLock)
        {
            _framePending = false;
            if (_closed || _front.Length == 0) return;
            fixed (uint* pixels = _front)
            {
                nint bytes = g_bytes_new((nint)pixels, (nuint)_front.Length * 4);
                texture = gdk_memory_texture_new(_width, _height, MemoryBgraPremultiplied, bytes, (nuint)_width * 4);
                g_bytes_unref(bytes);
            }
        }
        gtk_picture_set_paintable(_picture, texture);
        g_object_unref(texture);
        Frames++;
    }

    private void Resize()
    {
        if (_closed) return;
        gtk_label_set_text(_title, $"{_client.Name}{(_viewOnly ? "  (view only)" : "")}   {_client.Width} × {_client.Height}");
        ApplyScaling();
    }

    private double Scale()
    {
        nint surface = gtk_native_get_surface(_window);
        if (surface != 0)
        {
            try
            {
                return gdk_surface_get_scale(surface); // fractional scales, GTK 4.12 and later
            }
            catch (EntryPointNotFoundException) { }
        }
        return Math.Max(1, gtk_widget_get_scale_factor(_window));
    }

    private void ApplyScaling()
    {
        bool fit = _settings.FitToWindow;
        gtk_picture_set_can_shrink(_picture, fit ? 1 : 0);
        gtk_picture_set_content_fit(_picture, fit ? FitContain : FitFill);
        gtk_scrolled_window_set_policy(_scrolled, fit ? PolicyNever : PolicyAutomatic, fit ? PolicyNever : PolicyAutomatic);
        gtk_widget_set_halign(_picture, fit ? AlignFill : AlignCenter);
        gtk_widget_set_valign(_picture, fit ? AlignFill : AlignCenter);
        double scale = Scale();
        gtk_widget_set_size_request(_picture,
            fit ? -1 : (int)Math.Round(_client.Width / scale), fit ? -1 : (int)Math.Round(_client.Height / scale));
    }

    // Toolbar

    private void ShowScreens()
    {
        if (_closed) return;
        for (nint child; (child = gtk_widget_get_first_child(_screenBar)) != 0;) gtk_box_remove(_screenBar, child);
        if (_client.Screens is not { Names.Count: > 1 } screens) return;

        void Add(int index, string label, string tip)
        {
            nint button = Button(label, () => _client.SelectScreen(index), "tool");
            if (screens.Current == index) gtk_widget_add_css_class(button, "current");
            gtk_widget_set_focusable(button, 0);
            gtk_widget_set_tooltip_text(button, tip);
            gtk_box_append(_screenBar, button);
        }

        if (screens.HasAll) Add(-1, "All", "All screens at once");
        for (int i = 0; i < screens.Names.Count; i++)
            Add(i, $"{i + 1}", i < 9 && !_viewOnly ? $"{screens.Names[i]}\nSuper+{i + 1}" : screens.Names[i]);
    }

    private void SetSystemKeys(bool on)
    {
        _settings.SystemKeys = on;
        _settings.Save();
        nint surface = gtk_native_get_surface(_window);
        if (surface == 0 || _viewOnly) return;
        if (on) gdk_toplevel_inhibit_system_shortcuts(surface, 0);
        else gdk_toplevel_restore_system_shortcuts(surface);
    }

    private void SendCtrlAltDel()
    {
        uint[] keys = [Keysym.ControlL, Keysym.AltL, Keysym.Delete];
        foreach (uint key in keys) _client.SendKey(key, true);
        foreach (uint key in keys.Reverse()) _client.SendKey(key, false);
    }

    private void ToggleFullScreen()
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen) gtk_window_fullscreen(_window);
        else gtk_window_unfullscreen(_window);
        gtk_widget_set_visible(_bar, _fullScreen ? 0 : 1);
        gtk_button_set_label(_fullScreenButton, _fullScreen ? "Exit full screen" : "Full screen");
    }

    // Input

    private void AddControllers()
    {
        nint keys = gtk_event_controller_key_new();
        gtk_event_controller_set_propagation_phase(keys, PhaseCapture);
        Connect<KeyPressed>(keys, "key-pressed", (_, keyval, keycode, state, _) => OnKey(keyval, keycode, state) ? 1 : 0);
        Connect<KeyReleased>(keys, "key-released", (_, _, keycode, _, _) =>
        {
            if (_held.Remove(keycode, out uint keysym)) _shortcuts.Key(keysym, false, Digit(keycode));
        });
        gtk_widget_add_controller(_window, keys);

        // In full screen the toolbar appears when the pointer touches the top edge.
        nint edge = gtk_event_controller_motion_new();
        gtk_event_controller_set_propagation_phase(edge, PhaseCapture);
        Connect<PointerMoved>(edge, "motion", (_, _, y, _) =>
        {
            if (!_fullScreen) return;
            if (y <= 2) gtk_widget_set_visible(_bar, 1);
            else if (y > 48) gtk_widget_set_visible(_bar, 0);
        });
        gtk_widget_add_controller(_window, edge);

        if (_viewOnly) return;

        nint motion = gtk_event_controller_motion_new();
        Connect<PointerMoved>(motion, "motion", (_, x, y, _) =>
        {
            (_pointerX, _pointerY) = (x, y);
            SendPointer(_buttons);
        });
        gtk_widget_add_controller(_picture, motion);

        nint buttons = gtk_event_controller_legacy_new();
        Connect<EventReceived>(buttons, "event", (_, gdkEvent, _) =>
        {
            int type = gdk_event_get_event_type(gdkEvent);
            if (type is not (EventButtonPress or EventButtonRelease)) return 0;
            // GDK numbers buttons left, middle, right, matching bits 0 to 2 of the VNC mask.
            uint button = gdk_button_event_get_button(gdkEvent);
            if (button is < 1 or > 3) return 0;
            int bit = 1 << (int)(button - 1);
            _buttons = type == EventButtonPress ? _buttons | bit : _buttons & ~bit;
            SendPointer(_buttons);
            return 1;
        });
        gtk_widget_add_controller(_picture, buttons);

        nint scroll = gtk_event_controller_scroll_new(ScrollBothAxes);
        gtk_event_controller_set_propagation_phase(scroll, PhaseCapture);
        Connect<Scrolled>(scroll, "scroll", (controller, dx, dy, _) =>
        {
            // Touchpads report pixels, wheels report notches.
            double unit = gtk_event_controller_scroll_get_unit(controller) == ScrollUnitSurface ? 40 : 1;
            Wheel(ref _wheelX, dx / unit, 32, 64);
            Wheel(ref _wheelY, dy / unit, 8, 16);
            return 1;
        });
        gtk_widget_add_controller(_picture, scroll);

        SetDotCursor();
    }

    private void Wheel(ref double total, double delta, int backward, int forward)
    {
        total += delta;
        for (; total <= -1; total += 1) Click(backward);
        for (; total >= 1; total -= 1) Click(forward);

        void Click(int bit)
        {
            SendPointer(_buttons | bit);
            SendPointer(_buttons);
        }
    }

    private void SendPointer(int buttons)
    {
        double width = gtk_widget_get_width(_picture), height = gtk_widget_get_height(_picture);
        if (!_connected || width <= 0 || height <= 0) return;
        double x = _pointerX, y = _pointerY;
        if (_settings.FitToWindow)
        {
            // The picture is letterboxed inside its widget.
            double scale = Math.Min(width / _client.Width, height / _client.Height);
            x = (x - (width - _client.Width * scale) / 2) / scale;
            y = (y - (height - _client.Height * scale) / 2) / scale;
        }
        else
        {
            x *= _client.Width / width;
            y *= _client.Height / height;
        }
        if (buttons != 0) _shortcuts.Flush(); // Super+drag needs Super down on the host
        _client.SendPointer((int)x, (int)y, buttons);
    }

    private unsafe void SetDotCursor()
    {
        const int size = 16;
        var pixels = new uint[size * size];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int distance = Math.Max(Math.Abs(x - 8), Math.Abs(y - 8));
            pixels[y * size + x] = distance <= 1 ? 0xFFFFFFFF : distance == 2 ? 0xFF000000 : 0;
        }
        fixed (uint* data = pixels)
        {
            nint bytes = g_bytes_new((nint)data, size * size * 4);
            nint texture = gdk_memory_texture_new(size, size, MemoryBgraPremultiplied, bytes, size * 4);
            nint cursor = gdk_cursor_new_from_texture(texture, 8, 8, 0);
            gtk_widget_set_cursor(_picture, cursor);
            g_object_unref(cursor);
            g_object_unref(texture);
            g_bytes_unref(bytes);
        }
    }

    /// <summary>The number row by position, whatever the layout makes those keys type.</summary>
    private static int Digit(uint keycode) => keycode is >= 10 and <= 18 ? (int)keycode - 9 : 0;

    private bool OnKey(uint keyval, uint keycode, uint state)
    {
        if (keyval == ReturnKey && (state & (ControlMask | AltMask)) == (ControlMask | AltMask))
        {
            ReleaseKeys();
            ToggleFullScreen();
            return true;
        }
        if (_viewOnly || !_connected) return false;

        if (_held.TryGetValue(keycode, out uint repeat))
        {
            _shortcuts.Key(repeat, true, Digit(keycode));
            return true;
        }

        // dead_grave to dead_diaeresis: hold the accent and combine it with the next letter.
        if (keyval is >= 0xFE50 and <= 0xFE57)
        {
            _dead = keyval;
            return true;
        }

        // GDK keyvals are X keysyms. Characters are sent in their Unicode form where one exists,
        // which every server understands; function and keypad keys go through unchanged.
        uint keysym = keyval;
        if (keyval is < 0xFE00 or >= 0x01000000)
        {
            uint code = gdk_keyval_to_unicode(keyval);
            if (code >= 0x20) keysym = Keysym.FromChar(Compose((int)code));
        }

        _held[keycode] = keysym;
        _shortcuts.Key(keysym, true, Digit(keycode));
        return true;
    }

    private int Compose(int codePoint)
    {
        if (_dead == 0) return codePoint;
        char mark = _dead switch
        {
            0xFE50 => '̀',
            0xFE51 => '́',
            0xFE52 => '̂',
            0xFE53 => '̃',
            0xFE57 => '̈',
            _ => '\0',
        };
        _dead = 0;
        if (mark == '\0' || codePoint > 0xFFFF || codePoint == ' ') return codePoint;
        string composed = $"{(char)codePoint}{mark}".Normalize(NormalizationForm.FormC);
        return composed.Length == 1 ? composed[0] : codePoint;
    }

    private void ReleaseKeys()
    {
        _shortcuts.Cancel();
        foreach (uint keysym in _held.Values) _shortcuts.Key(keysym, false);
        _held.Clear();
        _dead = 0;
    }

    // Focus and clipboard

    private void OnActiveChanged()
    {
        if (_closed) return;
        if (gtk_window_is_active(_window) == 0)
        {
            ReleaseKeys();
            return;
        }
        if (_settings.SystemKeys) SetSystemKeys(true);
        if (!_viewOnly && _connected)
            gdk_clipboard_read_text_async(gdk_display_get_clipboard(gdk_display_get_default()), 0, _clipboardRead, 0);
    }

    private void OnClipboardRead(nint clipboard, nint result, nint data)
    {
        nint pointer = gdk_clipboard_read_text_finish(clipboard, result, 0);
        if (pointer == 0) return;
        string text = Text(pointer);
        g_free(pointer);
        if (_closed || text == _clipboard || text.Length > 1 << 20) return;
        _clipboard = text;
        _client.SendClipboard(text);
    }

    private void SetClipboard(string text)
    {
        if (_closed || text.Length == 0 || text == _clipboard) return;
        _clipboard = text;
        gdk_clipboard_set_text(gdk_display_get_clipboard(gdk_display_get_default()), text);
    }

    private void OnLost(string? error)
    {
        _connected = false;
        if (_closed || error is null) return;
        _held.Clear();
        gtk_label_set_text(_lostText, error);
        gtk_stack_set_visible_child_name(_pages, "lost");
        gtk_widget_set_visible(_bar, 1);
    }

    private void Closed()
    {
        _closed = true;
        _connected = false;
        _client.Dispose();
    }
}
