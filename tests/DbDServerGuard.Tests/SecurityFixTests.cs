using System.IO;
using System.Net;
using DbDServerGuard.Core;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Tests;

/// <summary>定義ファイルの null、監視データの横取り、サービス停止の時間切れの回帰テスト。</summary>
internal static class SecurityFixTests
{
    private static readonly IPAddress Server = IPAddress.Parse("18.130.1.2");

    public static void RunAll(Action<string, Action> test)
    {
        test("RegionCatalog: 地域名やグループが null の定義を拒否し、内蔵の定義に切り替える", NullNamesAreRejected);
        test("監視データ: 別の読み手が読んでも、画面に届く通信は減らない", OtherReaderDoesNotStealTraffic);
        test("監視データ: 画面を開く前の通信を数えず、数え直しも取りこぼさない", DeltaHandlesBaselineAndReset);
        test("監視データ: 無関係な接続先で枠が埋まっても、通信中のサーバーを見失わない", FloodDoesNotHideActiveServer);
        test("監視データ: 上限まで埋まっても応答が IPC の上限に収まる", FullLedgerFitsInMessage);
        test("サービス停止: 時間内に止まらなければ中断する", StopTimeoutAborts);
        test("サービス停止: 停止・未登録・確認失敗を区別する", StopResultsAreDistinguished);
    }

    private static void NullNamesAreRejected()
    {
        const string valid = """{"regions":[{"code":"ap-east-1","nameJa":"香港","group":"アジア","hosts":["ec2.ap-east-1.amazonaws.com"]}]}""";
        _ = RegionCatalog.Parse(valid);
        var path = Path.GetTempFileName();
        try
        {
            foreach (var broken in new[] { valid.Replace("\"香港\"", "null"), valid.Replace("\"アジア\"", "null") })
            {
                File.WriteAllText(path, broken);
                var (catalog, error) = RegionCatalog.LoadOrBuiltIn(path);
                Check(error is not null, "null を含む定義を受け入れた");
                foreach (var region in catalog.Regions)
                {
                    _ = catalog.GetDisplayName(region.Code) + L.T(region.Group);
                }
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void OtherReaderDoesNotStealTraffic()
    {
        var ledger = new TrafficLedger();
        var ui = new TrafficDeltaReader();
        ui.Read(ledger.Snapshot(0));
        var received = 0;
        for (var second = 1; second <= 10; second++)
        {
            Receive(ledger, 7779, second * 1000.0, count: 20);
            for (var i = 0; i < 5; i++)
            {
                _ = ledger.Snapshot(second * 1000.0); // 横取りを試みる別のプログラム
            }
            received += ui.Read(ledger.Snapshot(second * 1000.0)).Sum(s => s.ReceivedPackets);
        }
        Check(received == 200, $"画面に届いた通信が減った: {received}/200");
        Check(ui.Read(ledger.Snapshot(10_000)).Count == 0, "増えていないのに通信があると報告した");
    }

    private static void DeltaHandlesBaselineAndReset()
    {
        var ledger = new TrafficLedger();
        var ui = new TrafficDeltaReader();
        Receive(ledger, 7779, 0, count: 50);
        Check(ui.Read(ledger.Snapshot(1000)).Count == 0, "画面を開く前の通信を報告した");

        // 監視のやり直しで累計が 0 に戻り、次に読むまでに前回の値を超えた場合
        ledger.Clear();
        Receive(ledger, 7779, 2000, count: 60);
        var afterReset = ui.Read(ledger.Snapshot(2000)).Single();
        Check(afterReset.ReceivedPackets == 60, $"数え直し後の通信を取りこぼした: {afterReset.ReceivedPackets}");

        Check(ledger.Snapshot(2000 + TrafficLedger.ExpireMs + 1).Count == 0, "通信のない接続先が残り続けた");
    }

    private static void FloodDoesNotHideActiveServer()
    {
        var ledger = new TrafficLedger();
        var ui = new TrafficDeltaReader();
        ui.Read(ledger.Snapshot(0));
        FillWithOtherServers(ledger, startMs: 0, count: TrafficLedger.MaxEndpoints);
        Receive(ledger, 7779, 1000, count: 1);
        FillWithOtherServers(ledger, startMs: 1001, count: TrafficLedger.MaxEndpoints - 1);
        Receive(ledger, 7779, 2000, count: 1);

        var sample = ui.Read(ledger.Snapshot(2000)).Where(s => s.ServerIp.Equals(Server)).ToList();
        Check(sample is [{ ReceivedPackets: 2 }], "枠が埋まると、通信中のサーバーを見失った");
    }

    private static void FullLedgerFitsInMessage()
    {
        var ledger = new TrafficLedger();
        FillWithOtherServers(ledger, startMs: 0, count: TrafficLedger.MaxEndpoints * 2);
        var totals = ledger.Snapshot(1000);
        Check(totals.Count == TrafficLedger.MaxEndpoints, $"上限が効いていない: {totals.Count}");
        var response = new IpcResponse
        {
            Ok = true,
            TrafficBatch = new TrafficBatchDto
            {
                Totals = totals.Select(t => new TrafficTotalDto
                {
                    ServerIp = t.ServerIp.ToString(),
                    Port = t.Port,
                    StreamId = t.StreamId,
                    SentPackets = long.MaxValue,
                    ReceivedPackets = long.MaxValue,
                    EstimatedPingMs = 999,
                    AwsRegion = new string('x', 32),
                }).ToList(),
            },
        };
        using var stream = new MemoryStream();
        IpcFraming.WriteMessageAsync(stream, response).GetAwaiter().GetResult();
    }

    private static void StopTimeoutAborts()
    {
        var polls = 0;
        CheckAborts(() => ServiceInstaller.StopServiceIfRunning(_ => (0, "STATE : 3  STOP_PENDING"), () => polls++));
        Check(polls is > 0 and < 1000, $"待った回数が想定外: {polls}");

        // 待っている間に状態を確認できなくなっても、止まったとはみなさない
        var calls = 0;
        CheckAborts(() => ServiceInstaller.StopServiceIfRunning(
            _ => calls++ == 0 ? (0, "STATE : 4  RUNNING") : (5, "Access is denied."), () => { }));
    }

    private static void StopResultsAreDistinguished()
    {
        var stopped = false;
        Check(ServiceInstaller.StopServiceIfRunning(
            args =>
            {
                if (args.StartsWith("stop", StringComparison.Ordinal))
                {
                    stopped = true;
                    return (0, "STATE : 3  STOP_PENDING");
                }
                return (0, stopped ? "STATE : 1  STOPPED" : "STATE : 4  RUNNING");
            },
            () => { }), "動いていたサービスを止めたのに false を返した");
        Check(!ServiceInstaller.StopServiceIfRunning(_ => (0, "STATE : 1  STOPPED"), () => { }), "停止中なのに true を返した");
        Check(!ServiceInstaller.StopServiceIfRunning(_ => (1060, "not installed"), () => { }), "未登録なのに true を返した");
        CheckAborts(() => ServiceInstaller.StopServiceIfRunning(_ => (5, "Access is denied."), () => { }));
    }

    private static void Receive(TrafficLedger ledger, ushort port, double nowMs, int count)
    {
        for (var i = 0; i < count; i++)
        {
            ledger.Record(new DetectedGameEndpoint(Server, port, PacketDirection.Received), nowMs);
        }
    }

    private static void FillWithOtherServers(TrafficLedger ledger, double startMs, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var ip = new IPAddress(new byte[] { 3, 120, (byte)(startMs > 0 ? 1 : 0), (byte)i });
            ledger.Record(new DetectedGameEndpoint(ip, 7777, PacketDirection.Sent), startMs + i * 0.001);
        }
    }

    private static void CheckAborts(Action action)
    {
        try
        {
            action();
        }
        catch (ServiceAdminException ex)
        {
            Check(ex.ExitCode == ServiceExitCodes.ServiceControlFailed, $"想定外の終了コード: {ex.ExitCode}");
            return;
        }
        throw new InvalidOperationException("中断しなかった");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
