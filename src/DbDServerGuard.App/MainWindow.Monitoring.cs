using System.Net;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

/// <summary>1 秒ごとの監視処理（DbD の起動・終了検知、通信サンプルの取得、試合の追跡）。</summary>
public partial class MainWindow
{
    private async void TickTimer_Tick(object? sender, EventArgs e)
    {
        if (_tickBusy || _isExplicitExit)
        {
            return;
        }
        _tickBusy = true;
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // 1. DbD プロセス監視（通常権限の UI 側で実行）
            var lifecycleEvent = _gameWatcher.Poll();
            if ((!_serviceConnected || _lastStatus.Health == ProtectionHealth.Unknown) &&
                (lifecycleEvent != GameLifecycleEvent.None || now >= _nextStatusRetryAt))
            {
                _nextStatusRetryAt = now + StatusRetrySeconds;
                await RefreshObservedStatusAsync();
            }

            if (lifecycleEvent == GameLifecycleEvent.Started &&
                _serviceConnected &&
                _settings.PromptOnGameLaunch &&
                _lastStatus.Health is ProtectionHealth.Disabled or ProtectionHealth.Unknown &&
                !_launchPromptOpen)
            {
                _ = ShowLaunchPromptAsync();
            }
            else if (lifecycleEvent == GameLifecycleEvent.Exited &&
                _serviceConnected &&
                _settings.AutoDisableOnGameExit &&
                _lastStatus.Health != ProtectionHealth.Disabled)
            {
                try
                {
                    var resp = await _ipcClient.DisableAllAsync();
                    if (resp.Ok && resp.Status is not null)
                    {
                        ApplyServiceStatusDto(resp.Status);
                        SetFooter(string.IsNullOrWhiteSpace(resp.Warning)
                            ? L.T("DbDの終了を検知したため、通常モードへ自動解除しました。")
                            : L.F("DbDの終了を検知して hosts を自動解除しました（注意: {0}）", resp.Warning));
                        ShowTrayBalloon(L.T("自動解除しました"), L.T("DbDの終了を検知したため、hosts を元に戻しました。"), WinForms.ToolTipIcon.Info);
                    }
                    else
                    {
                        await RefreshObservedStatusAsync();
                        SetFooter(L.F("DbD終了時の自動解除でエラーが発生しました: {0}", resp.Error));
                    }
                }
                catch (Exception ex)
                {
                    await RefreshObservedStatusAsync();
                    SetFooter(L.F("DbD終了時の自動解除に失敗: {0}", ex.Message));
                }
            }

            // 2. サービスから UDP 通信の累計を読み、前回から増えた分を求める
            var samples = new List<ServerTrafficSample>();
            if (_serviceConnected)
            {
                try
                {
                    var resp = await _ipcClient.ReadTrafficTotalsAsync();
                    if (resp.Ok && resp.TrafficBatch is { } batch)
                    {
                        _snifferRunning = batch.SnifferRunning;
                        _snifferBackend = batch.SnifferBackend;
                        _snifferError = batch.SnifferError;
                        var totals = new List<TrafficTotal>();
                        foreach (var dto in batch.Totals)
                        {
                            if (IPAddress.TryParse(dto.ServerIp, out var ip))
                            {
                                _awsLookupCache[dto.ServerIp] = (dto.AwsRegion, dto.IsGlobalAccelerator);
                                totals.Add(new TrafficTotal(ip, dto.Port, dto.StreamId, dto.SentPackets, dto.ReceivedPackets, dto.EstimatedPingMs));
                            }
                        }
                        samples = _trafficReader.Read(totals);
                    }
                    else
                    {
                        // 版の違うサービスはこの要求を知らない。監視が動いているように見せない
                        _snifferRunning = false;
                        _snifferError = resp.Error;
                    }
                }
                catch
                {
                    _serviceConnected = false;
                    _snifferRunning = false;
                    UpdateServiceAvailabilityUi();
                }
            }

            var ended = _matchTracker.Tick(
                now,
                samples,
                _lastStatus.AllowedRegions,
                isProtectionUnknown: _lastStatus.Health == ProtectionHealth.Unknown);

            foreach (var conn in ended)
            {
                if (conn.IsMatch)
                {
                    RecordFinishedMatch(conn);
                }
            }

            var current = _matchTracker.GetCurrent(now);
            UpdateLiveConnectionUi(current, now);
        }
        finally
        {
            _tickBusy = false;
        }
    }

    private ResolvedServerInfo ResolveServerRegion(IPAddress ip, long now)
    {
        _awsLookupCache.TryGetValue(ip.ToString(), out var aws);
        return _regionResolver.Resolve(ip, aws.AwsRegion, aws.IsGa, now);
    }
}
