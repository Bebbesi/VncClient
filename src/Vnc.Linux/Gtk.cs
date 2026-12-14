using System.Runtime.InteropServices;

namespace Vnc.Linux;

/// <summary>The part of the GTK 4 C API this program uses.</summary>
internal static class Gtk
{
    private const string Lib = "libgtk-4.so.1";
    private const string GObject = "libgobject-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";

    public const int Horizontal = 0, Vertical = 1;
    public const int AlignFill = 0, AlignStart = 1, AlignEnd = 2, AlignCenter = 3;
    public const int PolicyAutomatic = 1, PolicyNever = 2;
    public const int FitFill = 0, FitContain = 1;
    public const int PhaseCapture = 1;
    public const int EventButtonPress = 2, EventButtonRelease = 3;
    public const int ScrollBothAxes = 3, ScrollUnitSurface = 1;
    public const int MemoryBgraPremultiplied = 0;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void Signal(nint instance, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void ObjectSignal(nint instance, nint argument, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int CloseSignal(nint window, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int KeyPressed(nint controller, uint keyval, uint keycode, uint state, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void KeyReleased(nint controller, uint keyval, uint keycode, uint state, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void PointerMoved(nint controller, double x, double y, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int Scrolled(nint controller, double dx, double dy, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int EventReceived(nint controller, nint gdkEvent, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void AsyncReady(nint source, nint result, nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SourceFunc(nint data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyNotify(nint data, nint closure);

    private static readonly DestroyNotify ReleaseHandler = (data, _) => GCHandle.FromIntPtr(data).Free();
    private static readonly SourceFunc RunPosted = data =>
    {
        var handle = GCHandle.FromIntPtr(data);
        var action = (Action)handle.Target!;
        handle.Free();
        Guard(action);
        return 0;
    };

    /// <summary>Connects a signal, keeping the delegate alive for as long as the connection.</summary>
    public static void Connect<T>(nint instance, string signal, T handler) where T : Delegate
    {
        // An exception must never unwind into GLib, so every handler is wrapped.
        Delegate guarded = handler switch
        {
            Signal h => new Signal((i, d) => Guard(() => h(i, d))),
            ObjectSignal h => new ObjectSignal((i, a, d) => Guard(() => h(i, a, d))),
            KeyPressed h => new KeyPressed((c, v, k, s, d) => Guard(() => h(c, v, k, s, d))),
            KeyReleased h => new KeyReleased((c, v, k, s, d) => Guard(() => h(c, v, k, s, d))),
            PointerMoved h => new PointerMoved((c, x, y, d) => Guard(() => h(c, x, y, d))),
            Scrolled h => new Scrolled((c, x, y, d) => Guard(() => h(c, x, y, d))),
            EventReceived h => new EventReceived((c, e, d) => Guard(() => h(c, e, d))),
            _ => throw new ArgumentException($"Unsupported handler type {typeof(T).Name}."),
        };
        var handle = GCHandle.Alloc(guarded);
        g_signal_connect_data(instance, signal, Marshal.GetFunctionPointerForDelegate(guarded),
            GCHandle.ToIntPtr(handle), ReleaseHandler, 0);
    }

    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
        }
    }

    private static int Guard(Func<int> handler)
    {
        try
        {
            return handler();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 0;
        }
    }

    /// <summary>Runs an action on the interface thread. Safe to call from any thread.</summary>
    public static void Post(Action action) => g_idle_add(RunPosted, GCHandle.ToIntPtr(GCHandle.Alloc(action)));

    public static string Text(nint utf8) => Marshal.PtrToStringUTF8(utf8) ?? "";

    [DllImport("libc.so.6")] public static extern int setenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    [DllImport(GObject)] private static extern ulong g_signal_connect_data(nint instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, nint handler, nint data, DestroyNotify destroy, int flags);
    [DllImport(GObject)] public static extern void g_object_unref(nint obj);
    [DllImport(GLib)] private static extern uint g_idle_add(SourceFunc function, nint data);
    [DllImport(GLib)] public static extern nint g_main_loop_new(nint context, int running);
    [DllImport(GLib)] public static extern void g_main_loop_run(nint loop);
    [DllImport(GLib)] public static extern void g_main_loop_quit(nint loop);
    [DllImport(GLib)] public static extern void g_free(nint memory);
    [DllImport(GLib)] public static extern void g_set_prgname([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(GLib)] public static extern int g_main_context_iteration(nint context, int mayBlock);
    [DllImport(GLib)] public static extern nint g_bytes_new(nint data, nuint size);
    [DllImport(GLib)] public static extern void g_bytes_unref(nint bytes);

    [DllImport(Lib)] public static extern int gtk_init_check();
    [DllImport(Lib)] public static extern uint gtk_get_major_version();
    [DllImport(Lib)] public static extern uint gtk_get_minor_version();

    [DllImport(Lib)] public static extern nint gtk_window_new();
    [DllImport(Lib)] public static extern void gtk_window_set_title(nint window, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Lib)] public static extern void gtk_window_set_default_size(nint window, int width, int height);
    [DllImport(Lib)] public static extern void gtk_window_set_child(nint window, nint child);
    [DllImport(Lib)] public static extern void gtk_window_set_decorated(nint window, int decorated);
    [DllImport(Lib)] public static extern void gtk_window_present(nint window);
    [DllImport(Lib)] public static extern void gtk_window_close(nint window);
    [DllImport(Lib)] public static extern void gtk_window_fullscreen(nint window);
    [DllImport(Lib)] public static extern void gtk_window_unfullscreen(nint window);
    [DllImport(Lib)] public static extern int gtk_window_is_active(nint window);

    [DllImport(Lib)] public static extern void gtk_widget_set_hexpand(nint widget, int expand);
    [DllImport(Lib)] public static extern void gtk_widget_set_vexpand(nint widget, int expand);
    [DllImport(Lib)] public static extern void gtk_widget_set_halign(nint widget, int align);
    [DllImport(Lib)] public static extern void gtk_widget_set_valign(nint widget, int align);
    [DllImport(Lib)] public static extern void gtk_widget_set_margin_top(nint widget, int margin);
    [DllImport(Lib)] public static extern void gtk_widget_set_margin_bottom(nint widget, int margin);
    [DllImport(Lib)] public static extern void gtk_widget_set_margin_start(nint widget, int margin);
    [DllImport(Lib)] public static extern void gtk_widget_set_margin_end(nint widget, int margin);
    [DllImport(Lib)] public static extern void gtk_widget_set_size_request(nint widget, int width, int height);
    [DllImport(Lib)] public static extern void gtk_widget_add_css_class(nint widget, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] public static extern void gtk_widget_remove_css_class(nint widget, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] public static extern void gtk_widget_set_sensitive(nint widget, int sensitive);
    [DllImport(Lib)] public static extern void gtk_widget_set_visible(nint widget, int visible);
    [DllImport(Lib)] public static extern int gtk_widget_get_visible(nint widget);
    [DllImport(Lib)] public static extern int gtk_widget_grab_focus(nint widget);
    [DllImport(Lib)] public static extern void gtk_widget_set_focusable(nint widget, int focusable);
    [DllImport(Lib)] public static extern void gtk_widget_set_focus_on_click(nint widget, int focus);
    [DllImport(Lib)] public static extern int gtk_widget_get_width(nint widget);
    [DllImport(Lib)] public static extern int gtk_widget_get_height(nint widget);
    [DllImport(Lib)] public static extern int gtk_widget_get_scale_factor(nint widget);
    [DllImport(Lib)] public static extern void gtk_widget_add_controller(nint widget, nint controller);
    [DllImport(Lib)] public static extern void gtk_widget_set_cursor(nint widget, nint cursor);
    [DllImport(Lib)] public static extern void gtk_widget_set_tooltip_text(nint widget, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Lib)] public static extern nint gtk_native_get_surface(nint native);
    [DllImport(Lib)] public static extern double gdk_surface_get_scale(nint surface);

    [DllImport(Lib)] public static extern nint gtk_box_new(int orientation, int spacing);
    [DllImport(Lib)] public static extern void gtk_box_append(nint box, nint child);
    [DllImport(Lib)] public static extern void gtk_box_remove(nint box, nint child);
    [DllImport(Lib)] public static extern nint gtk_widget_get_first_child(nint widget);

    [DllImport(Lib)] public static extern nint gtk_label_new([MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Lib)] public static extern void gtk_label_set_text(nint label, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Lib)] public static extern void gtk_label_set_xalign(nint label, float align);
    [DllImport(Lib)] public static extern void gtk_label_set_wrap(nint label, int wrap);
    [DllImport(Lib)] public static extern void gtk_label_set_selectable(nint label, int selectable);
    [DllImport(Lib)] public static extern void gtk_label_set_max_width_chars(nint label, int chars);
    [DllImport(Lib)] public static extern void gtk_label_set_ellipsize(nint label, int mode);

    [DllImport(Lib)] public static extern nint gtk_button_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Lib)] public static extern void gtk_button_set_label(nint button, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Lib)] public static extern nint gtk_toggle_button_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Lib)] public static extern int gtk_toggle_button_get_active(nint button);
    [DllImport(Lib)] public static extern void gtk_toggle_button_set_active(nint button, int active);
    [DllImport(Lib)] public static extern nint gtk_check_button_new_with_label([MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Lib)] public static extern int gtk_check_button_get_active(nint button);
    [DllImport(Lib)] public static extern void gtk_check_button_set_active(nint button, int active);

    [DllImport(Lib)] public static extern nint gtk_entry_new();
    [DllImport(Lib)] public static extern nint gtk_password_entry_new();
    [DllImport(Lib)] public static extern nint gtk_editable_get_text(nint editable);
    [DllImport(Lib)] public static extern void gtk_editable_set_text(nint editable, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(Lib)] public static extern nint gtk_drop_down_new_from_strings(nint[] strings);
    [DllImport(Lib)] public static extern uint gtk_drop_down_get_selected(nint dropDown);
    [DllImport(Lib)] public static extern void gtk_drop_down_set_selected(nint dropDown, uint position);

    [DllImport(Lib)] public static extern nint gtk_list_box_new();
    [DllImport(Lib)] public static extern void gtk_list_box_append(nint list, nint child);
    [DllImport(Lib)] public static extern void gtk_list_box_remove(nint list, nint child);
    [DllImport(Lib)] public static extern nint gtk_list_box_get_row_at_index(nint list, int index);
    [DllImport(Lib)] public static extern nint gtk_list_box_get_selected_row(nint list);
    [DllImport(Lib)] public static extern int gtk_list_box_row_get_index(nint row);

    [DllImport(Lib)] public static extern nint gtk_scrolled_window_new();
    [DllImport(Lib)] public static extern void gtk_scrolled_window_set_child(nint window, nint child);
    [DllImport(Lib)] public static extern void gtk_scrolled_window_set_policy(nint window, int horizontal, int vertical);

    [DllImport(Lib)] public static extern nint gtk_header_bar_new();
    [DllImport(Lib)] public static extern void gtk_header_bar_set_decoration_layout(nint bar, [MarshalAs(UnmanagedType.LPUTF8Str)] string layout);
    [DllImport(Lib)] public static extern void gtk_header_bar_pack_start(nint bar, nint child);
    [DllImport(Lib)] public static extern void gtk_header_bar_pack_end(nint bar, nint child);
    [DllImport(Lib)] public static extern void gtk_header_bar_set_title_widget(nint bar, nint widget);

    [DllImport(Lib)] public static extern nint gtk_stack_new();
    [DllImport(Lib)] public static extern nint gtk_stack_add_named(nint stack, nint child, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] public static extern void gtk_stack_set_visible_child_name(nint stack, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(Lib)] public static extern nint gtk_picture_new();
    [DllImport(Lib)] public static extern void gtk_picture_set_paintable(nint picture, nint paintable);
    [DllImport(Lib)] public static extern void gtk_picture_set_can_shrink(nint picture, int canShrink);
    [DllImport(Lib)] public static extern void gtk_picture_set_content_fit(nint picture, int fit);
    [DllImport(Lib)] public static extern nint gdk_memory_texture_new(int width, int height, int format, nint bytes, nuint stride);
    [DllImport(Lib)] public static extern nint gdk_cursor_new_from_texture(nint texture, int hotspotX, int hotspotY, nint fallback);

    [DllImport(Lib)] public static extern nint gdk_display_get_default();
    [DllImport(Lib)] public static extern void gdk_display_beep(nint display);
    [DllImport(Lib)] public static extern nint gtk_css_provider_new();
    [DllImport(Lib)] public static extern void gtk_css_provider_load_from_data(nint provider, [MarshalAs(UnmanagedType.LPUTF8Str)] string data, nint length);
    [DllImport(Lib)] public static extern void gtk_style_context_add_provider_for_display(nint display, nint provider, uint priority);

    [DllImport(Lib)] public static extern nint gtk_event_controller_key_new();
    [DllImport(Lib)] public static extern nint gtk_event_controller_motion_new();
    [DllImport(Lib)] public static extern nint gtk_event_controller_scroll_new(int flags);
    [DllImport(Lib)] public static extern nint gtk_event_controller_legacy_new();
    [DllImport(Lib)] public static extern int gtk_event_controller_scroll_get_unit(nint controller);
    [DllImport(Lib)] public static extern void gtk_event_controller_set_propagation_phase(nint controller, int phase);
    [DllImport(Lib)] public static extern int gdk_event_get_event_type(nint gdkEvent);
    [DllImport(Lib)] public static extern uint gdk_button_event_get_button(nint gdkEvent);
    [DllImport(Lib)] public static extern uint gdk_keyval_to_unicode(uint keyval);
    [DllImport(Lib)] public static extern void gdk_toplevel_inhibit_system_shortcuts(nint toplevel, nint gdkEvent);
    [DllImport(Lib)] public static extern void gdk_toplevel_restore_system_shortcuts(nint toplevel);

    [DllImport(Lib)] public static extern nint gdk_display_get_clipboard(nint display);
    [DllImport(Lib)] public static extern void gdk_clipboard_set_text(nint clipboard, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Lib)] public static extern void gdk_clipboard_read_text_async(nint clipboard, nint cancellable, AsyncReady callback, nint data);
    [DllImport(Lib)] public static extern nint gdk_clipboard_read_text_finish(nint clipboard, nint result, nint error);
}
