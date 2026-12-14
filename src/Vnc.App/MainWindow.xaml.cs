using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vnc.Host;
using Vnc.Protocol;
using PixelFormat = Vnc.Protocol.PixelFormat;

namespace Vnc.App;

public partial class MainWindow : ChromeWindow
{
    private readonly Settings _settings = Settings.Current;
    private VncServer? _server;
    private GdiScreen? _screen;
    private CancellationTokenSource? _connecting;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = "Version " + typeof(MainWindow).Assembly.GetName().Version!.ToString(2);

        ColorBox.SelectedIndex = Math.Clamp(_settings.ColorMode, 0, 2);
        ViewOnlyBox.IsChecked = _settings.ViewerViewOnly;
        RefreshRecent();
        AddressBox.Text = _settings.Recent.FirstOrDefault() ?? "";

        PortBox.Text = _settings.Port.ToString();
        HostViewOnlyBox.IsChecked = _settings.HostViewOnly;
        LocalOnlyBox.IsChecked = _settings.LocalOnly;
        ScreenBox.Items.Add("All displays");
        foreach (var monitor in GdiScreen.Monitors()) ScreenBox.Items.Add(monitor.Label);
        ScreenBox.SelectedIndex = Math.Clamp(_settings.Screen, 0, ScreenBox.Items.Count - 1);
        ShowAddresses();

        Loaded += (_, _) => (AddressBox.Text.Length == 0 ? (Control)AddressBox : PasswordBox).Focus();
    }

    public void ShowSharePage() => ShareTab.IsChecked = true;

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (SharePage is null) return; // raised while the window is still being built
        bool share = ShareTab.IsChecked == true;
        SharePage.Visibility = share ? Visibility.Visible : Visibility.Collapsed;
        ConnectPage.Visibility = share ? Visibility.Collapsed : Visibility.Visible;
        ConnectButton.IsDefault = !share;
    }

    // Viewer

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_connecting is not null)
        {
            _connecting.Cancel();
            return;
        }

        string address = AddressBox.Text.Trim();
        if (!VncAddress.TryParse(address, out var host, out int port))
        {
            ConnectStatus.Text = "Enter an address such as 192.168.1.20 or office-pc::5901.";
            return;
        }

        _settings.ColorMode = ColorBox.SelectedIndex;
        _settings.ViewerViewOnly = ViewOnlyBox.IsChecked == true;
        var format = ColorBox.SelectedIndex switch { 1 => PixelFormat.Rgb565, 2 => PixelFormat.Bgr233, _ => PixelFormat.Bgrx32 };

        var cancel = _connecting = new CancellationTokenSource();
        ConnectButton.Content = "Cancel";
        ConnectStatus.Text = $"Connecting to {host}, port {port}";
        try
        {
            var client = await VncClient.ConnectAsync(
                new VncClientOptions(host, port, PasswordBox.Password) { Format = format }, cancel.Token);
            _settings.Remember(address);
            RefreshRecent();
            ConnectStatus.Text = "";
            RemoteWindow.Open(client, _settings.ViewerViewOnly);
        }
        catch (Exception error)
        {
            ConnectStatus.Text = cancel.IsCancellationRequested ? "" : error switch
            {
                SocketException s => s.Message,
                System.IO.IOException => "The server closed the connection.",
                _ => error.Message,
            };
        }
        finally
        {
            _connecting = null;
            cancel.Dispose();
            ConnectButton.Content = "Connect";
        }
    }

    private void RefreshRecent()
    {
        RecentList.ItemsSource = _settings.Recent.ToArray();
        RecentEmpty.Visibility = _settings.Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRecentSelected(object sender, SelectionChangedEventArgs e)
    {
        if (RecentList.SelectedItem is string address) AddressBox.Text = address;
    }

    private void OnRecentDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RecentList.SelectedItem is string && _connecting is null) OnConnect(sender, e);
    }

    private void OnRecentKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || RecentList.SelectedItem is not string address) return;
        _settings.Recent.Remove(address);
        _settings.Save();
        RefreshRecent();
    }

    // Host

    private void OnShare(object sender, RoutedEventArgs e)
    {
        ShareError.Text = "";
        if (_server is not null)
        {
            StopSharing();
            return;
        }

        if (!int.TryParse(PortBox.Text, out int port) || port is < 1 or > 65535)
        {
            ShareError.Text = "The port must be a number from 1 to 65535.";
            return;
        }
        bool localOnly = LocalOnlyBox.IsChecked == true;
        if (HostPasswordBox.Password.Length == 0 && !localOnly)
        {
            ShareError.Text = "Set a password before sharing on the network.";
            HostPasswordBox.Focus();
            return;
        }

        _settings.Port = port;
        _settings.Screen = ScreenBox.SelectedIndex;
        _settings.HostViewOnly = HostViewOnlyBox.IsChecked == true;
        _settings.LocalOnly = localOnly;
        _settings.Save();

        try
        {
            var screen = _screen = new GdiScreen(ScreenBox.SelectedIndex > 0 ? ScreenBox.SelectedIndex - 1 : null);
            _server = new VncServer(new ServerOptions
            {
                Port = port,
                Password = HostPasswordBox.Password,
                LocalOnly = localOnly,
                ViewOnly = _settings.HostViewOnly,
            }, screen, () => new WindowsInput(screen), new WindowsClipboard());
            _server.Log += line => Dispatcher.BeginInvoke(() => Log(line));
            _server.ClientsChanged += () => Dispatcher.BeginInvoke(RefreshClients);
            _server.Start();
        }
        catch (Exception error)
        {
            StopSharing();
            ShareError.Text = error is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied }
                ? $"Port {port} is already in use."
                : error.Message;
            return;
        }
        ShowSharing(true);
    }

    private void StopSharing()
    {
        bool wasRunning = _server is { Port: > 0 };
        _server?.Dispose();
        _server = null;
        // Sessions have been joined, so nothing is still capturing from the screen.
        _screen?.Dispose();
        _screen = null;
        if (wasRunning) Log("Stopped sharing.");
        ShowSharing(false);
    }

    private void ShowSharing(bool active)
    {
        HostSettings.IsEnabled = !active;
        ShareButton.Content = active ? "Stop sharing" : "Start sharing";
        StatusMark.Fill = active ? (Brush)FindResource("Accent") : Brushes.Transparent;
        StatusMark.Stroke = (Brush)FindResource(active ? "Accent" : "Muted");
        StatusText.Text = active ? $"Sharing on port {_server!.Port}" : "Not sharing";
        ShowAddresses();
        RefreshClients();
    }

    private void ShowAddresses()
    {
        bool localOnly = _server?.Options.LocalOnly ?? _settings.LocalOnly;
        int port = _server?.Port ?? _settings.Port;
        string suffix = port == 5900 ? "" : $"::{port}";
        var addresses = localOnly
            ? ["127.0.0.1"]
            : NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
                .Select(a => a.ToString())
                .DefaultIfEmpty("127.0.0.1")
                .ToArray();
        AddressList.Text = string.Join(Environment.NewLine, addresses.Select(a => a + suffix));
    }

    private void RefreshClients()
    {
        ClientList.ItemsSource = _server?.Clients;
        DisconnectButton.IsEnabled = false;
    }

    private void OnClientSelected(object sender, SelectionChangedEventArgs e) =>
        DisconnectButton.IsEnabled = ClientList.SelectedItem is not null;

    private void OnDisconnectClient(object sender, RoutedEventArgs e)
    {
        if (ClientList.SelectedItem is string address) _server?.Disconnect(address);
    }

    private void Log(string line)
    {
        LogList.Items.Add($"{DateTime.Now:HH:mm:ss}  {line}");
        if (LogList.Items.Count > 200) LogList.Items.RemoveAt(0);
        LogList.ScrollIntoView(LogList.Items[^1]);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _connecting?.Cancel();
        _settings.Save();
        StopSharing();
    }
}
