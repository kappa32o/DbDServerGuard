using System.Net;
using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>マッチ履歴の記録・表示・再判定・削除。</summary>
public partial class MainWindow
{
    private void RecordFinishedMatch(LiveServerConnection conn)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var resolved = ResolveServerRegion(conn.ServerIp, now);
        var (effectiveRegion, _) = GeoIpRegionMapper.ApplyPingRegionCorrection(
            resolved.RegionCode,
            GamePing.FromMeasured(conn.EstimatedPingMs),
            _settings.HighPingThresholdMs);
        _history.Add(MatchHistoryEntry.FromConnection(conn, effectiveRegion, resolved.IsGlobalAccelerator));

        try { _history.Save(_historyPath); } catch { }
        RefreshHistoryGrid();
    }

    private void RefreshHistoryGrid()
    {
        _historyRows.Clear();
        foreach (var entry in _history.Matches)
        {
            var localStart = DateTimeOffset.FromUnixTimeSeconds(entry.StartedUnixSeconds).ToLocalTime();
            var regionText = entry.RegionCode is not null
                ? _catalog.GetDisplayName(entry.RegionCode)
                : (entry.IsGlobalAccelerator ? "不明 (Global Accelerator)" : "不明");

            var checkText = entry.Check switch
            {
                MatchRegionCheck.Allowed => "指定通り",
                MatchRegionCheck.OutsideAllowed => "指定外（すり抜け）",
                MatchRegionCheck.ProtectionOff => "通常モード",
                _ => "判定不能",
            };

            _historyRows.Add(new HistoryRowViewModel
            {
                StartedText = localStart.ToString("yyyy/MM/dd HH:mm"),
                DurationText = DeadByQueueClient.FormatSecondsJa(entry.DurationSeconds),
                PingText = GamePing.FromMeasured(entry.EstimatedPingMs) is int ping ? $"{ping} ms" : "—",
                RegionText = regionText,
                ServerIp = entry.ServerIp,
                CheckText = checkText,
            });
        }

        var (allowedCount, total) = _history.GetSummary();
        if (total > 0)
        {
            var pct = Math.Round((double)allowedCount * 100.0 / total, 1);
            MatchSummaryText.Text = $"指定リージョン通り率: {allowedCount} / {total} 試合（{pct:0.0}%）";
        }
        else
        {
            MatchSummaryText.Text = "指定リージョン通り率: 履歴なし（4分以上の試合が自動記録されます）";
        }
    }

    private async void RecheckUnknownHistory_Click(object sender, RoutedEventArgs e)
    {
        await RecheckUnknownHistoryAsync(silent: false);
    }

    private async Task RecheckUnknownHistoryAsync(bool silent)
    {
        var targets = _history.Matches.Where(m => string.IsNullOrWhiteSpace(m.RegionCode)).ToList();
        if (targets.Count == 0)
        {
            if (!silent)
            {
                SetFooter("再判定が必要な不明履歴はありませんでした。");
            }
            return;
        }

        if (!silent)
        {
            SetFooter($"不明だった {targets.Count} 件の履歴を AWS / HTTPS GeoIP で再判定しています...");
        }

        Dictionary<string, AwsIpLookupDto>? awsLookups = null;
        if (_serviceConnected)
        {
            try
            {
                var lookupResp = await _ipcClient.LookupAwsIpsAsync(targets.Select(t => t.ServerIp).Distinct());
                if (lookupResp.Ok)
                {
                    awsLookups = lookupResp.AwsIpLookups;
                }
            }
            catch
            {
                // サービス照会失敗時は PTR + HTTPS GeoIP のみで継続
            }
        }

        var updated = 0;
        foreach (var entry in targets)
        {
            if (!IPAddress.TryParse(entry.ServerIp, out var ip))
            {
                continue;
            }
            AwsIpLookupDto? aws = null;
            awsLookups?.TryGetValue(ip.ToString(), out aws);

            var info = await _regionResolver.ResolveAsync(ip, aws?.Region, aws?.IsGlobalAccelerator ?? false);
            if (!string.IsNullOrWhiteSpace(info.RegionCode) &&
                _history.Replace(entry, entry.WithResolvedRegion(info.RegionCode, info.IsGlobalAccelerator)))
            {
                updated++;
            }
        }

        if (updated > 0)
        {
            try { _history.Save(_historyPath); } catch { }
            RefreshHistoryGrid();
        }

        if (!silent || updated > 0)
        {
            SetFooter($"不明履歴の再判定が完了しました（{updated} / {targets.Count} 件を特定）。");
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var result = System.Windows.MessageBox.Show("記録されたマッチ履歴をすべて削除しますか？", "確認", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        _history.Matches.Clear();
        _history.Save(_historyPath);
        RefreshHistoryGrid();
        SetFooter("マッチ履歴をクリアしました。");
    }
}
