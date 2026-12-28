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
                "バックグラウンド機能に接続できません。初回セットアップを行うと、以降は UAC なしで自動誘導とロビー監視を利用できます。";
            SetupServiceButton.Content = "バックグラウンド機能をセットアップ（初回のみ管理者承認）";
            SetupServiceButton.Visibility = Visibility.Visible;
            ServiceUnavailableBanner.Visibility = Visibility.Visible;
            return;
        }

        if (_serviceVersionComparison is ServiceVersionComparison.ServiceOlder or ServiceVersionComparison.Unknown)
        {
            var verLabel = _connectedServiceVersion ?? "不明（旧版）";
            ServiceUnavailableText.Text =
                $"バックグラウンド機能が古いバージョンです（現在: {verLabel} / 画面: {IpcConstants.ServiceVersion}）。右のボタンから更新してください。";
            SetupServiceButton.Content = "バックグラウンド機能を更新（管理者承認）";
            SetupServiceButton.Visibility = Visibility.Visible;
            ServiceUnavailableBanner.Visibility = Visibility.Visible;
            return;
        }

        if (_serviceVersionComparison == ServiceVersionComparison.ServiceNewer)
        {
            var verLabel = _connectedServiceVersion ?? "新版";
            ServiceUnavailableText.Text =
                $"起動中の画面がバックグラウンド機能より古いバージョンです（機能: {verLabel} / 画面: {IpcConstants.ServiceVersion}）。新しい配布版または Program Files の DbDServerGuard.exe を起動してください。";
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
        StatusBadgeText.Text = "未セットアップ / 停止中";
        StatusSummaryText.Text = "バックグラウンド機能が未導入または停止中です（上のボタンからセットアップできます）";
        UpdateTrayStatus("未セットアップ / 停止中");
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
                var prefersJapan = _lastStatus.AllowedRegions is not null && _lastStatus.AllowedRegions.Contains("ap-northeast-1");
                StatusBadgeText.Text = prefersJapan ? "日本サーバー優先 ON" : "指定リージョン優先 ON";
                break;

            case ProtectionHealth.Warning:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
                StatusBadgeText.Text = $"注意（{_lastStatus.WarnReason}）";
                break;

            case ProtectionHealth.Unknown:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
                StatusBadgeText.Text = "状態を確認できません";
                break;

            default:
                StatusBadgeBorder.Background = (System.Windows.Media.Brush)FindResource("MutedBadgeBgBrush");
                StatusBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
                StatusBadgeText.Text = "通常モード";
                break;
        }

        if (_lastStatus.Health == ProtectionHealth.Unknown)
        {
            StatusSummaryText.Text = "hosts を読み取れないため、現在の設定を確認できません（自動で再確認します）";
        }
        else if (_lastStatus.AllowedRegions is { Count: > 0 } allowed)
        {
            var names = string.Join(" / ", allowed.Select(_catalog.GetShortName));
            StatusSummaryText.Text = $"優先リージョン: {names}";
        }
        else
        {
            StatusSummaryText.Text = "通常モード（すべてのリージョンに接続可能）";
        }

        UpdateTrayStatus(StatusBadgeText.Text);
        UpdateNetworkDashboard();
    }
}
