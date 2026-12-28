using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Diagnostics;
using DbDServerGuard.Core;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Tests;

/// <summary>
/// 2026-12-27 のレビューで見つかった不具合の回帰テスト。
/// 実際の hosts とファイアウォールは変更しない。
/// </summary>
internal static class RegressionTests
{
    private const string Tokyo = "ap-northeast-1";
    private const string Seoul = "ap-northeast-2";
    private static readonly IPAddress Server = IPAddress.Parse("18.130.1.2");

    public static void RunAll(Action<string, Action> test, RegionCatalog catalog)
    {
        test("自動起動: 一般ユーザーが書き換えられる場所を拒否する", RejectsWritableLocation);
        test("自動起動: Program Files 配下は許可する", AcceptsProgramFiles);
        test("配置: 必要なファイルだけをコピーし、既存の配置を更新する", CopiesOnlyAppFiles);
        test("配置: ファイル不足や同じ場所への配置は、何もせず中断する", RejectsInvalidInstall);
        test("配置: 切り替え元のプロセスIDを引数から読み取る", ParsesPreviousProcessId);
        test("自動起動: タスクXMLから実行パスを取り出す", ExtractsTaskCommand);
        test("hosts: マーカーが対でなければ何も消さずに中断する", () => RejectsUnpairedMarkers(catalog));
        test("hosts: 書き換え前の内容をバックアップし、同じ内容は重複保存しない", () => BacksUpHosts(catalog));
        test("hosts: バックアップできなければ書き換えない", () => AbortsWhenBackupFails(catalog));
        test("監視: 受信ループが1つでも止まれば異常と判定する", DetectsStoppedCapture);
        test("監視: 異常停止時は間隔を延ばして再試行する", RetriesWithBackoff);
        test("監視: ネットワーク変更とスリープ復帰で再起動する", RestartsOnNetworkChange);
        test("適用: hosts の適用・上書き・解除と旧FWクリーンアップが正しく動作する", () => HostsApplyRoundTrip(catalog));
        test("解除: 旧FWクリーンアップ失敗時も hosts を戻したうえでエラーを伝える", () => DisableAllReportsLegacyFirewallCleanupFailure(catalog));
        test("履歴: 試合直後の自動解除後も、開始時の許可リージョンで判定する", JudgesByRegionsAtStart);
        test("履歴: 再判定は当時の設定を使い、旧形式は推測しない", RejudgesWithRecordedRegions);
        test("通知: 失敗や未適用を成功と表示しない", NotifiesActualOutcome);
        test("状態: hosts を読めない間は「不明」とし、読めたら元に戻る", () => ReportsUnreadableHosts(catalog));
        test("履歴: 保護状態が不明なら、保護OFFと記録しない", RecordsUnknownProtection);
        test("リージョン定義: ファイルがない・壊れている場合は内蔵の定義を使う", () => FallsBackToBuiltInCatalog(catalog));
        test("通信: 本文が遅い応答でも実効タイムアウトで中断する", BoundedHttpTimesOut);
        test("起動保護: 危険な環境変数を検出する", DetectsDangerousEnvironmentVariables);
        test("起動保護: サニタイズ済なら再起動しない", DoesNotRelaunchWhenAlreadySanitized);
    }

    private static void RejectsWritableLocation() => WithTempDirectory(dir =>
    {
        var exe = Path.Combine(dir, "app.exe");
        File.WriteAllText(exe, "");
        Check(ProtectedLocationChecker.FindWeakness(exe) is not null, "TEMP 配下が安全と判定された");
        Check(ProtectedLocationChecker.FindWeakness(Path.Combine(dir, "none.exe")) is not null, "存在しないexeが安全と判定された");
    });

    private static void AcceptsProgramFiles()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var exe = Path.Combine(root, "Internet Explorer", "iexplore.exe");
        Check(File.Exists(exe), $"テスト用の標準ファイルがない: {exe}");
        var weakness = ProtectedLocationChecker.FindWeakness(exe);
        Check(weakness is null, $"標準フォルダが拒否された: {weakness}");
    }

    private static void CopiesOnlyAppFiles() => WithTempDirectory(dir =>
    {
        var source = Directory.CreateDirectory(Path.Combine(dir, "desktop")).FullName;
        var target = Path.Combine(dir, "installed");
        var appFiles = new[] { "DbDServerGuard.exe", "DbDServerGuard.Service.exe", "DbDServerGuard.Core.dll", "wpfgfx_cor3.dll", "regions.json" };
        foreach (var name in appFiles.Append("private-photo.jpg").Append("other.dll"))
        {
            File.WriteAllText(Path.Combine(source, name), "v1");
        }
        ServiceInstaller.CopyAppFiles(source, target);
        var copied = Directory.GetFiles(target).Select(path => Path.GetFileName(path)).ToHashSet();
        Check(copied.SetEquals(appFiles), $"コピー内容が想定外: {string.Join(",", copied)}");

        File.WriteAllText(Path.Combine(source, "DbDServerGuard.exe"), "v2");
        ServiceInstaller.CopyAppFiles(source, target);
        Check(File.ReadAllText(Path.Combine(target, "DbDServerGuard.exe")) == "v2", "更新されない");
    });

    private static void RejectsInvalidInstall() => WithTempDirectory(dir =>
    {
        var target = Path.Combine(dir, "installed");
        File.WriteAllText(Path.Combine(dir, "DbDServerGuard.exe"), "");
        Throws<FileNotFoundException>(() => ServiceInstaller.CopyAppFiles(dir, target));
        Check(!Directory.Exists(target), "ファイル不足なのに配置先が作られた");
        Throws<InvalidOperationException>(() => ServiceInstaller.CopyAppFiles(dir, dir + Path.DirectorySeparatorChar));
    });

    private static void ParsesPreviousProcessId()
    {
        Check(DbDServerGuard.App.App.ParsePreviousProcessId(new[] { "--minimized", "--wait-for-exit", "123" }) == 123, "読み取れない");
        Check(DbDServerGuard.App.App.ParsePreviousProcessId(new[] { "--wait-for-exit" }) is null, "値なしを受け付けた");
        Check(DbDServerGuard.App.App.ParsePreviousProcessId(new[] { "--wait-for-exit", "-1" }) is null, "不正な値を受け付けた");
    }

    private static void ExtractsTaskCommand()
    {
        const string exe = @"C:\Apps\My & Tools\DbDServerGuard.exe";
        var xml = StartupTaskXmlBuilder.BuildLogonTaskXml(exe, @"C:\Apps\My & Tools", @"PC\User");
        Check(StartupTaskXmlBuilder.ExtractCommand(xml) == exe, "パスを復元できない");
        Check(StartupTaskXmlBuilder.ExtractCommand("<Task/>") is null, "Commandなしで null にならない");
    }

    private static void RejectsUnpairedMarkers(RegionCatalog catalog)
    {
        var marker = HostsBlockEngine.Marker;
        var managed = catalog.GetManagedHosts();
        foreach (var text in new[]
        {
            $"127.0.0.1 localhost\r\n{marker}\r\n0.0.0.0 x\r\n10.0.0.5 my-nas\r\n",
            $"{marker}\r\na\r\n{marker}\r\n10.0.0.5 my-nas\r\n{marker}\r\n",
        })
        {
            Throws<InvalidDataException>(() => HostsBlockEngine.WriteBlock(text, null, managed));
            Throws<InvalidDataException>(() => HostsBlockEngine.WriteBlock(text, "0.0.0.0 y\n", managed));
        }
    }

    private static void BacksUpHosts(RegionCatalog catalog) => WithTempDirectory(dir =>
    {
        const string original = "127.0.0.1 localhost\r\n10.0.0.5 my-nas\r\n";
        var hosts = Path.Combine(dir, "hosts");
        var backups = Path.Combine(dir, "backups");
        File.WriteAllText(hosts, original);
        var service = new WindowsHostsService(backups, hosts);
        var block = Plan(catalog, Tokyo).RenderHostsBlock(catalog);

        for (var i = 0; i < 3; i++)
        {
            service.SetBlock(block, catalog);
            service.SetBlock(null, catalog);
        }
        Check(File.ReadAllText(hosts) == original, "解除後に元へ戻っていない");

        var saved = Directory.GetFiles(backups);
        Check(saved.Length == 2, $"バックアップ数が想定外: {saved.Length}");
        Check(saved.Any(path => File.ReadAllText(path) == original), "元の内容が保存されていない");
    });

    private static void AbortsWhenBackupFails(RegionCatalog catalog) => WithTempDirectory(dir =>
    {
        var hosts = Path.Combine(dir, "hosts");
        var blocker = Path.Combine(dir, "not-a-directory");
        File.WriteAllText(hosts, "127.0.0.1 localhost\r\n");
        File.WriteAllText(blocker, "");
        var service = new WindowsHostsService(blocker, hosts);

        Throws<IOException>(service.ResetToDefault);
        Throws<IOException>(() => service.SetBlock("0.0.0.0 x\n", catalog));
        Check(File.ReadAllText(hosts) == "127.0.0.1 localhost\r\n", "バックアップなしで書き換えられた");
    });

    private static void DetectsStoppedCapture()
    {
        var health = new CaptureHealth();
        Check(!health.IsHealthy, "開始前が正常扱い");
        health.ReportStarted();
        health.ReportStarted();
        Check(health.IsHealthy, "稼働中が異常扱い");
        health.ReportStopped();
        Check(!health.IsHealthy, "停止後も稼働中扱い");
    }

    private static void RetriesWithBackoff()
    {
        var policy = new CaptureRestartPolicy();
        var restarts = Enumerable.Range(0, 200)
            .Where(t => policy.ShouldRestart(t, isHealthy: false, () => false))
            .ToList();
        Check(restarts.SequenceEqual(new[] { 0, 5, 15, 35, 75, 135, 195 }), string.Join(",", restarts));
        Check(!policy.ShouldRestart(300, isHealthy: true, () => true), "正常時に再起動した");
    }

    private static void RestartsOnNetworkChange()
    {
        var policy = new CaptureRestartPolicy();
        policy.NotifyNetworkChanged(100);
        Check(!policy.ShouldRestart(101, true, () => true), "切替の途中で再起動した");
        Check(policy.ShouldRestart(102, true, () => true), "アドレス変更後に再起動しない");
        policy.NotifyNetworkChanged(200);
        Check(!policy.ShouldRestart(202, true, () => false), "アドレスが同じなのに再起動した");
        policy.NotifyResumed(300);
        Check(policy.ShouldRestart(302, true, () => false), "スリープ復帰後に再起動しない");
        Check(!policy.ShouldRestart(303, true, () => false), "続けて再起動した");
    }

    private static void HostsApplyRoundTrip(RegionCatalog catalog) => WithEngine(env =>
    {
        env.Engine.ApplyAsync(Plan(catalog, Tokyo), catalog).GetAwaiter().GetResult();
        var allowed1 = HostsBlockEngine.ReadBlock(env.ReadHosts())!.GetAllowedRegions(catalog);
        Check(allowed1.SetEquals(new[] { Tokyo }), "東京適用が反映されていない");

        env.Engine.ApplyAsync(Plan(catalog, Seoul), catalog).GetAwaiter().GetResult();
        var allowed2 = HostsBlockEngine.ReadBlock(env.ReadHosts())!.GetAllowedRegions(catalog);
        Check(allowed2.SetEquals(new[] { Seoul }), "ソウルへの切り替えが反映されていない");

        env.Engine.DisableAll(catalog);
        Check(env.ReadHosts() == env.OriginalHosts, "解除で元の hosts に戻らない");
        Check(env.LegacyFirewallCleanupCalls == 1, "解除時に旧FWクリーンアップが呼ばれていない");
    });

    private static void DisableAllReportsLegacyFirewallCleanupFailure(RegionCatalog catalog) => WithTempDirectory(dir =>
    {
        const string original = "127.0.0.1 localhost\r\n";
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, original);
        var hosts = new WindowsHostsService(Path.Combine(dir, "backups"), hostsPath);
        using var http = new HttpClient();

        // 1. FW サービス停止等で確認できない場合（Unavailable）は例外にせず警告を返して解除完了する（r7 #1）
        var engineUnavailable = new ProtectionEngine(
            hosts,
            http,
            Path.Combine(dir, "aws.json"),
            () => LegacyFirewallCleanupResult.Unavailable("FW サービス停止中"));
        engineUnavailable.ApplyAsync(Plan(catalog, Tokyo), catalog).GetAwaiter().GetResult();
        var warning = engineUnavailable.DisableAll(catalog);
        Check(!string.IsNullOrWhiteSpace(warning), "確認不能時の警告が返らなかった");
        Check(File.ReadAllText(hostsPath) == original, "確認不能時に hosts が元へ戻っていない");

        // 2. 旧ルールを見つけたのに削除失敗した場合（DeleteFailed）は hosts を戻したうえで例外を上げる
        var engineDeleteFailed = new ProtectionEngine(
            hosts,
            http,
            Path.Combine(dir, "aws.json"),
            () => LegacyFirewallCleanupResult.DeleteFailed("擬似削除拒否"));
        engineDeleteFailed.ApplyAsync(Plan(catalog, Tokyo), catalog).GetAwaiter().GetResult();
        Throws<InvalidOperationException>(() => engineDeleteFailed.DisableAll(catalog));
        Check(File.ReadAllText(hostsPath) == original, "旧FW削除失敗時に hosts が元へ戻っていない");
    });

    private static void JudgesByRegionsAtStart()
    {
        // 600秒でゲーム終了 → 605秒に保護が解除 → 約30秒後に試合終了を検知、という実際の順序を再現する
        var tracker = new MatchTracker();
        var ended = new List<LiveServerConnection>();
        for (long t = 0; t < 700; t++)
        {
            var samples = t < 600
                ? new[] { new ServerTrafficSample(Server, 7779, 20, 20) }
                : Array.Empty<ServerTrafficSample>();
            ended.AddRange(tracker.Tick(t, samples, t < 605 ? new[] { Tokyo } : null));
        }

        var match = ended.Single();
        Check(match.IsMatch, "試合として検知されない");
        Check(MatchHistoryEntry.FromConnection(match, Tokyo, false).Check == MatchRegionCheck.Allowed, "指定通りにならない");
        Check(MatchHistoryEntry.FromConnection(match, Seoul, false).Check == MatchRegionCheck.OutsideAllowed, "指定外にならない");
        Check(MatchHistoryEntry.FromConnection(match, null, false).Check == MatchRegionCheck.Unknown, "不明にならない");

        var unprotected = new LiveServerConnection(Server, 7779, 0);
        Check(MatchHistoryEntry.FromConnection(unprotected, Tokyo, false).Check == MatchRegionCheck.ProtectionOff, "保護OFFにならない");
    }

    private static void RejudgesWithRecordedRegions() => WithTempDirectory(dir =>
    {
        var path = Path.Combine(dir, "matches.json");
        var connection = new LiveServerConnection(Server, 7779, 0, new[] { Seoul });
        var store = new MatchHistoryStore();
        store.Add(MatchHistoryEntry.FromConnection(connection, null, false));
        store.Save(path);

        var loaded = MatchHistoryStore.Load(path);
        var entry = loaded.Matches.Single();
        var updated = entry.WithResolvedRegion(Seoul, false);
        Check(updated.Check == MatchRegionCheck.Allowed, "当時の許可リージョンで判定されない");
        Check(entry.WithResolvedRegion(Tokyo, false).Check == MatchRegionCheck.OutsideAllowed, "指定外にならない");
        Check(loaded.Replace(entry, updated) && loaded.Matches.Single() == updated, "履歴が差し替わらない");
        Check(!loaded.Replace(entry, updated), "消えた履歴を差し替えた");

        File.WriteAllText(path, """{"Matches":[{"ServerIp":"18.130.1.2","Check":"Unknown"}]}""");
        var legacy = MatchHistoryStore.Load(path).Matches.Single().WithResolvedRegion(Tokyo, false);
        Check(legacy is { RegionCode: Tokyo, Check: MatchRegionCheck.Unknown }, "旧形式の合否を推測した");
    });

    private static void NotifiesActualOutcome()
    {
        foreach (var outcome in Enum.GetValues<ApplyOutcome>())
        {
            var isSuccess = outcome == ApplyOutcome.Applied;
            var notification = ApplyNotification.For(outcome, "ラベル");
            Check(notification.IsWarning != isSuccess, $"{outcome} の警告区分が誤り");
            Check(notification.Title == "接続モードを適用しました" == isSuccess, $"{outcome} の題名が誤り");
        }
    }

    private static void ReportsUnreadableHosts(RegionCatalog catalog) => WithEngine(env =>
    {
        ProtectionStatus Status() => ProtectionEvaluator.Evaluate(env.Engine.Observe(), catalog);

        env.Engine.ApplyAsync(Plan(catalog, Tokyo), catalog).GetAwaiter().GetResult();
        using (env.LockHosts())
        {
            var hostsOnly = Status();
            Check(hostsOnly is { Health: ProtectionHealth.Unknown, AllowedRegions: null },
                $"hosts を読めないのに {hostsOnly.Health} と判定された");
        }
        Check(Status().Health == ProtectionHealth.Active, "読めるようになっても元に戻らない");

        env.Engine.DisableAll(catalog);
        Check(Status().Health == ProtectionHealth.Disabled, "解除後に無効と判定されない");
    });

    private static void RecordsUnknownProtection()
    {
        var tracker = new MatchTracker();
        for (long t = 0; t < 300; t++)
        {
            tracker.Tick(t, new[] { new ServerTrafficSample(Server, 7779, 20, 20) }, isProtectionUnknown: t < 10);
        }
        var entry = MatchHistoryEntry.FromConnection(tracker.FinishAll().Single(), Tokyo, false);
        Check(entry.Check == MatchRegionCheck.Unknown, $"{entry.Check} と記録された");
        Check(entry.WithResolvedRegion(Tokyo, false).Check == MatchRegionCheck.Unknown, "再判定で合否を推測した");
    }

    private static void FallsBackToBuiltInCatalog(RegionCatalog catalog) => WithTempDirectory(dir =>
    {
        var path = Path.Combine(dir, "regions.json");
        Check(RegionCatalog.LoadOrBuiltIn(path) is { Error: not null } missing &&
            missing.Catalog.GetManagedHosts().SetEquals(catalog.GetManagedHosts()), "ファイルがないと起動できない");

        foreach (var broken in new[]
        {
            "", "{", "null", "[]", """{"regions":null}""", """{"regions":[]}""", """{"regions":[null]}""",
            """{"regions":[{"code":"","hosts":["a"]}]}""",
            """{"regions":[{"code":"x","hosts":null}]}""",
            """{"regions":[{"code":"x","hosts":[]}]}""",
            """{"regions":[{"code":"x","hosts":[null]}]}""",
            """{"regions":[{"code":"x","hosts":["a"]}],"alwaysBlocked":null}""",
            """{"regions":[{"code":"x","hosts":["a"]}],"alwaysBlocked":[{"code":"y","hosts":null}]}""",
        })
        {
            File.WriteAllText(path, broken);
            var result = RegionCatalog.LoadOrBuiltIn(path);
            Check(result.Error is not null && result.Catalog.Regions.Count == catalog.Regions.Count, $"壊れた定義を受け付けた: {broken}");
            Check(File.ReadAllText(path) == broken, "ユーザーのファイルを書き換えた");
        }

        File.WriteAllText(path, """{"regions":[{"code":"ap-northeast-1","hosts":["gamelift.ap-northeast-1.amazonaws.com"]}]}""");
        var valid = RegionCatalog.LoadOrBuiltIn(path);
        Check(valid.Error is null && valid.Catalog.Regions.Single().Code == "ap-northeast-1", "正しいファイルが使われない");
    });

    private static BlockPlan Plan(RegionCatalog catalog, params string[] regions) =>
        BlockPlan.Create(regions, catalog)!;

    private static void BoundedHttpTimesOut()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // ヘッダだけ返して本文を送らず放置し、本文読み取りのハングを再現する。
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            var headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n");
            await stream.WriteAsync(headers);
            await stream.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(5));
        });

        try
        {
            using var http = new HttpClient();
            var sw = Stopwatch.StartNew();
            Throws<OperationCanceledException>(() =>
                BoundedHttp.GetStringAsync(http, $"http://127.0.0.1:{port}/", 100_000, default, TimeSpan.FromMilliseconds(500))
                    .GetAwaiter().GetResult());
            sw.Stop();
            Check(sw.Elapsed < TimeSpan.FromSeconds(3), $"本文読み取りのタイムアウトが効かなかった: {sw.Elapsed}");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void DetectsDangerousEnvironmentVariables()
    {
        const string name = "DOTNET_STARTUP_HOOKS";
        var original = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, @"C:\evil\hook.dll");
            Check(EnvironmentGuard.FindDangerousVariables().Contains(name), "危険な環境変数を検出できなかった");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, original);
        }
    }

    private static void DoesNotRelaunchWhenAlreadySanitized()
    {
        var originalFlag = Environment.GetEnvironmentVariable(EnvironmentGuard.SanitizedFlag);
        var originalHook = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", @"C:\evil\hook.dll");
            Environment.SetEnvironmentVariable(EnvironmentGuard.SanitizedFlag, "1");
            Check(!EnvironmentGuard.TryRelaunchSanitized(Array.Empty<string>()), "サニタイズ済みでも再起動を試みた");
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentGuard.SanitizedFlag, originalFlag);
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", originalHook);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"{typeof(T).Name} が発生しなかった");
    }

    private static void WithTempDirectory(Action<string> body)
    {
        var dir = Directory.CreateTempSubdirectory("dsg-test-").FullName;
        try
        {
            body(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void WithEngine(Action<EngineEnvironment> body) => WithTempDirectory(dir =>
    {
        using var http = new HttpClient();
        body(new EngineEnvironment(dir, http));
    });

    private sealed class EngineEnvironment
    {
        private readonly string _hostsPath;

        public string OriginalHosts => "127.0.0.1 localhost\r\n";
        public int LegacyFirewallCleanupCalls { get; private set; }
        public ProtectionEngine Engine { get; }

        public EngineEnvironment(string dir, HttpClient http)
        {
            _hostsPath = Path.Combine(dir, "hosts");
            File.WriteAllText(_hostsPath, OriginalHosts);
            var hosts = new WindowsHostsService(Path.Combine(dir, "backups"), _hostsPath);
            Engine = new ProtectionEngine(hosts, http, Path.Combine(dir, "aws.json"), () =>
            {
                LegacyFirewallCleanupCalls++;
                return LegacyFirewallCleanupResult.Ok(0);
            });
        }

        public string ReadHosts() => File.ReadAllText(_hostsPath);

        public IDisposable LockHosts() => new FileStream(_hostsPath, FileMode.Open, FileAccess.Read, FileShare.None);
    }
}
