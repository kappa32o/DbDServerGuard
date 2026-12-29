using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>バックグラウンド機能の接続・バージョン確認と、保護状態の表示。</summary>
public partial class MainWindow
{
    private async Task RefreshObservedStatusAsync()
    {
        try
        {
            var resp = await _ipcClient.GetStatusAsync();
            if (resp.Ok && resp.Status is not null)
            {
                _serviceConnected = true;
                UpdateServiceVersionState(resp.ServiceVersion);
                UpdateServiceAvailabilityUi();
                ApplyServiceStatusDto(resp.Status);
                return;
            }
        }
        catch
        {
            // サービス未導入または停止中
        }

        _serviceConnected = false;
        _serviceVersionComparison = ServiceVersionComparison.Match;
        _connectedServiceVersion = null;
        _snifferRunning = false;
        UpdateServiceAvailabilityUi();
        RenderServiceUnavailableStatus();
    }

    private void UpdateServiceVersionState(string? reportedVersion)
    {
        _connectedServiceVersion = string.IsNullOrWhiteSpace(reportedVersion) ? null : reportedVersion.Trim();
        _serviceVersionComparison = IpcConstants.CompareServiceVersion(reportedVersion);
    }

    private void UpdateServiceAvailabilityUi()
    {
        if (!_serviceConnected)
        {
            ServiceUnavailableText.Text =
                L.T("バックグラウンド機能に接続できません。初回セットアップを済ませると、次からは UAC なしでサーバーの切り替えとロビーの監視を使えます。");
            SetupServiceButton.Content = L.T("バックグラウンド機能をセットアップ（初回のみ管理者承認）");
            SetupServiceButton.Visibility = Visibility.Visible;
            ServiceUnavailableBanner.Visibility = Visibility.Visible;
            return;
        }

        if (_serviceVersionComparison is ServiceVersionComparison.ServiceOlder or ServiceVersionComparison.Unknown)
        {
            var verLabel = _connectedServiceVersion ?? L.T("不明（旧バージョン）");
            ServiceUnavailableText.Text =
                L.F("バックグラウンド機能が古いバージョンです（現在: {0} / 画面: {1}）。右のボタンから更新してください。", verLabel, IpcConstants.ServiceVersion);
            SetupServiceButton.Content = L.T("バックグラウンド機能を更新（管理者承認）");
            SetupServiceButton.Visibility = Visibility.Visible;
            ServiceUnavailableBanner.Visibility = Visibility.Visible;
            return;
        }

        if (_serviceVersionComparison == ServiceVersionComparison.ServiceNewer)
        {
            var verLabel = _connectedServiceVersion ?? L.T("新しいバージョン");
            ServiceUnavailableText.Text =
                L.F("起動中のアプリは、バックグラウンド機能より古いバージョンです（バックグラウンド機能: {0} / アプリ: {1}）。最新版か、Program Files の DbDServerGuard.exe を起動してください。", verLabel, IpcConstants.ServiceVersion);
            SetupServiceButton.Visibility = Visibility.Collapsed;
            ServiceUnavailableBanner.Visibility = Visibility.Visible;
            return;
        }

        SetupServiceButton.Visibility = Visibility.Visible;
        ServiceUnavailableBanner.Visibility = Visibility.Collapsed;
    }

    private void RenderServiceUnavailableStatus()
    {
        StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
        StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
        StatusBadgeText.Text = L.T("未セットアップ / 停止中");
        StatusSummaryText.Text = L.T("バックグラウンド機能が未導入または停止中です（上のボタンからセットアップできます）");
        UpdateTrayStatus(L.T("未セットアップ / 停止中"));
        UpdateNetworkDashboard();
    }

    private void ApplyServiceStatusDto(ServiceStatusDto dto)
    {
        _snifferRunning = dto.SnifferRunning;
        _snifferBackend = dto.SnifferBackend;
        _snifferError = dto.SnifferError;

        var observed = dto.ToObservedSystemState();
        _lastStatus = ProtectionEvaluator.Evaluate(observed, _catalog);

        switch (_lastStatus.Health)
        {
            case ProtectionHealth.Active:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("SuccessBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
                var prefersPrimary = _lastStatus.AllowedRegions?.Any(L.Regions.IsPrimary) == true;
                StatusBadgeText.Text = prefersPrimary ? L.T("%primaryCountry%サーバー優先 ON") : L.T("指定リージョン優先 ON");
                break;

            case ProtectionHealth.Warning:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
                StatusBadgeText.Text = L.F("注意（{0}）", _lastStatus.WarnReason);
                break;

            case ProtectionHealth.Unknown:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
                StatusBadgeText.Text = L.T("状態を確認できません");
                break;

            default:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("MutedBadgeBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
                StatusBadgeText.Text = L.T("通常モード");
                break;
        }

        if (_lastStatus.Health == ProtectionHealth.Unknown)
        {
            StatusSummaryText.Text = L.T("hosts を読み取れないため、現在の設定を確認できません（自動で再確認します）");
        }
        else if (_lastStatus.AllowedRegions is { Count: > 0 } allowed)
        {
            var names = string.Join(" / ", L.Regions.Sort(allowed).Select(_catalog.GetShortName));
            StatusSummaryText.Text = L.F("優先リージョン: {0}", names);
        }
        else
        {
            StatusSummaryText.Text = L.T("通常モード（すべてのリージョンに接続可能）");
        }

        UpdateTrayStatus(StatusBadgeText.Text);
        UpdateNetworkDashboard();
    }
}
