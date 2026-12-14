using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Vnc.App;
using Vnc.Host;
using Vnc.Protocol;
using static Vnc.Linux.Gtk;
using static Vnc.Linux.Ui;

namespace Vnc.Linux;

internal sealed class MainWindow
{
    private readonly Settings _settings = Settings.Current;
    private readonly nint _window, _pages, _connectTab, _shareTab;
    private readonly nint _address, _password, _color, _viewOnly, _connect, _status, _recent;
    private readonly nint _hostPassword, _port, _output, _hostViewOnly, _localOnly, _share, _shareError;
    private readonly nint _hostSettings, _hostStatus, _hostAddresses, _clients, _disconnect, _activity;
    private readonly List<string> _outputs = [];
    private readonly List<string> _log = [];
    private string[] _connected = [];
    private CancellationTokenSource? _connecting;
    private LinuxHost? _host;
    private bool _closed;

    public MainWindow()
    {
        _window = Window("VNC", 840, 600, Close);

        nint bar = HeaderBar();
        gtk_header_bar_set_title_widget(bar, Label("VNC", "title"));

        // Connect page
        _address = gtk_entry_new();
        _password = gtk_password_entry_new();
        _color = DropDown(["Full colour", "65,536 colours (less bandwidth)", "256 colours (slow links)"], _settings.ColorMode);
        _viewOnly = gtk_check_button_new_with_label("View only");
        gtk_check_button_set_active(_viewOnly, _settings.ViewerViewOnly ? 1 : 0);
        _connect = Button("Connect", Connect_, "primary");
        _status = Label("", "muted", wrap: true);
        Connect<Signal>(_address, "activate", (_, _) => Connect_());
        Connect<Signal>(_password, "activate", (_, _) => Connect_());

        nint form = Box(Vertical, 6,
            Label("Connect to a computer", "heading"),
            Spaced(Label("Address", "muted"), 12), _address,
            Label("host, host:display or host::port", "muted"),
            Spaced(Label("Password", "muted"), 10), _password,
            Spaced(Label("Colour", "muted"), 10), _color,
            Spaced(_viewOnly, 10),
            Spaced(_connect, 14),
            _status);
        gtk_widget_set_size_request(form, 280, -1);

        _recent = gtk_list_box_new();
        Connect<ObjectSignal>(_recent, "row-activated", (_, row, _) =>
        {
            int index = gtk_list_box_row_get_index(row);
            if (index >= _settings.Recent.Count || _connecting is not null) return;
            gtk_editable_set_text(_address, _settings.Recent[index]);
            gtk_widget_grab_focus(_password);
        });
        nint recent = Expanding(Box(Vertical, 6, Label("Recent", "muted"), Expanding(Scrolled(_recent), vertical: true)));
        gtk_widget_set_margin_top(recent, 40);
        nint connectPage = Box(Horizontal, 32, form, recent);
        Margins(connectPage, 28, 24);

        // Share page
        _hostPassword = gtk_password_entry_new();
        _port = gtk_entry_new();
        gtk_editable_set_text(_port, _settings.Port.ToString());
        try
        {
            _outputs.AddRange(LinuxHost.Outputs().Select(o => o.Name));
        }
        catch (Exception e)
        {
            _log.Add(e.Message);
        }
        _output = DropDown(_outputs.Count > 0 ? _outputs : ["Default"], _settings.Screen);
        _hostViewOnly = gtk_check_button_new_with_label("Viewers can only watch");
        gtk_check_button_set_active(_hostViewOnly, _settings.HostViewOnly ? 1 : 0);
        _localOnly = gtk_check_button_new_with_label("Only accept connections from this PC");
        gtk_check_button_set_active(_localOnly, _settings.LocalOnly ? 1 : 0);
        _share = Button("Start sharing", Share, "primary");
        _shareError = Label("", "error", wrap: true);

        _hostSettings = Box(Vertical, 6,
            Label("Password", "muted"), _hostPassword,
            Label("VNC uses the first 8 characters.", "muted"),
            Spaced(Label("Port", "muted"), 10), _port,
            Spaced(Label("Screen to start on", "muted"), 10), _output,
            Spaced(_hostViewOnly, 10), _localOnly);
        nint settings = Box(Vertical, 6, Label("Share this PC", "heading"), Spaced(_hostSettings, 6),
            Spaced(_share, 14), _shareError);
        gtk_widget_set_size_request(settings, 280, -1);

        _hostStatus = Label("Not sharing");
        _hostAddresses = Label("", "address");
        gtk_label_set_selectable(_hostAddresses, 1);
        _clients = gtk_list_box_new();
        _disconnect = Button("Disconnect selected", () =>
        {
            nint row = gtk_list_box_get_selected_row(_clients);
            if (row == 0) return;
            int index = gtk_list_box_row_get_index(row);
            if (index < _connected.Length) _host?.Server.Disconnect(_connected[index]);
        });
        _activity = gtk_list_box_new();
        nint live = Expanding(Box(Vertical, 6,
            _hostStatus,
            Spaced(Label("Connect to", "muted"), 12), _hostAddresses,
            Spaced(Label("Viewers", "muted"), 10), Expanding(Scrolled(_clients), vertical: true), _disconnect,
            Spaced(Label("Activity", "muted"), 10), Expanding(Scrolled(_activity), vertical: true)));

        nint sharePage = Box(Vertical, 12,
            Expanding(Box(Horizontal, 32, settings, live), vertical: true),
            Label("VNC traffic is not encrypted. Use it on a network you trust, or through a VPN or SSH tunnel.",
                "muted"));
        Margins(sharePage, 28, 24);

        _pages = gtk_stack_new();
        gtk_stack_add_named(_pages, connectPage, "connect");
        gtk_stack_add_named(_pages, sharePage, "share");

        _connectTab = Toggle("Connect", true, on => Select("connect", on));
        _shareTab = Toggle("Share this PC", false, on => Select("share", on));
        foreach (nint tab in new[] { _connectTab, _shareTab }) gtk_widget_remove_css_class(tab, "tool");
        nint sidebar = Box(Vertical, 0, _connectTab, _shareTab);
        gtk_widget_add_css_class(sidebar, "sidebar");
        gtk_widget_set_size_request(sidebar, 172, -1);

        nint body = Expanding(Box(Horizontal, 0, sidebar, Expanding(_pages, vertical: true)), vertical: true);
        gtk_window_set_child(_window, Box(Vertical, 0, bar, body));

        gtk_editable_set_text(_address, _settings.Recent.FirstOrDefault() ?? "");
        Fill(_recent, _settings.Recent);
        Fill(_activity, _log);
        ShowAddresses();
    }

    public void Present()
    {
        gtk_window_present(_window);
        gtk_widget_grab_focus(Value(_address).Length == 0 ? _address : _password);
    }

    public void ShowSharePage() => gtk_toggle_button_set_active(_shareTab, 1);

    private void Select(string page, bool on)
    {
        nint tab = page == "connect" ? _connectTab : _shareTab;
        nint other = page == "connect" ? _shareTab : _connectTab;
        if (on)
        {
            gtk_stack_set_visible_child_name(_pages, page);
            gtk_toggle_button_set_active(other, 0);
        }
        else if (gtk_toggle_button_get_active(other) == 0)
        {
            gtk_toggle_button_set_active(tab, 1); // one page is always selected
        }
    }

    // Viewer

    private void Connect_()
    {
        if (_connecting is not null)
        {
            _connecting.Cancel();
            return;
        }

        string address = Value(_address).Trim();
        if (!VncAddress.TryParse(address, out var host, out int port))
        {
            gtk_label_set_text(_status, "Enter an address such as 192.168.1.20 or office-pc::5901.");
            return;
        }

        _settings.ColorMode = (int)gtk_drop_down_get_selected(_color);
        _settings.ViewerViewOnly = gtk_check_button_get_active(_viewOnly) != 0;
        var format = _settings.ColorMode switch { 1 => PixelFormat.Rgb565, 2 => PixelFormat.Bgr233, _ => PixelFormat.Bgrx32 };
        // Controlling the desktop that is showing the viewer would feed input back into itself.
        bool self = _host is not null && port == _host.Server.Port && IsThisComputer(host);
        bool viewOnly = _settings.ViewerViewOnly || self;

        var cancel = _connecting = new CancellationTokenSource();
        gtk_button_set_label(_connect, "Cancel");
        gtk_label_set_text(_status, $"Connecting to {host}, port {port}");
        var options = new VncClientOptions(host, port, Value(_password)) { Format = format };

        VncClient.ConnectAsync(options, cancel.Token).ContinueWith(task => Post(() =>
        {
            _connecting = null;
            bool cancelled = cancel.IsCancellationRequested;
            cancel.Dispose();
            if (task.IsCompletedSuccessfully && (cancelled || _closed))
                task.Result.Dispose();
            if (_closed) return;
            gtk_button_set_label(_connect, "Connect");

            if (cancelled)
            {
                gtk_label_set_text(_status, "");
            }
            else if (task.IsCompletedSuccessfully)
            {
                _settings.Remember(address);
                Fill(_recent, _settings.Recent);
                gtk_label_set_text(_status, self ? "Opened view only: this is the computer being shared." : "");
                RemoteWindow.Open(task.Result, viewOnly);
            }
            else
            {
                var error = task.Exception!.InnerException!;
                gtk_label_set_text(_status, error is IOException ? "The server closed the connection." : error.Message);
            }
        }));
    }

    private static bool IsThisComputer(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var ip) && (IPAddress.IsLoopback(ip) || LocalAddresses().Contains(ip.ToString()));

    // Host

    private void Share()
    {
        gtk_label_set_text(_shareError, "");
        if (_host is not null)
        {
            StopSharing();
            return;
        }

        if (!int.TryParse(Value(_port), out int port) || port is < 1 or > 65535)
        {
            gtk_label_set_text(_shareError, "The port must be a number from 1 to 65535.");
            return;
        }
        string password = Value(_hostPassword);
        bool localOnly = gtk_check_button_get_active(_localOnly) != 0;
        if (password.Length == 0 && !localOnly)
        {
            gtk_label_set_text(_shareError, "Set a password before sharing on the network.");
            gtk_widget_grab_focus(_hostPassword);
            return;
        }

        int selected = (int)gtk_drop_down_get_selected(_output);
        _settings.Port = port;
        _settings.Screen = selected;
        _settings.HostViewOnly = gtk_check_button_get_active(_hostViewOnly) != 0;
        _settings.LocalOnly = localOnly;
        _settings.Save();

        try
        {
            var options = new ServerOptions
            {
                Port = port, Password = password, LocalOnly = localOnly, ViewOnly = _settings.HostViewOnly,
            };
            _host = LinuxHost.Start(options, selected < _outputs.Count ? _outputs[selected] : null,
                line => Post(() => Log(line)));
            _host.Server.ClientsChanged += () => Post(RefreshClients);
        }
        catch (Exception e)
        {
            gtk_label_set_text(_shareError, e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? $"Port {port} is already in use."
                : e.Message);
            return;
        }
        ShowSharing();
    }

    private void StopSharing()
    {
        if (_host is null) return;
        _host.Dispose();
        _host = null;
        if (_closed) return;
        Log("Stopped sharing.");
        ShowSharing();
    }

    private void ShowSharing()
    {
        bool active = _host is not null;
        gtk_widget_set_sensitive(_hostSettings, active ? 0 : 1);
        gtk_button_set_label(_share, active ? "Stop sharing" : "Start sharing");
        gtk_label_set_text(_hostStatus, active ? $"Sharing {_host!.OutputName} on port {_host.Server.Port}" : "Not sharing");
        ShowAddresses();
        RefreshClients();
    }

    private static IEnumerable<string> LocalAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
        .Select(a => a.ToString());

    private void ShowAddresses()
    {
        bool localOnly = _host?.Server.Options.LocalOnly ?? _settings.LocalOnly;
        int port = _host?.Server.Port ?? _settings.Port;
        string suffix = port == 5900 ? "" : $"::{port}";
        var addresses = localOnly ? ["127.0.0.1"] : LocalAddresses().DefaultIfEmpty("127.0.0.1");
        gtk_label_set_text(_hostAddresses, string.Join("\n", addresses.Select(a => a + suffix)));
    }

    private void RefreshClients()
    {
        if (_closed) return;
        _connected = _host?.Server.Clients.ToArray() ?? [];
        Fill(_clients, _connected);
        gtk_widget_set_sensitive(_disconnect, _connected.Length > 0 ? 1 : 0);
    }

    private void Log(string line)
    {
        if (_closed) return;
        if (_host is not null) // a viewer may have switched screens
            gtk_label_set_text(_hostStatus, $"Sharing {_host.OutputName} on port {_host.Server.Port}");
        _log.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
        if (_log.Count > 100) _log.RemoveAt(_log.Count - 1);
        Fill(_activity, _log);
    }

    private void Close()
    {
        _closed = true;
        _connecting?.Cancel();
        _settings.Save();
        StopSharing();
    }
}
