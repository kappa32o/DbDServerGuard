using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

public partial class MainWindow : Window
{
    /// <summary>保護状態が不明、またはサービス未接続のときに再確認する間隔。</summary>
    private const long StatusRetrySeconds = 5;

    private readonly string _appDataDir;
    private readonly string _settingsPath;
    private readonly string _historyPath;
    private readonly string _geoIpCachePath;
    private readonly string _regionsJsonPath;

    private readonly HttpClient _httpClient;
    private readonly ServiceIpcClient _ipcClient;
    private readonly DeadByQueueClient _dbqClient;
    private readonly UserRunStartupService _startupService;
    private readonly ServerRegionResolver _regionResolver;
    private readonly RegionPingCalibratorService _pingCalibrator;
    private readonly MatchTracker _matchTracker;
    private readonly GameProcessWatcher _gameWatcher;
    private readonly DispatcherTimer _tickTimer;
    private readonly DispatcherTimer _dbqTimer;

    private RegionCatalog _catalog;
    private readonly string? _catalogError;
    private long _nextStatusRetryAt;
    private readonly AppSettings _settings;
    private MatchHistoryStore _history;
    private RegionOnlineStatus? _regionOnlineStatus;
    private ProtectionStatus _lastStatus = new(ProtectionHealth.Disabled, ProtectionWarnReason.None, null);
    private readonly Dictionary<string, (string? AwsRegion, bool IsGa)> _awsLookupCache = new(StringComparer.Ordinal);

    private bool _serviceConnected;
    private ServiceVersionComparison _serviceVersionComparison = ServiceVersionComparison.Match;
    private string? _connectedServiceVersion;
    private bool _snifferRunning;
    private string _snifferBackend = "ETW";
    private string? _snifferError;
    private bool _tickBusy;

    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _trayStatusMenuItem;

    private bool _isLoadingUi;
    private bool _isExplicitExit;
    private bool _trayHintShown;
    private bool _launchPromptOpen;
    private string? _lastWarnedConnectionKey;
    private string? _lastHighPingWarnedKey;
    private readonly LobbyOverlayWindow _lobbyOverlay;

    private readonly ObservableCollection<RegionItemViewModel> _regionItems = new();
    private readonly ObservableCollection<HistoryRowViewModel> _historyRows = new();

    public MainWindow(AppSettings settings, bool startMinimized = false)
    {
        InitializeComponent();

        _appDataDir = App.AppDataDirectory;
        Directory.CreateDirectory(_appDataDir);

        _settingsPath = App.SettingsPath;
        _historyPath = Path.Combine(_appDataDir, "matches.json");
        _geoIpCachePath = Path.Combine(_appDataDir, "geoip-cache.json");
        _regionsJsonPath = ResolveRegionsJsonPath();

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("DbDServerGuard/1.0");

        _ipcClient = new ServiceIpcClient();
        _dbqClient = new DeadByQueueClient(_httpClient);
        _startupService = new UserRunStartupService();
        _regionResolver = new ServerRegionResolver(_httpClient, _geoIpCachePath);
        _pingCalibrator = new RegionPingCalibratorService();
        _matchTracker = new MatchTracker();
        _gameWatcher = new GameProcessWatcher();
        _lobbyOverlay = new LobbyOverlayWindow();

        (_catalog, _catalogError) = RegionCatalog.LoadOrBuiltIn(_regionsJsonPath);
        _settings = settings;
        _history = MatchHistoryStore.Load(_historyPath);

        ((App)System.Windows.Application.Current).ApplyTheme(_settings.DarkTheme);

        RegionsItemsControl.ItemsSource = _regionItems;
        HistoryDataGrid.ItemsSource = _historyRows;

        InitTrayIcon();
        BindInitialUi();
        RefreshHistoryGrid();

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _tickTimer.Tick += TickTimer_Tick;
        _tickTimer.Start();

        _dbqTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        _dbqTimer.Tick += async (_, _) =>
        {
            await RefreshExternalDataAsync();
            await CheckForUpdatesIfDueAsync();
        };
        _dbqTimer.Start();

        if (startMinimized)
        {
            _trayHintShown = true;
        }
        else
        {
            Loaded += (_, _) => WarnIfBuiltInCatalogUsed(canShowDialog: true);
        }

        // トレイ最小化起動時（Loaded 未発火）でも確実に初期データを読み込む
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (startMinimized)
            {
                WarnIfBuiltInCatalogUsed(canShowDialog: false);
            }
            if (_settings.AutoPingThreshold)
            {
                _ = CalibratePingThresholdAsync(silent: true);
            }
            await RefreshObservedStatusAsync();
            if (!startMinimized)
            {
                await HandleFirstRunPromptAsync();
            }
            DeleteFinishedDownloads();
            await CheckForUpdatesIfDueAsync();
            await RefreshExternalDataAsync();
            if (_serviceConnected)
            {
                try { await _ipcClient.RefreshAwsRangesAsync(); } catch { }
            }
            await RecheckUnknownHistoryAsync(silent: true);
        });
    }

    internal static string ResolveRegionsJsonPath()
    {
        // Program Files にサービスが配置済みの場合は、配布フォルダから UI を起動したときも
        // サービス側と同じ regions.json を参照・編集できるよう Program Files 側を優先する。
        if (File.Exists(ServiceIpcClient.InstalledRegionsPath))
        {
            return ServiceIpcClient.InstalledRegionsPath;
        }
        var besideExe = Path.Combine(AppContext.BaseDirectory, "regions.json");
        if (File.Exists(besideExe))
        {
            return besideExe;
        }
        var dataCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "data", "regions.json"));
        if (File.Exists(dataCandidate))
        {
            return dataCandidate;
        }
        return besideExe;
    }

    private void WarnIfBuiltInCatalogUsed(bool canShowDialog)
    {
        if (_catalogError is null)
        {
            return;
        }

        var title = L.T("regions.json を読み込めませんでした");
        var summary = L.T("アプリに内蔵されたリージョン定義で起動しました。");
        SetFooter($"{title} - {summary}");
        if (!canShowDialog)
        {
            ShowTrayBalloon(title, summary, WinForms.ToolTipIcon.Warning);
            return;
        }

        System.Windows.MessageBox.Show(
            L.F("{0}制限と監視は通常どおり使えます。\n\n独自に編集した内容は反映されていません。ファイルを直してから、「設定・診断」タブの「regions.json を再読み込み」を押してください。\n\n場所: {1}\n原因: {2}", summary, _regionsJsonPath, _catalogError),
            title,
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void BindInitialUi()
    {
        _isLoadingUi = true;
        try
        {
            StartupOnLogonCheckBox.IsChecked = _startupService.IsRegistered();
            PromptOnGameLaunchCheckBox.IsChecked = _settings.PromptOnGameLaunch;
            AutoDisableGameExitCheckBox.IsChecked = _settings.AutoDisableOnGameExit;
            AutoDisableAppExitCheckBox.IsChecked = _settings.AutoDisableOnAppExit;
            WarnForeignLobbyCheckBox.IsChecked = _settings.WarnOnForeignLobby;
            WarnSoundCheckBox.IsChecked = _settings.WarnSoundEnabled;
            WarnUnknownRegionCheckBox.IsChecked = _settings.WarnOnUnknownRegion;
            WarnHighPingCheckBox.IsChecked = _settings.WarnOnHighPing;
            AutoPingThresholdCheckBox.IsChecked = _settings.AutoPingThreshold;
            HighPingThresholdTextBox.Text = _settings.HighPingThresholdMs.ToString();
            UpdatePingCalibrationStatusLabel();
            ShowLobbyOverlayCheckBox.IsChecked = _settings.ShowLobbyOverlay;
            SelectOverlayPositionCombo(_settings.OverlayPosition);
            DarkThemeCheckBox.IsChecked = _settings.DarkTheme;
            InitUpdateUi();
            ApplyRegionPreferenceToUi();
            LanguageComboBox.ItemsSource = Languages.All;
            LanguageComboBox.SelectedItem = L.Current.Language;

            RebuildRegionItems();
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void SetFooter(string message)
    {
        FooterMessageText.Text = $"{DateTime.Now:HH:mm:ss}  {message}";
    }
}
