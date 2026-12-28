using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using DbDServerGuard.Service;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Tests;

/// <summary>
/// 権限分離（通常権限 UI ＋ LocalSystem サービス）と名前付きパイプ IPC のセキュリティ・不具合回帰テスト。
/// </summary>
internal static class PrivilegeSeparationTests
{
    public static void RunAll(Action<string, Action> test, RegionCatalog catalog)
    {
        test("権限分離: IpcFraming の往復・サイズ上限超過・途中切断を正しく検証する", IpcFramingEnforcesBounds);
        test("権限分離: IpcCommandHandler は未許可コマンドと未知リージョン指定を拒否する", IpcHandlerEnforcesAllowlist);
        test("権限分離: 本番の PipeSecurity（INTERACTIVE ReadWrite）で通常権限クライアントが接続・往復できる", EndToEndNamedPipeWithProductionAcl);
        test("権限分離: PipeSecurity は INTERACTIVE に CreateNewInstance を与えない", PipeAclPreventsSquatting);
        test("権限分離: FirstPipeInstance により同名パイプの事前占有を検知して拒否する", FirstPipeInstanceRejectsSquatting);
        test("権限分離: 一時的なパイプ先取りが解放されたら FirstPipeInstance のまま自動復帰して通信できる", FirstPipeInstanceRecoversAfterSquatterReleases);
        test("権限分離: 同一 PID からの同時接続上限により接続占有を防ぎ即時切断する", PerPidLimitPreventsConnectionFlood);
        test("権限分離: AWS 更新の処理中でも同一 PID からの監視と適用・すべて解除が成功する", SlowRefreshDoesNotBlockMonitorOrDisableAll);
        test("権限分離: 処理中要求の上限に達しても DisableAll は優先受付される", PriorityDisableBypassesActiveRequestLimit);
        test("権限分離: ServiceRuntime は片方のループが異常終了したらもう一方も停止して例外を伝播する", ServiceRuntimeFailsFastWhenSubtaskFaults);
        test("権限分離: 管理操作の終了コードから具体的な日本語エラー理由を復元できる", ServiceExitCodesDescribeFailureReasons);
        test("権限分離: 単一スレッド SynchronizationContext 上でも IPC 呼び出しがデッドロックしない", NoDeadlockOnUiSynchronizationContext);
        test("権限分離: アンインストール前解除に失敗したら例外を握りつぶさず中断する", UninstallPropagatesCleanupFailure);
        test("権限分離: 所有者が一般ユーザーの ProgramData 既存フォルダは退避して信用しない", UntrustedOwnerDirectoryIsQuarantined);
        test("権限分離: アンインストール前解除で旧バージョンの last-apply.json も片付ける", UninstallCleansUpLegacyLastApply);
        test("権限分離: 更新時クリーンアップが旧 FW ルール掃除と失敗伝播を行う", InstallCleanupHandlesLegacyFirewallRules);
        test("権限分離: サービス版不一致および ServiceVersion 欠落を検知する", DetectsServiceVersionMismatch);
        test("権限分離: UserRunStartupService のコマンドライン生成と抽出", UserRunStartupRoundTrip);
        test("権限分離: DbDServerGuard.App の app.manifest は asInvoker（通常権限）になっている", AppManifestIsAsInvoker);
        test("権限分離: 偽サービスパイプ接続時に PID 検証が UnauthorizedAccessException で拒否する", ClientRejectsUnregisteredPipeServer);
        test("権限分離: ValidateInstallSource は必須ファイル不足を UAC 前に検知する", ValidateInstallSourceChecksRequiredFiles);
        SetupAndRetryTests.RunAll(test);
    }

    private static void IpcFramingEnforcesBounds()
    {
        using var ms = new MemoryStream();
        var req = new IpcRequest { Command = IpcCommands.GetStatus };
        IpcFraming.WriteMessageAsync(ms, req, maxBytes: 1024).GetAwaiter().GetResult();
        ms.Position = 0;
        var decoded = IpcFraming.ReadMessageAsync<IpcRequest>(ms, maxBytes: 1024).GetAwaiter().GetResult();
        Check(decoded.Command == IpcCommands.GetStatus, "往復デコード不一致");

        var huge = new IpcRequest { Command = IpcCommands.Apply, AllowedRegions = new List<string> { new string('X', 2048) } };
        using var ms2 = new MemoryStream();
        Throws<InvalidDataException>(() =>
            IpcFraming.WriteMessageAsync(ms2, huge, maxBytes: 1024).GetAwaiter().GetResult());

        using var fakeLen = new MemoryStream(BitConverter.GetBytes(IpcConstants.MaxMessageBytes + 1));
        Throws<InvalidDataException>(() =>
            IpcFraming.ReadMessageAsync<IpcRequest>(fakeLen, IpcConstants.MaxMessageBytes).GetAwaiter().GetResult());
    }

    private static void IpcHandlerEnforcesAllowlist() => WithTempDir(dir =>
    {
        var (handler, _) = CreateTestHandler(dir);

        foreach (var cmd in new[] { "", "ResetHosts", "SaveRegions", "Uninstall", "ExecShell", "DisableFirewallOnly" })
        {
            var r = handler.HandleAsync(new IpcRequest { Command = cmd }).GetAwaiter().GetResult();
            Check(!r.Ok, $"未許可コマンド '{cmd}' が成功してしまった");
        }

        var badRegion = handler.HandleAsync(new IpcRequest
        {
            Command = IpcCommands.Apply,
            AllowedRegions = new List<string> { "nonexistent-region" },
        }).GetAwaiter().GetResult();
        Check(!badRegion.Ok, "未知リージョンが許可された");

        // null 要素を含む不正な要求でも内部例外文（Object reference...）を返さず安全に拒否すること（r6 #5 回帰）
        var nullRegion = handler.HandleAsync(new IpcRequest
        {
            Command = IpcCommands.Apply,
            AllowedRegions = new List<string> { null! },
        }).GetAwaiter().GetResult();
        Check(!nullRegion.Ok && !(nullRegion.Error?.Contains("Object reference", StringComparison.OrdinalIgnoreCase) ?? false),
            $"null リージョンへの返答が不正: {nullRegion.Error}");
    });

    /// <summary>
    /// テスト専用の CurrentUserOnly ではなく、本番と同じ IpcPipeServer.BuildPipeSecurity() を使って
    /// 実際に NamedPipeClientStream(InOut) で接続・往復できることを検証する（r2 #1 回帰テスト）。
    /// </summary>
    private static void EndToEndNamedPipeWithProductionAcl() => WithTempDir(dir =>
    {
        var (handler, hostsPath) = CreateTestHandler(dir);
        var pipeName = $"DbDServerGuard_ProdAclTest_{Environment.ProcessId}_{Guid.NewGuid():N}";

        using var cts = new CancellationTokenSource();
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: false);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));

        try
        {
            Thread.Sleep(120);
            // テスト環境は SCM 未登録のため PID 照合のみオフにし、パイプ ACL は本番設定をそのまま通す
            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: false);

            var status0 = client.GetStatusAsync().GetAwaiter().GetResult();
            Check(status0.Ok && status0.Status is { HasHostsBlock: false }, "本番 ACL での初期 GetStatus 失敗");

            var apply = client.ApplyAsync(new[] { "ap-northeast-1" })
                .GetAwaiter().GetResult();
            Check(apply.Ok && apply.Status is { HasHostsBlock: true }, $"Apply 失敗: {apply.Error}");
            Check(File.ReadAllText(hostsPath).Contains("0.0.0.0  gamelift.ap-northeast-2.amazonaws.com"), "hosts に反映されていない");

            var traffic = client.DrainTrafficSamplesAsync().GetAwaiter().GetResult();
            Check(traffic.Ok && traffic.TrafficBatch is { Samples.Count: 1 } &&
                  traffic.TrafficBatch.Samples[0].ServerIp == "18.130.1.2" &&
                  traffic.TrafficBatch.Samples[0].EstimatedPingMs == 12,
                "DrainTrafficSamples の往復に失敗");

            var disable = client.DisableAllAsync().GetAwaiter().GetResult();
            Check(disable.Ok && disable.Status is { HasHostsBlock: false }, "DisableAll 失敗");
        }
        finally
        {
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    private static void PipeAclPreventsSquatting()
    {
        var security = IpcPipeServer.BuildPipeSecurity();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var interactiveSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
        var interactiveRule = rules.FirstOrDefault(r => r.IdentityReference.Equals(interactiveSid));
        Check(interactiveRule is not null, "INTERACTIVE の許可ルールがない");
        Check((interactiveRule!.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite,
            "INTERACTIVE に ReadWrite が含まれていない");
        Check((interactiveRule.PipeAccessRights & PipeAccessRights.CreateNewInstance) == 0,
            "INTERACTIVE に CreateNewInstance が付与されている（パイプ乗っ取りの恐れ）");

        var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        Check(!rules.Any(r => r.IdentityReference.Equals(everyoneSid)), "Everyone に権限が付与されている");
    }

    private static void FirstPipeInstanceRejectsSquatting() => WithTempDir(dir =>
    {
        var (handler, _) = CreateTestHandler(dir);
        var pipeName = $"DbDServerGuard_SquatTest_{Environment.ProcessId}_{Guid.NewGuid():N}";

        // 先に別サーバーが同名パイプを作成しておく
        using var squatter = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: false);
        Throws<UnauthorizedAccessException>(() =>
        {
            using var second = server.CreatePipeInstance(firstPipeInstance: true);
        });
    });

    /// <summary>
    /// r3 #1 回帰テスト: 起動直前に別プロセスが同名パイプを先取りしても、相手解放後に
    /// FirstPipeInstance を維持したまま自動復帰して正規クライアントが接続できること。
    /// </summary>
    private static void FirstPipeInstanceRecoversAfterSquatterReleases() => WithTempDir(dir =>
    {
        var (handler, _) = CreateTestHandler(dir);
        var pipeName = $"DbDServerGuard_RecoverTest_{Environment.ProcessId}_{Guid.NewGuid():N}";

        var squatter = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        using var cts = new CancellationTokenSource();
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: false);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));

        try
        {
            // 先取りされている間も RunAsync が異常終了せず待機していること
            Thread.Sleep(350);
            Check(!serverTask.IsCompleted, "パイプ先取り中に RunAsync が終了してしまった");

            // 先取りを解放すると自動で FirstPipeInstance を取得して復帰すること
            squatter.Dispose();
            squatter = null;

            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: false);
            IpcResponse? resp = null;
            for (var i = 0; i < 15; i++)
            {
                Thread.Sleep(200);
                try
                {
                    resp = client.GetStatusAsync().GetAwaiter().GetResult();
                    if (resp.Ok) break;
                }
                catch
                {
                    // 復帰待ち
                }
            }
            Check(resp is { Ok: true }, "パイプ解放後にサービスが自動復帰できなかった");
        }
        finally
        {
            squatter?.Dispose();
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    /// <summary>
    /// r3 #2 回帰テスト: 同一 PID からの無言接続が上限を超えたら即時切断し、他 PID 用の枠を枯渇させないこと。
    /// </summary>
    private static void PerPidLimitPreventsConnectionFlood() => WithTempDir(dir =>
    {
        var (handler, _) = CreateTestHandler(dir);
        var pipeName = $"DbDServerGuard_PidLimitTest_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: false, maxConnectionsPerPid: 2);

        // 1. 同一 PID は 2 枠まで、別 PID は独立して確保できること
        Check(server.TryAcquirePidSlot(1001), "PID 1001 の 1 枠目失敗");
        Check(server.TryAcquirePidSlot(1001), "PID 1001 の 2 枠目失敗");
        Check(!server.TryAcquirePidSlot(1001), "PID 1001 の 3 枠目が許可されてしまった");
        Check(server.TryAcquirePidSlot(2002), "別 PID 2002 が影響を受けた");
        server.ReleasePidSlot(1001);
        server.ReleasePidSlot(1001);
        server.ReleasePidSlot(2002);

        // 2. 実パイプ上で 2 本の無言接続を保持した状態で 3 本目を送ると、2 秒待たず即座に切断されること
        // （テスト実行時は非管理者のため、本番 ACL では 2 本目の CreateNewInstance 自体が OS に拒否される。
        //   複数同時接続のテストでは CurrentUserOnly パイプを使用して PID 単位の即時切断を検証する）
        var multiServer = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: true, maxConnectionsPerPid: 2);
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(() => multiServer.RunAsync(cts.Token));
        var held = new List<NamedPipeClientStream>();
        try
        {
            Thread.Sleep(120);
            for (var i = 0; i < 2; i++)
            {
                var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                c.Connect(2000);
                held.Add(c);
            }
            Thread.Sleep(100);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var third = new ServiceIpcClient(pipeName, verifyServiceProcess: false);
            var rejected = false;
            try
            {
                _ = third.GetStatusAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException)
            {
                rejected = true;
            }
            sw.Stop();
            Check(rejected && sw.Elapsed < TimeSpan.FromMilliseconds(1500),
                $"3本目が即時切断されなかった (rejected={rejected}, elapsed={sw.Elapsed})");
        }
        finally
        {
            foreach (var c in held) c.Dispose();
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    /// <summary>
    /// r4 #1 再現・回帰テスト:
    /// AWS 範囲の更新が同じ PID から複数並行処理中であっても、
    /// 同一 PID からの監視データ取得・状態取得・適用・「すべて解除」が拒否されず成功することを検証する。
    /// </summary>
    private static void SlowRefreshDoesNotBlockMonitorOrDisableAll() => WithTempDir(dir =>
    {
        const string originalHosts = "127.0.0.1 localhost\r\n";
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, originalHosts);
        var hostsSvc = new WindowsHostsService(Path.Combine(dir, "backups"), hostsPath);
        using var gate = new BlockingAwsHandler();
        using var http = new HttpClient(gate);
        var engine = new ProtectionEngine(hostsSvc, http, Path.Combine(dir, "aws.json"), () => LegacyFirewallCleanupResult.Ok(0));
        var diag = new DiagnosticsService(hostsSvc, engine);

        var handler = new IpcCommandHandler(
            engine,
            diag,
            drainTraffic: () => new List<ServerTrafficSample>
            {
                new(IPAddress.Parse("18.130.1.2"), 7779, 5, 5, EstimatedPingMs: 14),
            },
            getSnifferState: () => (true, "ETW", null),
            regionsJsonPath: Path.Combine(AppContext.BaseDirectory, "regions.json"));

        var pipeName = $"DbDServerGuard_R4Repro_{Environment.ProcessId}_{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource();
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: true);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));

        try
        {
            Thread.Sleep(120);
            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: false);

            // 1. 応答待ちで滞留する AWS 更新を 2 本同時に開始
            var refresh1 = client.RefreshAwsRangesAsync();
            var refresh2 = client.RefreshAwsRangesAsync();
            Thread.Sleep(200);

            // 2. その最中に、同じ PID から監視取得・状態取得・適用・「すべて解除」を送信しても成功すること
            var drainResp = client.DrainTrafficSamplesAsync().GetAwaiter().GetResult();
            Check(drainResp.Ok && drainResp.TrafficBatch is { Samples.Count: 1 },
                $"処理中の監視取得が失敗した: {drainResp.Error}");

            var statusResp = client.GetStatusAsync().GetAwaiter().GetResult();
            Check(statusResp.Ok && statusResp.Status is not null,
                $"処理中の状態取得が失敗した: {statusResp.Error}");

            var applyResp = client.ApplyAsync(new[] { "ap-northeast-1" }).GetAwaiter().GetResult();
            Check(applyResp.Ok && applyResp.Status is { HasHostsBlock: true },
                $"処理中の適用が失敗した: {applyResp.Error}");

            var disableResp = client.DisableAllAsync().GetAwaiter().GetResult();
            Check(disableResp.Ok, $"処理中のすべて解除が失敗した: {disableResp.Error}");

            gate.Release();
            Check(refresh1.GetAwaiter().GetResult().Ok && refresh2.GetAwaiter().GetResult().Ok, "AWS 更新が失敗した");
            Check(File.ReadAllText(hostsPath) == originalHosts, "解除後に hosts へ制限が残ってしまった");
        }
        finally
        {
            gate.Release();
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    /// <summary>
    /// 処理中要求の PID 上限（テスト用に 2 に設定）が埋まった状態でも、
    /// 通常コマンドは上限エラーで制御しつつ DisableAll は常に受け付けられることを検証する。
    /// </summary>
    private static void PriorityDisableBypassesActiveRequestLimit() => WithTempDir(dir =>
    {
        const string originalHosts = "127.0.0.1 localhost\r\n";
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, originalHosts);
        var hostsSvc = new WindowsHostsService(Path.Combine(dir, "backups"), hostsPath);
        using var gate = new BlockingAwsHandler();
        using var http = new HttpClient(gate);
        var engine = new ProtectionEngine(hostsSvc, http, Path.Combine(dir, "aws.json"), () => LegacyFirewallCleanupResult.Ok(0));
        var diag = new DiagnosticsService(hostsSvc, engine);

        var handler = new IpcCommandHandler(
            engine,
            diag,
            drainTraffic: () => new List<ServerTrafficSample>(),
            getSnifferState: () => (true, "ETW", null),
            regionsJsonPath: Path.Combine(AppContext.BaseDirectory, "regions.json"));

        var pipeName = $"DbDServerGuard_PriorityTest_{Environment.ProcessId}_{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource();
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: true, maxConnectionsPerPid: 2, maxActiveRequestsPerPid: 2);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));

        try
        {
            Thread.Sleep(120);
            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: false);

            var slow1 = client.RefreshAwsRangesAsync();
            var slow2 = client.RefreshAwsRangesAsync();
            Thread.Sleep(200);

            // 非優先コマンドは処理中上限 (2) に達しているため上限エラー応答になる
            var limited = client.GetStatusAsync().GetAwaiter().GetResult();
            Check(!limited.Ok && (limited.Error?.Contains("上限") ?? false),
                $"上限超過時のエラー応答が想定外: ok={limited.Ok}, err={limited.Error}");

            // DisableAll は上限免除で必ず成功する
            var disable = client.DisableAllAsync().GetAwaiter().GetResult();
            Check(disable.Ok, $"DisableAll が上限で拒否された: {disable.Error}");

            gate.Release();
            _ = slow1.GetAwaiter().GetResult();
            _ = slow2.GetAwaiter().GetResult();
            Check(File.ReadAllText(hostsPath) == originalHosts, "hosts に制限が残った");
        }
        finally
        {
            gate.Release();
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    private static void ServiceRuntimeFailsFastWhenSubtaskFaults()
    {
        using var cts = new CancellationTokenSource();
        var siblingCancelled = false;

        Throws<InvalidOperationException>(() =>
            ServiceRuntime.RunSupervisedAsync(
                async ct =>
                {
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { siblingCancelled = true; throw; }
                },
                async _ =>
                {
                    await Task.Delay(50);
                    throw new InvalidOperationException("擬似パイプループ異常終了");
                },
                cts.Token).GetAwaiter().GetResult());

        Check(siblingCancelled, "片方のループ異常終了時にもう一方のループがキャンセルされなかった");
    }

    private static void ServiceExitCodesDescribeFailureReasons()
    {
        foreach (var code in new[]
        {
            ServiceExitCodes.InvalidArguments,
            ServiceExitCodes.UnsafeLocation,
            ServiceExitCodes.InvalidRegionsJson,
            ServiceExitCodes.ProtectionCleanupFailed,
            ServiceExitCodes.ServiceControlFailed,
            ServiceExitCodes.HostsResetFailed,
            ServiceExitCodes.MissingRequiredFiles,
        })
        {
            var desc = ServiceExitCodes.Describe(code);
            Check(!string.IsNullOrWhiteSpace(desc) && desc.Contains(code.ToString()), $"終了コード {code} の説明が不適切: {desc}");
        }

        // 不正 regions.json 保存時は InvalidRegionsJson (11) の ServiceAdminException を投げること
        WithTempDir(dir =>
        {
            var badJson = Path.Combine(dir, "bad.json");
            File.WriteAllText(badJson, """{"regions":[{"code":"x","hosts":["evil.com"]}]}""");
            try
            {
                ServiceInstaller.SaveRegions(badJson, Path.Combine(dir, "out.json"));
                throw new Exception("例外が発生しなかった");
            }
            catch (ServiceAdminException ex)
            {
                Check(ex.ExitCode == ServiceExitCodes.InvalidRegionsJson, $"想定外の終了コード: {ex.ExitCode}");
            }
        });
    }

    private static void NoDeadlockOnUiSynchronizationContext() => WithTempDir(dir =>
    {
        var (handler, _) = CreateTestHandler(dir);
        var pipeName = $"DbDServerGuard_SyncCtxTest_{Environment.ProcessId}_{Guid.NewGuid():N}";

        using var cts = new CancellationTokenSource();
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: false);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));

        var prevCtx = SynchronizationContext.Current;
        try
        {
            Thread.Sleep(120);
            // Post された継続を実行しない擬似単一スレッドコンテキスト上で GetResult しても
            // ConfigureAwait(false) によりデッドロックしないことを検証する（r2 #2 回帰テスト）
            SynchronizationContext.SetSynchronizationContext(new BlockingSyncContext());

            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: false);
            var task = client.DisableAllAsync();
            var completed = task.Wait(TimeSpan.FromSeconds(3));
            Check(completed && task.Result.Ok, "SynchronizationContext 上でデッドロックまたは失敗した");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    private static void UninstallPropagatesCleanupFailure() => WithTempDir(dir =>
    {
        var hostsPath = Path.Combine(dir, "hosts");
        var regionsPath = Path.Combine(AppContext.BaseDirectory, "regions.json");
        var (catalog, _) = RegionCatalog.LoadOrBuiltIn(regionsPath);
        var plan = BlockPlan.Create(new[] { "ap-northeast-1" }, catalog)!;
        var appliedHosts = HostsBlockEngine.WriteBlock(
            "127.0.0.1 localhost\r\n",
            plan.RenderHostsBlock(catalog),
            catalog.GetManagedHosts(),
            "\r\n");
        File.WriteAllText(hostsPath, appliedHosts);

        var blocker = Path.Combine(dir, "not-a-dir");
        File.WriteAllText(blocker, "");
        var hostsSvc = new WindowsHostsService(blocker, hostsPath);

        Throws<IOException>(() =>
            ServiceInstaller.DisableProtectionBeforeUninstall(hostsSvc, () => LegacyFirewallCleanupResult.Ok(0), dir, regionsPath));
    });

    private static void UntrustedOwnerDirectoryIsQuarantined() => WithTempDir(dir =>
    {
        var target = Path.Combine(dir, "DbDServerGuard");
        Directory.CreateDirectory(target);
        var plantedCache = Path.Combine(target, "aws-ip-ranges.json");
        File.WriteAllText(plantedCache, "{\"fake\":true}");

        // 管理者権限（CI など）では既定の所有者が Administrators になるため、実行ユーザー本人を明示する。
        var targetInfo = new DirectoryInfo(target);
        var ownerSecurity = new System.Security.AccessControl.DirectorySecurity();
        ownerSecurity.SetOwner(System.Security.Principal.WindowsIdentity.GetCurrent().User!);
        targetInfo.SetAccessControl(ownerSecurity);

        var quarantined = ProtectedDataDirectory.QuarantineIfUntrustedOwner(target);
        Check(quarantined, "一般ユーザー所有の既存フォルダが退避されなかった");
        Check(!Directory.Exists(target), "元の場所にフォルダが残っている");
        Check(Directory.GetDirectories(dir, "DbDServerGuard.untrusted-*").Length == 1, "退避先フォルダが見つからない");
    });

    private static void UninstallCleansUpLegacyLastApply() => WithTempDir(dir =>
    {
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");
        var hostsSvc = new WindowsHostsService(Path.Combine(dir, "backups"), hostsPath);
        var lastApplyPath = Path.Combine(dir, "last-apply.json");
        File.WriteAllText(lastApplyPath, """{"StrictFirewall":true,"GameExecutableFound":true}""");
        var regionsPath = Path.Combine(AppContext.BaseDirectory, "regions.json");
        var legacyCleanupCalled = false;

        ServiceInstaller.DisableProtectionBeforeUninstall(hostsSvc, () =>
        {
            legacyCleanupCalled = true;
            return LegacyFirewallCleanupResult.Ok(0);
        }, dir, regionsPath);
        Check(legacyCleanupCalled, "アンインストール前解除で旧FWクリーンアップが呼ばれなかった");
        Check(!File.Exists(lastApplyPath), "旧バージョンの last-apply.json が残ってしまった");
    });

    private static void InstallCleanupHandlesLegacyFirewallRules() => WithTempDir(dir =>
    {
        var lastApplyPath = Path.Combine(dir, "last-apply.json");
        File.WriteAllText(lastApplyPath, """{"StrictFirewall":true}""");
        var called = 0;

        // 1. 正常掃除（Ok）
        var warn0 = ServiceInstaller.CleanupLegacyArtifactsOnInstall(dir, () =>
        {
            called++;
            return LegacyFirewallCleanupResult.Ok(3);
        });
        Check(called == 1 && warn0 is null, "更新時に旧 FW 掃除が正常動作しなかった");
        Check(!File.Exists(lastApplyPath), "更新時に旧 last-apply.json が削除されなかった");

        // 2. FW サービス停止等で確認不能（Unavailable）は中断せず警告を返して継続する（r7 #1）
        File.WriteAllText(lastApplyPath, """{"StrictFirewall":true}""");
        var warn1 = ServiceInstaller.CleanupLegacyArtifactsOnInstall(
            dir,
            () => LegacyFirewallCleanupResult.Unavailable("FW サービス停止中"));
        Check(!string.IsNullOrWhiteSpace(warn1), "確認不能時の警告が返らなかった");
        Check(!File.Exists(lastApplyPath), "確認不能時に last-apply.json が削除されなかった");

        // 3. 旧ルールを見つけたのに削除失敗（DeleteFailed）は ProtectionCleanupFailed で中断する
        try
        {
            ServiceInstaller.CleanupLegacyArtifactsOnInstall(dir, () => LegacyFirewallCleanupResult.DeleteFailed("擬似削除失敗"));
            throw new Exception("例外が発生しなかった");
        }
        catch (ServiceAdminException ex)
        {
            Check(ex.ExitCode == ServiceExitCodes.ProtectionCleanupFailed, $"想定外の終了コード: {ex.ExitCode}");
        }
    });

    private static void DetectsServiceVersionMismatch()
    {
        // ServiceVersion 欠落 JSON をデシリアライズしても自分の版と誤認しないこと（r6 #3 回帰）
        var missing = System.Text.Json.JsonSerializer.Deserialize<IpcResponse>("""{"Ok":true}""")!;
        Check(missing.ServiceVersion is null, "欠落時に既定値が埋まってしまった");
        Check(IpcConstants.CompareServiceVersion(missing.ServiceVersion) == ServiceVersionComparison.Unknown, "欠落を Unknown と判定できなかった");
        Check(IpcConstants.CompareServiceVersion("1.0.0-svc1") == ServiceVersionComparison.ServiceOlder, "旧版を ServiceOlder と判定できなかった");
        Check(IpcConstants.CompareServiceVersion("1.2.0-svc3") == ServiceVersionComparison.ServiceNewer, "新版を ServiceNewer と判定できなかった");
        Check(IpcConstants.CompareServiceVersion("1.1.0-svc99") == ServiceVersionComparison.ServiceNewer, "同一アプリの新しい svc 版を ServiceNewer と判定できなかった");
        Check(IpcConstants.CompareServiceVersion(IpcConstants.ServiceVersion) == ServiceVersionComparison.Match, "同一版を Match と判定できなかった");
        Check(!IpcConstants.IsServiceVersionMismatch(IpcConstants.ServiceVersion), "同一版を誤って不一致と判定した");
    }

    private static void ClientRejectsUnregisteredPipeServer() => WithTempDir(dir =>
    {
        var (handler, _) = CreateTestHandler(dir);
        var pipeName = $"DbDServerGuard_FakeSvcTest_{Environment.ProcessId}_{Guid.NewGuid():N}";

        using var cts = new CancellationTokenSource();
        var server = new IpcPipeServer(handler, pipeName, currentUserOnlyForTests: false);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token));

        try
        {
            Thread.Sleep(120);
            // verifyServiceProcess: true（本番既定）のクライアントが偽パイプへ接続すると拒否されること
            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: true);
            Throws<UnauthorizedAccessException>(() => client.GetStatusAsync().GetAwaiter().GetResult());
        }
        finally
        {
            cts.Cancel();
            try { serverTask.Wait(2000); } catch { }
        }
    });

    private static void UserRunStartupRoundTrip()
    {
        const string exe = @"C:\Program Files\DbDServerGuard\DbDServerGuard.exe";
        var cmd = UserRunStartupService.BuildCommandLine(exe);
        Check(cmd == $"\"{exe}\" --minimized", $"コマンドライン形式が不正: {cmd}");
        Check(UserRunStartupService.ExtractExecutablePath(cmd) == exe, "コマンドラインから exe パスを復元できない");
    }

    private static void AppManifestIsAsInvoker()
    {
        var manifestPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "DbDServerGuard.App", "app.manifest"));
        Check(File.Exists(manifestPath), $"app.manifest が見つからない: {manifestPath}");
        var content = File.ReadAllText(manifestPath);
        Check(content.Contains("level=\"asInvoker\"", StringComparison.Ordinal), "app.manifest が asInvoker になっていない");
        Check(!content.Contains("requireAdministrator", StringComparison.Ordinal), "app.manifest に requireAdministrator が残っている");
    }

    private static void ValidateInstallSourceChecksRequiredFiles() => WithTempDir(dir =>
    {
        File.WriteAllText(Path.Combine(dir, "DbDServerGuard.exe"), "");
        File.WriteAllText(Path.Combine(dir, "regions.json"), "");
        var missingErr = ServiceIpcClient.ValidateInstallSource(dir);
        Check(missingErr is not null && missingErr.Contains("DbDServerGuard.Service.exe"),
            $"Service.exe 不足が検知されなかった: {missingErr}");

        File.WriteAllText(Path.Combine(dir, "DbDServerGuard.Service.exe"), "");
        Check(ServiceIpcClient.ValidateInstallSource(dir) is null, "3ファイル揃っているのにエラーになった");
    });

    private static (IpcCommandHandler Handler, string HostsPath) CreateTestHandler(string dir)
    {
        var hostsPath = Path.Combine(dir, "hosts");
        File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");
        var hostsSvc = new WindowsHostsService(Path.Combine(dir, "backups"), hostsPath);
        using var http = new HttpClient();
        var engine = new ProtectionEngine(hostsSvc, http, Path.Combine(dir, "aws.json"), () => LegacyFirewallCleanupResult.Ok(0));
        var diag = new DiagnosticsService(hostsSvc, engine);
        var regionsPath = Path.Combine(AppContext.BaseDirectory, "regions.json");

        var handler = new IpcCommandHandler(
            engine,
            diag,
            drainTraffic: () => new List<ServerTrafficSample>
            {
                new(IPAddress.Parse("18.130.1.2"), 7779, 10, 10, EstimatedPingMs: 12),
            },
            getSnifferState: () => (true, "ETW", null),
            regionsJsonPath: regionsPath);

        return (handler, hostsPath);
    }

    private sealed class BlockingSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // UI スレッドがブロック中であることを再現するため、継続を一切ディスパッチしない
        }
    }

    private sealed class BlockingAwsHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await _released.Task.ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"createDate":"x","prefixes":[{"ip_prefix":"3.120.0.0/14","region":"eu-central-1","service":"EC2"}]}"""),
            };
        }
    }

    private static void WithTempDir(Action<string> body)
    {
        var dir = Directory.CreateTempSubdirectory("dsg-priv-test-").FullName;
        try { body(dir); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"{typeof(T).Name} が発生しなかった");
    }
}
