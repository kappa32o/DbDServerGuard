using System.Net.Http;
using DbDServerGuard.Core;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Service;

/// <summary>
/// LocalSystem サービス本体のライフサイクル（ETW 監視、AWS リスト更新、IPC サーバー）を統括する。
/// </summary>
public sealed class ServiceRuntime : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly ProtectionEngine _engine;
    private readonly UdpPacketSniffer _sniffer;
    private readonly IpcPipeServer _pipeServer;

    public ServiceRuntime()
    {
        var dataDir = ProtectedDataDirectory.EnsureProtectedDirectory();
        var awsCachePath = Path.Combine(dataDir, "aws-ip-ranges.json");
        var packetTracePath = Path.Combine(dataDir, "last-lobby-packets.log");
        var regionsPath = ResolveRegionsJsonPath();

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("DbDServerGuard-Service/1.1");

        var hostsService = new WindowsHostsService(Path.Combine(dataDir, "hosts-backups"));
        _engine = new ProtectionEngine(hostsService, _httpClient, awsCachePath);
        var diagnostics = new DiagnosticsService(hostsService, _engine);
        _sniffer = new UdpPacketSniffer(packetTracePath);

        var handler = new IpcCommandHandler(
            _engine,
            diagnostics,
            drainTraffic: () => _sniffer.DrainSamples(),
            getSnifferState: () => (_sniffer.IsRunning, _sniffer.BackendName, _sniffer.LastError),
            regionsJsonPath: regionsPath);

        _pipeServer = new IpcPipeServer(handler);
    }

    public void NotifyPowerResumed() => _sniffer.NotifyPowerResumed();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _sniffer.Start();

        // 起動直後にバックグラウンドで AWS リストを最新化する（オフライン時はキャッシュ利用）
        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.RefreshAwsRangesAsync(cancellationToken);
            }
            catch
            {
                // オフライン時はキャッシュ維持
            }
        }, CancellationToken.None);

        // 1 秒ごとの監視維持ループと IPC パイプループを連動監視する。
        // どちらか一方が予期せず終了・例外終了した場合は即座にもう一方も止めて例外を上げ、
        // SCM（failureflag=1）によるサービス自動再起動を発火させる。
        await RunSupervisedAsync(
            ct => RunMaintenanceLoopAsync(ct),
            ct => _pipeServer.RunAsync(ct),
            cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RunSupervisedAsync(
        Func<CancellationToken, Task> loopA,
        Func<CancellationToken, Task> loopB,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var taskA = loopA(linkedCts.Token);
        var taskB = loopB(linkedCts.Token);

        var finished = await Task.WhenAny(taskA, taskB).ConfigureAwait(false);
        linkedCts.Cancel();

        try
        {
            await Task.WhenAll(taskA, taskB).ConfigureAwait(false);
        }
        catch when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            if (finished.IsFaulted)
            {
                await finished.ConfigureAwait(false);
            }
            throw;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("サービス内部の常駐ループが予期せず終了しました。");
        }
    }

    private async Task RunMaintenanceLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    _sniffer.Maintain();
                }
                catch
                {
                    // 次ティックで再試行
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
    }

    private static string ResolveRegionsJsonPath()
    {
        var besideExe = Path.Combine(AppContext.BaseDirectory, ServiceInstaller.RegionsFileName);
        if (File.Exists(besideExe))
        {
            return besideExe;
        }
        var dataCandidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "data", ServiceInstaller.RegionsFileName));
        return File.Exists(dataCandidate) ? dataCandidate : besideExe;
    }

    public void Dispose()
    {
        _engine.CancelPendingApply();
        _sniffer.Dispose();
        _httpClient.Dispose();
    }
}
