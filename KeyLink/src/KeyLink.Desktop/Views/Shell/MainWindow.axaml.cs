using Avalonia.Controls;
using Avalonia.Threading;
using KeyLink.Core;
using KeyLink.Desktop.Diagnostics;
using KeyLink.Desktop.Preferences;
using KeyLink.Desktop.Views.Themes;
using KeyLink.Storage;

namespace KeyLink.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly string? _databasePath;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly ContentControl _pageHost;
    private readonly Border _toastHost;
    private readonly TextBlock _toast;
    private ClientTheme _theme = ClientTheme.All[0];
    private Route _route = Route.Console;
    private string _deviceName = Environment.MachineName;
    private string _localIp = "正在获取 IP 地址…";
    private LocalNode? _node;
    private string? _storeError;
    private bool _closing;

    private void InitializeComponent() => Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(this);

    public MainWindow() : this(null) { }

    public MainWindow(string? databasePath)
    {
        InitializeComponent();
        InitializeWindowChrome();
        _pageHost = this.FindControl<ContentControl>("PageHost")!;
        _toastHost = this.FindControl<Border>("ToastHost")!;
        _toast = this.FindControl<TextBlock>("ToastText")!;
        _databasePath = databasePath;
        _preferencesStore = databasePath is null ? null
            : new ClientPreferencesStore(Path.Combine(Path.GetDirectoryName(databasePath)!, "ui-preferences.json"));
        _toastTimer.Tick += (_, _) =>
        {
            _toastHost.IsVisible = false;
            _toastTimer.Stop();
        };

        if (Design.IsDesignMode)
        {
            _deviceName = "Studio-PC";
            _localIp = "192.168.1.20";
        }
        else
        {
            if (databasePath is not null) _diagnosticLog = new DiagnosticLog(Path.Combine(Path.GetDirectoryName(databasePath)!, "logs"));
            LoadPreferences();
            Opened += InitializeNode;
            Closed += CloseWindowServices;
            _diagnosticTimer.Tick += (_, _) => RefreshDiagnosticState();
            _diagnosticTimer.Start();
        }

        ApplyTheme();
    }

    private async void InitializeNode(object? sender, EventArgs args)
    {
        Opened -= InitializeNode;
        InitializeScreenshotHotkey();
        _localIp = GetLocalAddress();
        if (Screens is { } screens) screens.Changed += OnScreensChanged;

        if (_databasePath is not null)
        {
            InitializeMacInputPermissions();
            try
            {
                var node = await Task.Run(() => new NodeStore(_databasePath).Initialize());
                if (_closing) return;
                _node = node;
                _deviceName = node.Name;
                AddDiagnostic("storage.ready", "本机身份", "已加载本机设备与 V2 数据库。");
                await StartPairingAsync(node, _databasePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or FormatException)
            {
                _storeError = "无法读取或升级本机数据库。请检查数据目录和数据库版本。";
                AddDiagnostic("storage.failed", "本机身份", _storeError, warning: true);
            }
        }
        if (_closing) return;

        InitializeDiscovery();
        UpdateLocalCard();
        RenderPage();
    }

    private void OnScreensChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(() =>
    {
        if (_closing) return;
        CancelScreenshot();
        UpdateWindowMinimumSize(refresh: true);
        _input?.DisplaysChanged();
        if (_route is Route.Console or Route.Devices) RenderPage();
    });

    private async void CloseWindowServices(object? sender, EventArgs args)
    {
        _closing = true;
        StopScreenshots();
        StopCollaboration();
        if (Screens is { } screens) screens.Changed -= OnScreensChanged;
        _diagnosticTimer.Stop();
        _diagnosticLog?.Dispose();
        _toastTimer.Stop();
        var discoveryClosed = StopDiscoveryAsync();
        var pairingClosed = _pairing?.DisposeAsync().AsTask() ?? Task.CompletedTask;
        await Task.WhenAll(discoveryClosed, pairingClosed).ConfigureAwait(false);
    }

    private void ShowMessage(string message)
    {
        _toast.Text = message;
        _toastHost.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }
}
