using System.Media;
using System.Windows;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

/// <summary>接続中サーバーの判定結果の表示、ロビーオーバーレイ、海外・高 Ping の警告。</summary>
public partial class MainWindow
{
    private void UpdateLiveConnectionUi(LiveServerConnection? current, long now)
    {
        var gameStateSuffix = _gameWatcher.IsGameRunning ? "DbD起動中" : "DbD未起動";

        if (!_serviceConnected)
        {
            CurrentMatchBarText.Text = $"現在接続中: バックグラウンド機能未接続（{gameStateSuffix}）";
            MatchDetailCurrentText.Text = "バックグラウンド機能をセットアップすると、ロビー／試合の接続先と Ping を自動検知できます。";
            LiveWarningBanner.Visibility = Visibility.Collapsed;
            _lobbyOverlay.HideIfNotPreview();
            UpdateNetworkDashboard();
            return;
        }

        if (current is null && !_snifferRunning)
        {
            CurrentMatchBarText.Text = $"⚠ 接続監視が停止中です。サービス側で再開を試みています（{gameStateSuffix}）";
            MatchDetailCurrentText.Text = $"接続監視が停止しているため、海外ロビー警告は動作しません。{_snifferError}";
            LiveWarningBanner.Visibility = Visibility.Collapsed;
            _lobbyOverlay.HideIfNotPreview();
            UpdateNetworkDashboard();
            return;
        }

        if (current is null)
        {
            CurrentMatchBarText.Text = $"現在接続中: なし（{gameStateSuffix}）";
            MatchDetailCurrentText.Text = $"現在、試合またはロビーへの接続は検知されていません。（{gameStateSuffix}）";
            LiveWarningBanner.Visibility = Visibility.Collapsed;
            _lobbyOverlay.HideIfNotPreview();
            UpdateNetworkDashboard();
            return;
        }

        var resolved = ResolveServerRegion(current.ServerIp, now);
        var (regionCode, correctedByPing) = GeoIpRegionMapper.ApplyPingRegionCorrection(
            resolved.RegionCode,
            current.EstimatedPingMs,
            _settings.HighPingThresholdMs);
        var isGa = resolved.IsGlobalAccelerator;
        var usableFallbackLabel = !string.IsNullOrWhiteSpace(resolved.FallbackLocationLabel) &&
                                  !GeoIpRegionMapper.IsLikelyWhoisHqArtifact(resolved.FallbackLocationLabel, current.EstimatedPingMs)
            ? resolved.FallbackLocationLabel
            : null;
        var isLowPingSharedPool = regionCode is null &&
                                  usableFallbackLabel is null &&
                                  !isGa &&
                                  current.EstimatedPingMs.HasValue &&
                                  current.EstimatedPingMs.Value <= _settings.HighPingThresholdMs;
        var isTokyoAllowed = _lastStatus.AllowedRegions is null || _lastStatus.AllowedRegions.Contains("ap-northeast-1");
        var isLikelyAllowedTokyoSharedPool = isLowPingSharedPool && isTokyoAllowed;
        var regionDisplay = regionCode is not null
            ? _catalog.GetDisplayName(regionCode) + (correctedByPing ? " [Ping補正]" : "")
            : usableFallbackLabel is not null
                ? usableFallbackLabel
                : isLowPingSharedPool
                    ? "東京付近（Ping推定 / AWS共有）"
                    : resolved.LookupPending
                        ? "リージョン確認中..."
                        : (isGa ? "不明（Global Accelerator 経由）" : "不明（AWS 共有プール）");

        var phase = current.IsMatch ? "試合中" : (current.IsLikelyLobby ? "ロビー" : "試合移行");
        var durationStr = DeadByQueueClient.FormatSecondsJa((int)current.DurationSeconds);
        var pingPart = current.EstimatedPingMs.HasValue ? $" / 推定Ping: {current.EstimatedPingMs.Value}ms" : "";

        CurrentMatchBarText.Text = $"現在接続中 [{phase}]: {regionDisplay}{pingPart} ({current.ServerIp}:{current.Port}) 経過 {durationStr}";
        MatchDetailCurrentText.Text = $"[{phase}] {regionDisplay}{pingPart} | IP: {current.ServerIp}:{current.Port} | 経過: {durationStr}";

        var connKey = $"{current.ServerIp}:{current.StartedUnixSeconds}";
        var protectionActive = _lastStatus.Health != ProtectionHealth.Disabled && _lastStatus.AllowedRegions is { Count: > 0 };
        var isOutsideAllowed = protectionActive && regionCode is not null && !_lastStatus.AllowedRegions!.Contains(regionCode);
        var isHighPing = current.EstimatedPingMs.HasValue && current.EstimatedPingMs.Value > _settings.HighPingThresholdMs;

        if (isOutsideAllowed)
        {
            LiveWarningBanner.Visibility = Visibility.Visible;
            LiveWarningBanner.Background = (System.Windows.Media.Brush)FindResource("DangerBgBrush");
            LiveWarningBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Text = $"⚠ 指定外の海外サーバー「{regionDisplay}」{pingPart} に接続中です！ロビー段階ならペナルティなしで抜けられます。";

            if (_settings.WarnOnForeignLobby && _lastWarnedConnectionKey != connKey)
            {
                _lastWarnedConnectionKey = connKey;
                TriggerForeignLobbyAlert(regionDisplay, isUnknown: false);
            }
        }
        else if (_settings.WarnOnHighPing && isHighPing)
        {
            var pingVal = current.EstimatedPingMs!.Value;
            LiveWarningBanner.Visibility = Visibility.Visible;
            LiveWarningBanner.Background = (System.Windows.Media.Brush)FindResource("DangerBgBrush");
            LiveWarningBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            LiveWarningBannerText.Text = $"⚠ 高Pingロビーを検知（推定 {pingVal}ms / 閾値 {_settings.HighPingThresholdMs}ms 以上）！判定は「{regionDisplay}」ですが韓国・海外サーバーの可能性があります。";

            if (_lastHighPingWarnedKey != connKey)
            {
                _lastHighPingWarnedKey = connKey;
                TriggerHighPingAlert(pingVal, regionDisplay);
            }
        }
        else if (protectionActive && regionCode is null && !isLikelyAllowedTokyoSharedPool && !resolved.LookupPending && current.DurationSeconds >= 4)
        {
            LiveWarningBanner.Visibility = Visibility.Visible;
            LiveWarningBanner.Background = (System.Windows.Media.Brush)FindResource("WarningBgBrush");
            LiveWarningBanner.BorderBrush = (System.Windows.Media.Brush)FindResource("WarningBrush");
            LiveWarningBannerText.Foreground = (System.Windows.Media.Brush)FindResource("WarningBrush");
            LiveWarningBannerText.Text = isGa
                ? "注意: AWS Global Accelerator 経由のため接続先リージョンを特定できません（裏側で海外サーバーに繋がる場合があります）。"
                : $"注意: 接続先サーバーのリージョンを特定できませんでした（{regionDisplay}）。";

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
                subHint = "指定外の海外サーバー（ロビー抜け推奨）";
            }
            else if (isHighPing)
            {
                severity = OverlaySeverity.Danger;
                subHint = $"高Ping（{_settings.HighPingThresholdMs}ms超・韓国/海外鯖の可能性）";
            }
            else if (!current.EstimatedPingMs.HasValue)
            {
                severity = OverlaySeverity.Info;
                if (current.DurationSeconds >= 6 && current.TotalSentPackets == 0)
                {
                    subHint = "送信パケット未検知（Ping計測不可）";
                }
                else
                {
                    subHint = $"ハンドシェイク計測中（S:{current.TotalSentPackets} / R:{current.TotalReceivedPackets}）";
                }
            }
            else if (regionCode is null)
            {
                if (isLikelyAllowedTokyoSharedPool)
                {
                    severity = OverlaySeverity.Ok;
                    subHint = null;
                }
                else
                {
                    severity = OverlaySeverity.Warning;
                    subHint = isLowPingSharedPool
                        ? "東京付近と推定（許可リージョン設定を確認）"
                        : "地域未特定（AWS 共有プール · Ping確認推奨）";
                }
            }
            else
            {
                severity = OverlaySeverity.Ok;
            }

            _lobbyOverlay.UpdateAndShow(
                current.EstimatedPingMs,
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
                : (isLowPingSharedPool ? "東京付近(推定)" : (resolved.LookupPending ? "確認中" : "不明")));
        var isUnknownAlert = protectionActive && regionCode is null && !isLikelyAllowedTokyoSharedPool && !resolved.LookupPending && current.DurationSeconds >= 4;
        UpdateNetworkDashboard(
            phase,
            shortRegion,
            current.EstimatedPingMs,
            isOutsideAllowed,
            _settings.WarnOnHighPing && isHighPing,
            isUnknownAlert);
    }

    private void TriggerForeignLobbyAlert(string regionDisplay, bool isUnknown)
    {
        if (_settings.WarnSoundEnabled)
        {
            try { SystemSounds.Exclamation.Play(); } catch { }
        }

        var title = isUnknown ? "リージョン不明のサーバーを検知" : "海外サーバーのロビーを検知！";
        var body = isUnknown
            ? $"{regionDisplay} に接続しました。念のためPingを確認してください。"
            : $"指定外の「{regionDisplay}」に接続しました。試合開始前ならロビー抜けで安全に回避できます。";
        ShowTrayBalloon(title, body, WinForms.ToolTipIcon.Warning);
    }

    private void TriggerHighPingAlert(int pingMs, string regionDisplay)
    {
        if (_settings.WarnSoundEnabled)
        {
            try { SystemSounds.Exclamation.Play(); } catch { }
        }

        ShowTrayBalloon(
            $"高Pingロビーを検知（推定 {pingMs} ms）",
            $"閾値（{_settings.HighPingThresholdMs}ms）を超えています（判定: {regionDisplay}）。韓国・海外サーバーの可能性があるため、必要なら試合開始前に抜けてください。",
            WinForms.ToolTipIcon.Warning);
    }

    private void TestWarning_Click(object sender, RoutedEventArgs e)
    {
        TriggerForeignLobbyAlert("香港 (ap-east-1) [テスト]", isUnknown: false);
        SetFooter("海外ロビー警告のテスト通知を送信しました。");
    }
}
