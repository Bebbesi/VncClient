using System.Runtime.InteropServices;
using static Vnc.Linux.Gtk;

namespace Vnc.Linux;

/// <summary>Application lifetime and small helpers for building widgets.</summary>
internal static class Ui
{
    private static nint _loop;
    private static readonly List<nint> Open = [];

    public static void Initialize()
    {
        setenv("GTK_THEME", "Adwaita:dark", 1);
        g_set_prgname("vncsuite"); // the window class, for window rules and the .desktop file
        if (gtk_init_check() == 0)
            throw new InvalidOperationException("GTK could not open a display. Is this a graphical session?");

        using var stream = typeof(Ui).Assembly.GetManifestResourceStream("style.css")!;
        nint provider = gtk_css_provider_new();
        gtk_css_provider_load_from_data(provider, new StreamReader(stream).ReadToEnd(), -1);
        // Above the user's own gtk.css, so that a desktop theme cannot half-restyle the windows.
        gtk_style_context_add_provider_for_display(gdk_display_get_default(), provider, 801);
        _loop = g_main_loop_new(0, 0);
    }

    public static void Run()
    {
        if (Open.Count > 0) g_main_loop_run(_loop);
    }

    /// <summary>Processes events for a while without the main loop, for the self-test.</summary>
    public static void Pump(TimeSpan duration)
    {
        long end = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        while (Environment.TickCount64 < end)
        {
            while (g_main_context_iteration(0, 0) != 0 && Environment.TickCount64 < end) { }
            Thread.Sleep(5);
        }
    }

    public static void CloseAll()
    {
        foreach (nint window in Open.ToArray()) gtk_window_close(window);
    }

    /// <summary>A borderless window; its toolbar is part of the content.</summary>
    public static nint Window(string title, int width, int height, Action destroyed)
    {
        nint window = gtk_window_new();
        gtk_window_set_title(window, title);
        gtk_window_set_default_size(window, width, height);
        gtk_window_set_decorated(window, 0);
        Open.Add(window);
        Connect<Signal>(window, "destroy", (_, _) =>
        {
            destroyed();
            Open.Remove(window);
            if (Open.Count == 0) g_main_loop_quit(_loop);
        });
        return window;
    }

    /// <summary>A toolbar with only a close button: minimise and maximise mean little when tiling.</summary>
    public static nint HeaderBar()
    {
        nint bar = gtk_header_bar_new();
        gtk_header_bar_set_decoration_layout(bar, ":close");
        return bar;
    }

    public static nint Box(int orientation, int spacing, params nint[] children)
    {
        nint box = gtk_box_new(orientation, spacing);
        foreach (nint child in children) gtk_box_append(box, child);
        return box;
    }

    public static nint Label(string text, string? style = null, bool wrap = false)
    {
        nint label = gtk_label_new(text);
        gtk_label_set_xalign(label, 0);
        if (style is not null) gtk_widget_add_css_class(label, style);
        if (wrap)
        {
            gtk_label_set_wrap(label, 1);
            gtk_label_set_max_width_chars(label, 40);
        }
        return label;
    }

    public static nint Button(string label, Action clicked, string? style = null)
    {
        nint button = gtk_button_new_with_label(label);
        if (style is not null) gtk_widget_add_css_class(button, style);
        Connect<Signal>(button, "clicked", (_, _) => clicked());
        return button;
    }

    public static nint Toggle(string label, bool active, Action<bool> changed)
    {
        nint button = gtk_toggle_button_new_with_label(label);
        gtk_widget_add_css_class(button, "tool");
        gtk_toggle_button_set_active(button, active ? 1 : 0);
        Connect<Signal>(button, "toggled", (b, _) => changed(gtk_toggle_button_get_active(b) != 0));
        return button;
    }

    public static nint DropDown(IReadOnlyList<string> items, int selected)
    {
        var strings = items.Select(Marshal.StringToCoTaskMemUTF8).Append(0).ToArray();
        nint dropDown = gtk_drop_down_new_from_strings(strings); // GTK copies them
        foreach (nint s in strings) Marshal.FreeCoTaskMem(s);
        gtk_drop_down_set_selected(dropDown, (uint)Math.Clamp(selected, 0, items.Count - 1));
        return dropDown;
    }

    public static nint Scrolled(nint child)
    {
        nint scrolled = gtk_scrolled_window_new();
        gtk_scrolled_window_set_child(scrolled, child);
        gtk_scrolled_window_set_policy(scrolled, PolicyNever, PolicyAutomatic);
        return scrolled;
    }

    public static void Fill(nint list, IEnumerable<string> lines)
    {
        for (nint row; (row = gtk_list_box_get_row_at_index(list, 0)) != 0;) gtk_list_box_remove(list, row);
        foreach (string line in lines) gtk_list_box_append(list, Label(line));
    }

    public static string Value(nint editable) => Text(gtk_editable_get_text(editable));

    public static void Margins(nint widget, int horizontal, int vertical)
    {
        gtk_widget_set_margin_start(widget, horizontal);
        gtk_widget_set_margin_end(widget, horizontal);
        gtk_widget_set_margin_top(widget, vertical);
        gtk_widget_set_margin_bottom(widget, vertical);
    }

    public static nint Spaced(nint widget, int top)
    {
        gtk_widget_set_margin_top(widget, top);
        return widget;
    }

    public static nint Expanding(nint widget, bool horizontal = true, bool vertical = false)
    {
        if (horizontal) gtk_widget_set_hexpand(widget, 1);
        if (vertical) gtk_widget_set_vexpand(widget, 1);
        return widget;
    }
}
