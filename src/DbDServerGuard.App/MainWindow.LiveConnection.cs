using System.Media;
using System.Windows;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

/// <summary>接続中サーバーの判定結果の表示、ロビーオーバーレイ、海外・高 Ping の警告。</summary>
public partial class MainWindow
{
    private void UpdateLiveConnectionUi(LiveServerConnection? current, long now)
    {
        var gameStateSuffix = _gameWatcher.IsGameRunning ? L.T("DbD起動中") : L.T("DbD未起動");

        if (!_serviceConnected)
        {
            CurrentMatchBarText.Text = L.F("現在接続中: バックグラウンド機能未接続（{0}）", gameStateSuffix);
            MatchDetailCurrentText.Text = L.T("バックグラウンド機能をセットアップすると、ロビー／試合の接続先と Ping を自動検知できます。");
            LiveWarningBanner.Visibility = Visibility.Collapsed;
            _lobbyOverlay.HideIfNotPreview();
            UpdateNetworkDashboard();
            return;
        }

        if (current is null && !_snifferRunning)
        {
            CurrentMatchBarText.Text = L.F("⚠ 接続監視が停止中です。サービス側で再開を試みています（{0}）", gameStateSuffix);
            MatchDetailCurrentText.Text = L.F("接続監視が停止しているため、海外ロビー警告は動作しません。{0}", _snifferError);
            LiveWarningBanner.Visibility = Visibility.Collapsed;
            _lobbyOverlay.HideIfNotPreview();
            UpdateNetworkDashboard();
            return;
        }

        if (current is null)
        {
            CurrentMatchBarText.Text = L.F("現在接続中: なし（{0}）", gameStateSuffix);
            MatchDetailCurrentText.Text = L.F("現在、試合またはロビーへの接続は検知されていません。（{0}）", gameStateSuffix);
            LiveWarningBanner.Visibility = Visibility.Collapsed;
            _lobbyOverlay.HideIfNotPreview();
            UpdateNetworkDashboard();
            return;
        }

        var resolved = ResolveServerRegion(current.ServerIp, now);
        var gamePingMs = GamePing.FromMeasured(current.EstimatedPingMs);
        var (regionCode, correctedByPing) = CorrectRegionByPing(resolved, gamePingMs);
        var isGa = resolved.IsGlobalAccelerator;
        var usableFallbackLabel = !string.IsNullOrWhiteSpace(resolved.FallbackLocationLabel) &&
                                  !GeoIpRegionMapper.IsLikelyWhoisHqArtifact(resolved.FallbackLocationLabel, current.EstimatedPingMs, L.Regions.IsNearJapanOrKorea)
            ? resolved.FallbackLocationLabel
            : null;
        var isLowPingSharedPool = regionCode is null &&
                                  usableFallbackLabel is null &&
                                  !isGa &&
                                  L.Regions.Primary is not null &&
                                  gamePingMs.HasValue &&
                                  gamePingMs.Value < _settings.HighPingThresholdMs;
        var isPrimaryAllowed = _lastStatus.AllowedRegions is null || _lastStatus.AllowedRegions.Any(L.Regions.IsPrimary);
        var isLikelyAllowedPrimarySharedPool = isLowPingSharedPool && isPrimaryAllowed;
        var regionDisplay = regionCode is not null
            ? _catalog.GetDisplayName(regionCode) + (correctedByPing ? L.T(" [Ping補正]") : "")
            : usableFallbackLabel is not null
                ? usableFallbackLabel
                : isLowPingSharedPool
                    ? L.T("%primary%付近（Ping推定 / AWS共有）")
                    : resolved.LookupPending
                        ? L.T("リージョン確認中...")
                        : (isGa ? L.T("不明（Global Accelerator 経由）") : L.T("不明（AWS 共有プール）"));

        var phase = current.IsMatch ? L.T("試合中") : (current.IsLikelyLobby ? L.T("ロビー") : L.T("試合移行"));
        var durationStr = DeadByQueueClient.FormatSecondsJa((int)current.DurationSeconds);
        var pingPart = gamePingMs.HasValue ? L.F(" / 推定Ping: {0}ms", gamePingMs.Value) : "";

        CurrentMatchBarText.Text = L.F("現在接続中 [{0}]: {1}{2} ({3}:{4}) 経過 {5}", phase, regionDisplay, pingPart, current.ServerIp, current.Port, durationStr);
        MatchDetailCurrentText.Text = L.F("[{0}] {1}{2} | IP: {3}:{4} | 経過: {5}", phase, regionDisplay, pingPart, current.ServerIp, current.Port, durationStr);

        var connKey = $"{current.ServerIp}:{current.StartedUnixSeconds}";
        var protectionActive = _lastStatus.Health != ProtectionHealth.Disabled && _lastStatus.AllowedRegions is { Count: > 0 };
        var isOutsideAllowed = protectionActive && regionCode is not null && !_lastStatus.AllowedRegions!.Contains(regionCode);
        var highPingThreshold = HighPingPolicy.ThresholdFor(regionCode, L.Regions, _settings);
        var isHighPing = gamePingMs >= highPingThreshold;

        if (isOutsideAllowed)
        {
            LiveWarningBanner.Visibility = Visibility.Visible;
            LiveWarningBanner.Background = (System.Windows.Media.Brush)FindResource("DangerBgBrush");
            LiveWarningBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Text = L.F("⚠ 指定外の海外サーバー「{0}」{1} に接続中です。ロビーにいる間なら、ペナルティなしで抜けられます。", regionDisplay, pingPart);

            if (_settings.WarnOnForeignLobby && _lastWarnedConnectionKey != connKey)
            {
                _lastWarnedConnectionKey = connKey;
                TriggerForeignLobbyAlert(regionDisplay, isUnknown: false);
            }
        }
        else if (_settings.WarnOnHighPing && isHighPing)
        {
            var pingVal = gamePingMs!.Value;
            LiveWarningBanner.Visibility = Visibility.Visible;
            LiveWarningBanner.Background = (System.Windows.Media.Brush)FindResource("DangerBgBrush");
            LiveWarningBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Text = L.Regions.CanIdentifyBackupByPing
                ? L.F("⚠ Ping の高いロビーです（推定 {0}ms / 閾値 {1}ms 以上）。判定は「{2}」ですが、%backupCountry%などの海外サーバーの可能性があります。", pingVal, highPingThreshold, regionDisplay)
                : L.F("⚠ Ping の高いロビーです（推定 {0}ms / 閾値 {1}ms 以上）。判定は「{2}」です。", pingVal, highPingThreshold, regionDisplay);

            if (_lastHighPingWarnedKey != connKey)
            {
                _lastHighPingWarnedKey = connKey;
                TriggerHighPingAlert(pingVal, highPingThreshold, regionDisplay);
            }
        }
        else if (protectionActive && regionCode is null && !isLikelyAllowedPrimarySharedPool && !resolved.LookupPending && current.DurationSeconds >= 4)
        {
            LiveWarningBanner.Visibility = Visibility.Visible;
            LiveWarningBanner.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
            LiveWarningBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("WarningBrush");
            LiveWarningBannerText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
            LiveWarningBannerText.Text = isGa
                ? L.T("注意: AWS Global Accelerator 経由のため接続先リージョンを特定できません（裏側で海外サーバーに繋がる場合があります）。")
                : L.F("注意: 接続先サーバーのリージョンを特定できませんでした（{0}）。", regionDisplay);

            if (_settings.WarnOnForeignLobby && _settings.WarnOnUnknownRegion && _lastWarnedConnectionKey != connKey)
            {
                _lastWarnedConnectionKey = connKey;
                TriggerForeignLobbyAlert(regionDisplay, isUnknown: true);
            }
        }
        else
        {
            LiveWarningBanner.Visibility = Visibility.Collapsed;
        }

        if (_settings.ShowLobbyOverlay && current.IsLikelyLobby)
        {
            OverlaySeverity severity;
            string? subHint = null;
            if (isOutsideAllowed)
            {
                severity = OverlaySeverity.Danger;
                subHint = L.T("指定外の海外サーバー（ロビー抜け推奨）");
            }
            else if (isHighPing)
            {
                severity = OverlaySeverity.Danger;
                subHint = L.Regions.CanIdentifyBackupByPing
                    ? L.F("高Ping（{0}ms以上・%backupCountry%/海外鯖の可能性）", highPingThreshold)
                    : L.F("高Ping（{0}ms以上）", highPingThreshold);
            }
            else if (!gamePingMs.HasValue)
            {
                severity = OverlaySeverity.Info;
                if (current.DurationSeconds >= 6 && current.TotalSentPackets == 0)
                {
                    subHint = L.T("送信パケット未検知（Ping計測不可）");
                }
                else
                {
                    subHint = L.F("ハンドシェイク計測中（S:{0} / R:{1}）", current.TotalSentPackets, current.TotalReceivedPackets);
                }
            }
            else if (regionCode is null)
            {
                if (isLikelyAllowedPrimarySharedPool)
                {
                    severity = OverlaySeverity.Ok;
                    subHint = null;
                }
                else
                {
                    severity = OverlaySeverity.Warning;
                    subHint = isLowPingSharedPool
                        ? L.T("%primary%付近と推定（許可リージョン設定を確認）")
                        : L.T("地域未特定（AWS 共有プール · Ping確認推奨）");
                }
            }
            else
            {
                severity = OverlaySeverity.Ok;
            }

            _lobbyOverlay.UpdateAndShow(
                gamePingMs,
                regionDisplay,
                subHint,
                severity,
                _settings.OverlayPosition);
        }
        else
        {
            _lobbyOverlay.HideIfNotPreview();
        }

        var shortRegion = regionCode is not null
            ? _catalog.GetShortName(regionCode)
            : (usableFallbackLabel is not null
                ? usableFallbackLabel
                : (isLowPingSharedPool ? L.T("%primary%付近(推定)") : (resolved.LookupPending ? L.T("確認中") : L.T("不明"))));
        var isUnknownAlert = protectionActive && regionCode is null && !isLikelyAllowedPrimarySharedPool && !resolved.LookupPending && current.DurationSeconds >= 4;
        UpdateNetworkDashboard(
            phase,
            shortRegion,
            gamePingMs,
            isOutsideAllowed,
            _settings.WarnOnHighPing && isHighPing,
            isUnknownAlert);
    }

    /// <summary>GeoIP などで取り違えやすい優先地域と予備地域を、Ping で補正する。</summary>
    private (string? RegionCode, bool CorrectedByPing) CorrectRegionByPing(ResolvedServerInfo resolved, int? gamePingMs)
    {
        var backupPing = GamePing.FromMeasured(_settings.MeasuredBackupPingMs);
        return GeoIpRegionMapper.ApplyPingRegionCorrection(
            resolved.RegionCode,
            gamePingMs,
            _settings.HighPingThresholdMs,
            L.Regions,
            resolved.IsGeoIpEstimate,
            canDistinguishByPing: backupPing is null || backupPing >= _settings.HighPingThresholdMs);
    }

    private void TriggerForeignLobbyAlert(string regionDisplay, bool isUnknown)
    {
        if (_settings.WarnSoundEnabled)
        {
            try { SystemSounds.Exclamation.Play(); } catch { }
        }

        var title = isUnknown ? L.T("リージョン不明のサーバーを検知") : L.T("海外サーバーのロビーです");
        var body = isUnknown
            ? L.F("{0} に接続しました。念のためPingを確認してください。", regionDisplay)
            : L.F("指定外の「{0}」に接続しました。試合が始まる前なら、ロビーを抜ければ避けられます。", regionDisplay);
        ShowTrayBalloon(title, body, WinForms.ToolTipIcon.Warning);
    }

    private void TriggerHighPingAlert(int pingMs, int? thresholdMs, string regionDisplay)
    {
        if (_settings.WarnSoundEnabled)
        {
            try { SystemSounds.Exclamation.Play(); } catch { }
        }

        ShowTrayBalloon(
            L.F("Ping の高いロビーです（推定 {0} ms）", pingMs),
            L.Regions.CanIdentifyBackupByPing
                ? L.F("閾値（{0}ms）以上です（判定: {1}）。%backupCountry%・海外サーバーの可能性があるため、必要なら試合開始前に抜けてください。", thresholdMs, regionDisplay)
                : L.F("閾値（{0}ms）以上です（判定: {1}）。必要なら試合開始前に抜けてください。", thresholdMs, regionDisplay),
            WinForms.ToolTipIcon.Warning);
    }

    private void TestWarning_Click(object sender, RoutedEventArgs e)
    {
        TriggerForeignLobbyAlert(L.F("{0} [テスト]", _catalog.GetDisplayName("ap-east-1")), isUnknown: false);
        SetFooter(L.T("海外ロビー警告のテスト通知を送信しました。"));
    }
}
