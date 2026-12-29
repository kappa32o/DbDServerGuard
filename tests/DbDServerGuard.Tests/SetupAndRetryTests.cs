using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using DbDServerGuard.Service;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Tests;

/// <summary>r8 で残っていた低リスク 4 件（上書き防止・警告の表示・停止後の掃除・送り直し）の回帰テスト。</summary>
internal static class SetupAndRetryTests
{
    public static void RunAll(Action<string, Action> test)
    {
        test("セットアップ: 配置済みのほうが新しければ上書きせず中断する", OlderVersionCannotOverwriteNewer);
        test("セットアップ: サービス EXE のファイル版が ServiceVersion と揃っている", ServiceFileVersionMatchesConstant);
        test("セットアップ: サービス停止後にも旧 FW ルールを掃除する", LegacyRulesAreCleanedAgainAfterStop);
        test("セットアップ: 停止後の掃除に失敗したらサービスを再起動して中断する", FailedCleanupAfterStopRestartsService);
        test("セットアップ: FW を確認できない警告がセットアップと削除の戻り値に残る", FirewallWarningIsReturned);
        test("セットアップ: 警告付き成功の終了コードを失敗扱いせず警告文に変換する", WarningExitCodeIsNotFailure);
        test("IPC: 応答前に切断された要求は 1 回だけ送り直して成功する", ClientRetriesOnceAfterDisconnect);
        test("IPC: 切断が続く場合は送り直しを 1 回で打ち切って失敗を伝える", ClientStopsAfterSingleRetry);
        test("AWS 範囲: 同時に更新してもキャッシュの書き込みが衝突しない", ConcurrentAwsRefreshesAllSucceed);
    }

    /// <summary>サービス起動時の更新と画面からの更新が重なったとき、片方が失敗しないこと。</summary>
    private static void ConcurrentAwsRefreshesAllSucceed()
    {
        const int rounds = 30;
        const int parallel = 8;
        var dir = Directory.CreateTempSubdirectory("dsg-aws-test-").FullName;
        try
        {
            using var http = new HttpClient(new StaticAwsHandler());
            for (var round = 0; round < rounds; round++)
            {
                // 失敗が既存キャッシュへの切り替えで隠れないよう、毎回キャッシュのない状態から始める
                var cachePath = Path.Combine(dir, $"aws-{round}.json");
                Task.WhenAll(Enumerable.Range(0, parallel)
                    .Select(_ => Task.Run(() => AwsIpRanges.RefreshAsync(http, cachePath)))).GetAwaiter().GetResult();
                Check(AwsIpRanges.TryLoadCached(cachePath) is not null, "更新後のキャッシュを読み取れない");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class StaticAwsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"createDate":"x","prefixes":[{"ip_prefix":"3.120.0.0/14","region":"eu-central-1","service":"EC2"}]}"""),
            };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"test\"");
            return Task.FromResult(response);
        }
    }

    private static void OlderVersionCannotOverwriteNewer()
    {
        // 版の異なる実ファイルとして、本アプリのサービス（1.x）と Windows の kernel32.dll（10.x）を使う
        var older = typeof(IpcPipeServer).Assembly.Location;
        var newer = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var noVersion = Path.GetTempFileName();
        try
        {
            CheckExitCode(() => ServiceInstaller.EnsureNotDowngrade(older, newer), ServiceExitCodes.DowngradeBlocked);
            CheckExitCode(() => ServiceInstaller.EnsureNotDowngrade(noVersion, older), ServiceExitCodes.DowngradeBlocked);

            // 更新・同じ版での修復・新規配置・壊れた配置の修復は妨げない
            ServiceInstaller.EnsureNotDowngrade(newer, older);
            ServiceInstaller.EnsureNotDowngrade(older, older);
            ServiceInstaller.EnsureNotDowngrade(older, noVersion + ".missing");
            ServiceInstaller.EnsureNotDowngrade(older, noVersion);
        }
        finally
        {
            File.Delete(noVersion);
        }
    }

    private static void ServiceFileVersionMatchesConstant()
    {
        var info = FileVersionInfo.GetVersionInfo(typeof(IpcPipeServer).Assembly.Location);
        var actual = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}-svc{info.FilePrivatePart}";
        Check(actual == IpcConstants.ServiceVersion,
            $"csproj の FileVersion（{actual}）と ServiceVersion（{IpcConstants.ServiceVersion}）が食い違っている");
        var app = typeof(ServiceIpcClient).Assembly.GetName().Version!;
        Check(new Version(app.Major, app.Minor, app.Build) == UpdateClient.CurrentVersion,
            $"画面の版（{app}）と ServiceVersion が食い違っている");
    }

    private static void LegacyRulesAreCleanedAgainAfterStop()
    {
        // 停止処理の途中で旧サービスがルールを作り直す状況を再現する
        var ruleExists = true;
        var (wasRunning, warning) = ServiceInstaller.StopServiceAndCleanLegacyRules(
            stopService: () => { ruleExists = true; return true; },
            restartService: () => throw new InvalidOperationException("成功時に再起動してはいけない"),
            cleanupLegacyFirewall: () => { ruleExists = false; return LegacyFirewallCleanupResult.Ok(1); });

        Check(!ruleExists, "停止中に作り直された旧ルールが残った");
        Check(wasRunning && warning is null, $"戻り値が想定外: {wasRunning}, {warning}");
    }

    private static void FailedCleanupAfterStopRestartsService()
    {
        var stopped = false;
        var restarted = false;
        CheckExitCode(
            () => ServiceInstaller.StopServiceAndCleanLegacyRules(
                () => stopped = true,
                () => restarted = true,
                () => stopped ? LegacyFirewallCleanupResult.DeleteFailed("擬似削除失敗") : LegacyFirewallCleanupResult.Ok(0)),
            ServiceExitCodes.ProtectionCleanupFailed);
        Check(restarted, "停止後の掃除に失敗したのにサービスを再起動しなかった");

        // 停止前に失敗した場合は、サービスに触れない
        stopped = false;
        CheckExitCode(
            () => ServiceInstaller.StopServiceAndCleanLegacyRules(
                () => stopped = true,
                () => { },
                () => LegacyFirewallCleanupResult.DeleteFailed("擬似削除失敗")),
            ServiceExitCodes.ProtectionCleanupFailed);
        Check(!stopped, "停止前の掃除に失敗したのにサービスを停止した");
    }

    private static void FirewallWarningIsReturned()
    {
        static LegacyFirewallCleanupResult Unavailable() => LegacyFirewallCleanupResult.Unavailable("FW サービス停止中");

        var (_, installWarning) = ServiceInstaller.StopServiceAndCleanLegacyRules(() => false, () => { }, Unavailable);
        Check(installWarning is not null, "セットアップ時の警告が失われた");

        var dir = Directory.CreateTempSubdirectory("dsg-setup-test-").FullName;
        try
        {
            var hostsPath = Path.Combine(dir, "hosts");
            File.WriteAllText(hostsPath, "127.0.0.1 localhost\r\n");
            var uninstallWarning = ServiceInstaller.DisableProtectionBeforeUninstall(
                new WindowsHostsService(Path.Combine(dir, "backups"), hostsPath),
                Unavailable,
                dir,
                Path.Combine(AppContext.BaseDirectory, "regions.json"));
            Check(uninstallWarning is not null, "削除前の処理の警告が失われた");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void WarningExitCodeIsNotFailure()
    {
        Check(ServiceIpcClient.InterpretAdminExitCode(ServiceExitCodes.Success) is null, "成功に警告が付いた");
        var warning = ServiceIpcClient.InterpretAdminExitCode(ServiceExitCodes.SucceededWithFirewallWarning);
        Check(warning?.Contains("ファイアウォール") == true, $"警告文が不適切: {warning}");
        foreach (var code in new[] { ServiceExitCodes.GeneralError, ServiceExitCodes.DowngradeBlocked, -1 })
        {
            var failed = false;
            try { ServiceIpcClient.InterpretAdminExitCode(code); }
            catch (InvalidOperationException ex) { failed = ex.Message.Contains(code.ToString()); }
            Check(failed, $"終了コード {code} が失敗として伝わらなかった");
        }
    }

    private static void ClientRetriesOnceAfterDisconnect()
    {
        var (error, connections) = SendToDroppingServer(dropCount: 1);
        Check(error is null, $"送り直しで成功しなかった: {error}");
        Check(connections == 2, $"接続回数が想定外: {connections}");
    }

    private static void ClientStopsAfterSingleRetry()
    {
        var (error, connections) = SendToDroppingServer(dropCount: 5);
        Check(error is IOException, $"切断が続いたときに IOException にならなかった: {error}");
        Check(connections == 2, $"送り直しが 1 回で止まらなかった（接続回数: {connections}）");
    }

    /// <summary>最初の dropCount 件を応答せずに切断するパイプへ要求を送り、結果と接続回数を返す。</summary>
    private static (Exception? Error, int Connections) SendToDroppingServer(int dropCount)
    {
        var pipeName = $"DbDServerGuard_DropTest_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var connections = 0;
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                await using var pipe = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(cts.Token);
                if (Interlocked.Increment(ref connections) <= dropCount)
                {
                    continue;
                }
                _ = await IpcFraming.ReadMessageAsync<IpcRequest>(pipe, cancellationToken: cts.Token);
                await IpcFraming.WriteMessageAsync(pipe, new IpcResponse { Ok = true }, cancellationToken: cts.Token);
                pipe.WaitForPipeDrain();
            }
        });

        Exception? error = null;
        try
        {
            var client = new ServiceIpcClient(pipeName, verifyServiceProcess: false);
            var response = client.GetStatusAsync().GetAwaiter().GetResult();
            Check(response.Ok, "応答が Ok ではなかった");
        }
        catch (Exception ex)
        {
            error = ex;
        }

        // 余分な送り直しがあれば数えられるよう、少し待ってから止める
        Thread.Sleep(300);
        cts.Cancel();
        try { serverTask.Wait(2000); }
        catch (AggregateException) { /* 停止によるキャンセル */ }
        return (error, Volatile.Read(ref connections));
    }

    private static void CheckExitCode(Action action, int expected)
    {
        try
        {
            action();
        }
        catch (ServiceAdminException ex)
        {
            Check(ex.ExitCode == expected, $"想定外の終了コード: {ex.ExitCode}");
            return;
        }
        throw new InvalidOperationException($"終了コード {expected} で中断しなかった");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
