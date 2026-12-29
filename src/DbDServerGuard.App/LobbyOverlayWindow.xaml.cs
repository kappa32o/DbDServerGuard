using System.Runtime.InteropServices;
using System.Windows;
using DbDServerGuard.Core;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DbDServerGuard.App;

public enum OverlaySeverity
{
    Ok,
    Info,
    Warning,
    Danger,
}

/// <summary>
/// ロビー滞在中のみ画面隅に表示される完全透過・クリックスルー・フォーカス非奪取の Ping オーバーレイ。
/// </summary>
public partial class LobbyOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly DispatcherTimer _previewTimer;
    private bool _isPreviewActive;

    public bool IsPreviewActive => _isPreviewActive;

    public LobbyOverlayWindow()
    {
        InitializeComponent();

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _previewTimer.Tick += (_, _) =>
        {
            _previewTimer.Stop();
            _isPreviewActive = false;
            Hide();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate);
    }

    public void UpdateAndShow(
        int? pingMs,
        string regionLabel,
        string? subHint,
        OverlaySeverity severity,
        string position)
    {
        if (_isPreviewActive)
        {
            return;
        }
        ApplyContent(pingMs, regionLabel, subHint, severity, L.T("ロビー"), position);
        if (!IsVisible)
        {
            Show();
        }
        PositionWindow(position);
    }

    public void ShowPreview(int thresholdMs, string position)
    {
        _previewTimer.Stop();
        _isPreviewActive = true;
        ApplyContent(
            pingMs: Math.Max(thresholdMs + 10, 35),
            regionLabel: L.Regions.CanIdentifyBackupByPing
                ? L.F("%backup% ({0}) [Ping補正テスト]", L.Regions.Backup)
                : L.F("{0} [テスト]", L.Regions.Primary ?? "Ping"),
            subHint: L.Regions.CanIdentifyBackupByPing
                ? L.F("高Ping警告（閾値 {0}ms 以上・%backupCountry%/海外鯖の可能性）", thresholdMs)
                : L.F("高Ping（{0}ms以上）", thresholdMs),
            severity: OverlaySeverity.Danger,
            tag: L.T("テスト 5秒"),
            position: position);
        if (!IsVisible)
        {
            Show();
        }
        PositionWindow(position);
        _previewTimer.Start();
    }

    public void HideIfNotPreview()
    {
        if (_isPreviewActive)
        {
            return;
        }
        if (IsVisible)
        {
            Hide();
        }
    }

    private void ApplyContent(
        int? pingMs,
        string regionLabel,
        string? subHint,
        OverlaySeverity severity,
        string tag,
        string position)
    {
        PingText.Text = pingMs.HasValue ? $"{pingMs.Value} ms" : L.T("Ping 計測中...");
        TagText.Text = tag;
        RegionText.Text = regionLabel;

        if (!string.IsNullOrWhiteSpace(subHint))
        {
            SubHintText.Text = subHint;
            SubHintText.Visibility = Visibility.Visible;
        }
        else
        {
            SubHintText.Visibility = Visibility.Collapsed;
        }

        var (accentHex, bgHex, hintHex) = severity switch
        {
            OverlaySeverity.Danger => ("#EF4444", "#EB2A1216", "#FCA5A5"),
            OverlaySeverity.Warning => ("#F59E0B", "#EB2B200F", "#FDE68A"),
            OverlaySeverity.Info => ("#60A5FA", "#E6141822", "#CBD5E1"),
            _ => ("#22C55E", "#E6141822", "#86EFAC"),
        };

        var accent = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(accentHex)!;
        var bg = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(bgHex)!;
        var hintBrush = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(hintHex)!;

        CardBorder.BorderBrush = accent;
        CardBorder.Background = bg;
        StatusDot.Fill = accent;
        SubHintText.Foreground = hintBrush;

        UpdateLayout();
        PositionWindow(position);
    }

    private void PositionWindow(string position)
    {
        var area = SystemParameters.WorkArea;
        const double margin = 22;
        var w = ActualWidth > 0 ? ActualWidth : 260;
        var h = ActualHeight > 0 ? ActualHeight : 76;

        switch (position)
        {
            case "TopLeft":
                Left = area.Left + margin;
                Top = area.Top + margin;
                break;
            case "BottomLeft":
                Left = area.Left + margin;
                Top = area.Bottom - h - margin;
                break;
            case "BottomRight":
                Left = area.Right - w - margin;
                Top = area.Bottom - h - margin;
                break;
            default: // TopRight
                Left = area.Right - w - margin;
                Top = area.Top + margin;
                break;
        }
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
