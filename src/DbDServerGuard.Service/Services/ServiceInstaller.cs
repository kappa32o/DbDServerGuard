using System.Diagnostics;
using System.IO;
using System.Net.Http;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// 管理 CLI 操作（--install / --uninstall / --reset-hosts / --save-regions）の
/// 失敗種別を終了コード付きで呼び出し元へ伝える例外。
/// </summary>
public sealed class ServiceAdminException : Exception
{
    public int ExitCode { get; }

    public ServiceAdminException(int exitCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ExitCode = exitCode;
    }
}

/// <summary>
/// Program Files への安全配置、LocalSystem Windows サービスの登録・更新・削除、
/// 旧タスクスケジューラ（HighestAvailable）の自動クリーンアップ、
/// および都度 UAC で呼ばれる高権限操作（hosts 初期化・regions.json 保存）を担当する。
/// </summary>
public static class ServiceInstaller
{
    public const string UiExeName = "DbDServerGuard.exe";
    public const string ServiceExeName = "DbDServerGuard.Service.exe";
    public const string RegionsFileName = "regions.json";

    /// <summary>
    /// Program Files へコピーを許可する公式ファイル名の厳密なホワイトリスト。
    /// </summary>
    private static readonly HashSet<string> AllowedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        UiExeName,
        ServiceExeName,
        RegionsFileName,
        "DbDServerGuard.dll",
        "DbDServerGuard.Service.dll",
        "DbDServerGuard.Core.dll",
        "DbDServerGuard.deps.json",
        "DbDServerGuard.runtimeconfig.json",
        "DbDServerGuard.Service.deps.json",
        "DbDServerGuard.Service.runtimeconfig.json",
        "D3DCompiler_47_cor3.dll",
        "PenImc_cor3.dll",
        "PresentationNative_cor3.dll",
        "vcruntime140_cor3.dll",
        "wpfgfx_cor3.dll",
    };

    public static string TargetDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "DbDServerGuard");

    public static string TargetUiExecutable { get; } = Path.Combine(TargetDirectory, UiExeName);
    public static string TargetServiceExecutable { get; } = Path.Combine(TargetDirectory, ServiceExeName);
    public static string TargetRegionsPath { get; } = Path.Combine(TargetDirectory, RegionsFileName);

    public static bool IsAppFile(string path) => AllowedFileNames.Contains(Path.GetFileName(path));

    /// <summary>
    /// 配布元フォルダから Program Files へ配置し、ACL を強化したうえで
    /// LocalSystem Windows サービスを登録・起動する。
    /// 成功したが旧 FW ルールの有無を確認できなかった場合は警告文字列を返す。
    /// </summary>
    public static string? Install(string? sourceDirectory = null)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory ?? AppContext.BaseDirectory));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(TargetDirectory));

        var ancestorWeakness = ProtectedLocationChecker.FindTargetAncestorsWeakness(target);
        if (ancestorWeakness is not null)
        {
            throw new ServiceAdminException(
                ServiceExitCodes.UnsafeLocation,
                $"配置先の状態が安全ではないため中止しました。\n{ancestorWeakness}");
        }

        // 配置前に regions.json の妥当性を検証する
        var sourceRegions = Path.Combine(source, RegionsFileName);
        if (File.Exists(sourceRegions))
        {
            try
            {
                _ = RegionCatalog.LoadFromFile(sourceRegions);
            }
            catch (Exception ex)
            {
                throw new ServiceAdminException(
                    ServiceExitCodes.InvalidRegionsJson,
                    $"regions.json の検証に失敗しました: {ex.Message}",
                    ex);
            }
        }

        // 何かを変更する前に、配置済みの新しい版を古い版で上書きしようとしていないか確認する
        EnsureNotDowngrade(Path.Combine(source, ServiceExeName), TargetServiceExecutable);

        // 旧ルールの掃除と既存サービスの停止（途中で失敗したら再起動して復帰を試みる）
        var (wasRunning, warning) = StopServiceAndCleanLegacyRules(StopServiceIfRunning, StartServiceAndWait);
        AppFileSwap? swap = null;
        try
        {
            if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    swap = ReplaceAppFiles(source, target);
                }
                catch (FileNotFoundException ex)
                {
                    throw new ServiceAdminException(ServiceExitCodes.MissingRequiredFiles, ex.Message, ex);
                }
            }

            ProtectedDataDirectory.HardenDirectoryAcl(target, allowUsersRead: true);

            var svcWeakness = ProtectedLocationChecker.FindWeakness(TargetServiceExecutable);
            if (svcWeakness is not null)
            {
                throw new ServiceAdminException(
                    ServiceExitCodes.UnsafeLocation,
                    $"サービス実行ファイルの安全性検査に失敗しました。\n{svcWeakness}");
            }

            var uiWeakness = ProtectedLocationChecker.FindWeakness(TargetUiExecutable);
            if (uiWeakness is not null)
            {
                throw new ServiceAdminException(
                    ServiceExitCodes.UnsafeLocation,
                    $"UI 実行ファイルの安全性検査に失敗しました。\n{uiWeakness}");
            }

            // LocalSystem 用データ領域を初期化・ACL 強化し、旧 v1.0.0 の last-apply.json が残っていれば削除する
            var dataDir = ProtectedDataDirectory.EnsureProtectedDirectory();
            RemoveLegacyLastApplyFile(dataDir);

            // 旧バージョンのタスクスケジューラ自動起動（HighestAvailable）が残っていれば削除する
            RemoveLegacyScheduledTask();

            // Windows サービスの登録（または設定更新）と起動
            RegisterOrUpdateWindowsService();
            StartServiceAndWait();
            swap?.Commit();
            return warning;
        }
        catch
        {
            RestorePreviousVersion(swap);
            if (wasRunning)
            {
                TryRestartService(StartServiceAndWait);
            }
            throw;
        }
    }

    /// <summary>入れ替えたあとで失敗したとき、前の版のファイルへ戻す。元の失敗理由を上書きしないよう、戻せない場合は記録だけ残す。</summary>
    private static void RestorePreviousVersion(AppFileSwap? swap)
    {
        if (swap is not { ReplacedExisting: true })
        {
            return;
        }
        try
        {
            StopServiceIfRunning();
        }
        catch (Exception ex)
        {
            // 動いたままでもファイルの名前は変えられるため、止められなくても戻す
            Console.Error.WriteLine($"前の版へ戻す前に、サービスの停止を確認できませんでした: {ex.Message}");
        }
        try
        {
            swap.Rollback();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"前の版へ戻せませんでした: {ex.Message}");
        }
    }

    /// <summary>
    /// 配置済みのサービスのほうが新しければ、上書きせずに中断する。
    /// 未配置、または配置済みファイルの版を読み取れない場合は、修復できるよう続行を許可する。
    /// </summary>
    internal static void EnsureNotDowngrade(string sourceServiceExe, string installedServiceExe)
    {
        // ソース側の不足は、後続の必須ファイル検査で具体的な理由とともに報告する
        if (!File.Exists(sourceServiceExe) || ReadFileVersion(installedServiceExe) is not { } installed)
        {
            return;
        }

        var source = ReadFileVersion(sourceServiceExe);
        if (source is null || source < installed)
        {
            throw new ServiceAdminException(
                ServiceExitCodes.DowngradeBlocked,
                $"インストール済みの版（{installed}）より古い版（{source?.ToString() ?? "不明"}）では上書きできません。");
        }
    }

    private static Version? ReadFileVersion(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        var info = FileVersionInfo.GetVersionInfo(path);
        return string.IsNullOrWhiteSpace(info.FileVersion)
            ? null
            : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    /// <summary>
    /// 旧バージョン（v1.0.0）由来の FW ルールを、サービス停止の前後で 2 回掃除する。
    /// - 停止前: 削除できないと分かれば、サービスもファイルも変えずに中断する。
    /// - 停止後: 停止するまでの間に旧サービスが作り直したルールを取り除く。失敗したらサービスを元に戻す。
    /// </summary>
    internal static (bool WasRunning, string? Warning) StopServiceAndCleanLegacyRules(
        Func<bool> stopService,
        Action restartService,
        Func<LegacyFirewallCleanupResult>? cleanupLegacyFirewall = null)
    {
        CleanupLegacyArtifactsOnInstall(dataDir: null, cleanupLegacyFirewall);
        var wasRunning = stopService();
        try
        {
            return (wasRunning, CleanupLegacyArtifactsOnInstall(dataDir: null, cleanupLegacyFirewall));
        }
        catch
        {
            if (wasRunning)
            {
                TryRestartService(restartService);
            }
            throw;
        }
    }

    /// <summary>元の失敗理由を上書きしないよう、再起動の失敗は例外にせず記録だけ残す。</summary>
    private static void TryRestartService(Action restartService)
    {
        try
        {
            restartService();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"サービスの再起動にも失敗しました: {ex.Message}");
        }
    }

    /// <summary>
    /// 保護（hosts 制限および旧バージョン由来の FW ルール）を解除したうえで Windows サービスと旧タスクスケジューラを削除する。
    /// 解除に失敗した場合は制限が残ったままにしないようサービスを残して中断する。
    /// 成功したが旧 FW ルールの有無を確認できなかった場合は警告文字列を返す。
    /// </summary>
    public static string? Uninstall()
    {
        var wasRunning = StopServiceIfRunning();
        string? warning;
        try
        {
            warning = DisableProtectionBeforeUninstall();
        }
        catch (Exception ex)
        {
            if (wasRunning)
            {
                TryRestartService(StartServiceAndWait);
            }
            throw new ServiceAdminException(
                ServiceExitCodes.ProtectionCleanupFailed,
                $"hosts の制限解除に失敗したため、アンインストールを中断しました（サービスは残しています）: {ex.Message}",
                ex);
        }

        RemoveLegacyScheduledTask();

        var (exitCode, stdout, stderr) = RunSystemExe("sc.exe", $"delete \"{IpcConstants.ServiceName}\"");
        if (exitCode != 0 && exitCode != 1060) // 1060 = ERROR_SERVICE_DOES_NOT_EXIST
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new ServiceAdminException(
                ServiceExitCodes.ServiceControlFailed,
                $"サービスの削除に失敗しました（code={exitCode}）: {detail.Trim()}");
        }
        return warning;
    }

    /// <summary>
    /// インストール／更新時に旧バージョン（v1.0.0）の FW ルールと last-apply.json を掃除する。
    /// - FW サービス停止等で一覧を確認できない場合: 処理を止めず警告文字列を返す。
    /// - 旧ルールを発見したのに削除できなかった場合: 気づけない遮断を残さないよう例外を上げる。
    /// </summary>
    internal static string? CleanupLegacyArtifactsOnInstall(
        string? dataDir = null,
        Func<LegacyFirewallCleanupResult>? cleanupLegacyFirewall = null)
    {
        var cleanup = cleanupLegacyFirewall ?? LegacyFirewallCleanup.RemoveLegacyRules;
        var result = cleanup();
        if (result.Status == LegacyFirewallCleanupStatus.DeleteFailed)
        {
            throw new ServiceAdminException(
                ServiceExitCodes.ProtectionCleanupFailed,
                $"旧バージョン由来の FW ルールの削除に失敗したためセットアップを中断しました: {result.Message}");
        }

        RemoveLegacyLastApplyFile(dataDir);
        return result.IsWarning ? result.Message : null;
    }

    private static void RemoveLegacyLastApplyFile(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
        {
            return;
        }
        var lastApplyPath = Path.Combine(dataDir, "last-apply.json");
        if (File.Exists(lastApplyPath) && !SafeFileIo.IsReparsePoint(lastApplyPath))
        {
            File.Delete(lastApplyPath);
        }
    }

    internal static string? DisableProtectionBeforeUninstall(
        WindowsHostsService? hostsService = null,
        Func<LegacyFirewallCleanupResult>? cleanupLegacyFirewall = null,
        string? dataDir = null,
        string? regionsPath = null)
    {
        var resolvedDataDir = dataDir ?? ProtectedDataDirectory.EnsureProtectedDirectory();
        var hosts = hostsService ?? new WindowsHostsService(Path.Combine(resolvedDataDir, "hosts-backups"));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var engine = new ProtectionEngine(hosts, http, Path.Combine(resolvedDataDir, "aws-ip-ranges.json"), cleanupLegacyFirewall);
        var (catalog, _) = RegionCatalog.LoadOrBuiltIn(regionsPath ?? TargetRegionsPath);
        var warning = engine.DisableAll(catalog);
        RemoveLegacyLastApplyFile(resolvedDataDir);
        return warning;
    }

    /// <summary>
    /// 都度 UAC で呼ばれる破壊的操作: hosts ファイルを Windows 初期状態にリセットする。
    /// 成功したが旧 FW ルールの有無を確認できなかった場合は警告文字列を返す。
    /// </summary>
    public static string? ResetHosts()
    {
        try
        {
            var dataDir = ProtectedDataDirectory.EnsureProtectedDirectory();
            var hostsService = new WindowsHostsService(Path.Combine(dataDir, "hosts-backups"));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var engine = new ProtectionEngine(hostsService, http, Path.Combine(dataDir, "aws-ip-ranges.json"));
            var warning = engine.ResetHostsToDefault();
            RemoveLegacyLastApplyFile(dataDir);
            return warning;
        }
        catch (Exception ex) when (ex is not ServiceAdminException)
        {
            throw new ServiceAdminException(ServiceExitCodes.HostsResetFailed, ex.Message, ex);
        }
    }

    /// <summary>都度 UAC で呼ばれる操作: 検証済みの regions.json を Program Files へ保存する。</summary>
    public static void SaveRegions(string sourceJsonPath, string? destinationPath = null)
    {
        if (!LocalPathValidator.IsSafeLocalPath(sourceJsonPath))
        {
            throw new ServiceAdminException(ServiceExitCodes.InvalidArguments, "保存元ファイルパスが不正です。");
        }

        string json;
        try
        {
            json = SafeFileIo.ReadAllTextBounded(sourceJsonPath, 512 * 1024);
            _ = RegionCatalog.Parse(json);
        }
        catch (Exception ex)
        {
            throw new ServiceAdminException(ServiceExitCodes.InvalidRegionsJson, ex.Message, ex);
        }

        var dest = Path.GetFullPath(destinationPath ?? TargetRegionsPath);
        SafeFileIo.WriteAllTextAtomic(dest, json);
    }

    /// <summary>
    /// 配布元から公式ファイル名のホワイトリストに一致するファイルだけをコピーする。
    /// </summary>
    public static void CopyAppFiles(string sourceDirectory, string targetDirectory) =>
        ReplaceAppFiles(sourceDirectory, targetDirectory).Commit();

    /// <summary>コピーしたうえで、前の版へ戻せる状態を返す。途中で失敗した場合は、戻してから例外にする。</summary>
    internal static AppFileSwap ReplaceAppFiles(string sourceDirectory, string targetDirectory)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"配置先から起動しているため、上書きできません: {target}");
        }

        SafeFileIo.EnsureNoReparsePoint(source, checkParent: false);
        SafeFileIo.EnsureNoReparsePoint(target);

        var files = Directory.EnumerateFiles(source).Where(IsAppFile).ToList();
        foreach (var required in new[] { UiExeName, ServiceExeName, RegionsFileName })
        {
            if (!files.Any(path => string.Equals(Path.GetFileName(path), required, StringComparison.OrdinalIgnoreCase)))
            {
                throw new FileNotFoundException($"配置に必要なファイルがありません: {required}");
            }
        }

        foreach (var path in files)
        {
            SafeFileIo.EnsureNoReparsePoint(path, checkParent: false);
        }

        Directory.CreateDirectory(target);
        SafeFileIo.EnsureNoReparsePoint(target, checkParent: false);

        AppFileSwap.DeleteLeftovers(target);
        var swap = new AppFileSwap();
        try
        {
            foreach (var path in files)
            {
                var dest = Path.Combine(target, Path.GetFileName(path));
                SafeFileIo.EnsureNoReparsePoint(dest, checkParent: false);
                swap.Replace(path, dest);
            }
            return swap;
        }
        catch
        {
            swap.Rollback();
            throw;
        }
    }

    private static void RegisterOrUpdateWindowsService()
    {
        var binPathValue = $"\\\"{TargetServiceExecutable}\\\" --service";
        var (queryCode, _, _) = RunSystemExe("sc.exe", $"query \"{IpcConstants.ServiceName}\"");
        if (queryCode == 0)
        {
            var (cfgCode, cfgOut, cfgErr) = RunSystemExe(
                "sc.exe",
                $"config \"{IpcConstants.ServiceName}\" binPath= \"{binPathValue}\" start= auto obj= LocalSystem DisplayName= \"{IpcConstants.ServiceDisplayName}\"");
            if (cfgCode != 0)
            {
                throw new ServiceAdminException(
                    ServiceExitCodes.ServiceControlFailed,
                    $"サービス設定の更新に失敗しました（code={cfgCode}）: {(string.IsNullOrWhiteSpace(cfgErr) ? cfgOut : cfgErr).Trim()}");
            }
        }
        else
        {
            var (createCode, createOut, createErr) = RunSystemExe(
                "sc.exe",
                $"create \"{IpcConstants.ServiceName}\" binPath= \"{binPathValue}\" start= auto obj= LocalSystem DisplayName= \"{IpcConstants.ServiceDisplayName}\"");
            if (createCode != 0)
            {
                throw new ServiceAdminException(
                    ServiceExitCodes.ServiceControlFailed,
                    $"サービスの作成に失敗しました（code={createCode}）: {(string.IsNullOrWhiteSpace(createErr) ? createOut : createErr).Trim()}");
            }
        }

        _ = RunSystemExe(
            "sc.exe",
            $"description \"{IpcConstants.ServiceName}\" \"Dead by Daylight のリージョン制御（hosts）と ETW 通信監視を LocalSystem で安全に実行します。\"");
        _ = RunSystemExe(
            "sc.exe",
            $"failure \"{IpcConstants.ServiceName}\" reset= 86400 actions= restart/5000/restart/10000/restart/30000");
        // 非 0 終了コードでの異常終了時にも SCM 自動再起動を発火させる
        _ = RunSystemExe("sc.exe", $"failureflag \"{IpcConstants.ServiceName}\" 1");
    }

    private static bool StopServiceIfRunning() => StopServiceIfRunning(
        arguments =>
        {
            var (code, stdout, stderr) = RunSystemExe("sc.exe", arguments);
            return (code, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
        },
        () => Thread.Sleep(500));

    /// <summary>
    /// サービスを止め、動いていたかを返す。止まったと確認できなければ、呼び出し元の処理を中断させる。
    /// 動いたまま配置や削除を続けると、解除した hosts が書き直されるおそれがあるため。
    /// </summary>
    internal static bool StopServiceIfRunning(Func<string, (int ExitCode, string Output)> runSc, Action waitForNextPoll)
    {
        const int serviceDoesNotExist = 1060;
        const int maxPolls = 30;
        var query = $"query \"{IpcConstants.ServiceName}\"";

        var (queryCode, queryOutput) = runSc(query);
        if (queryCode == serviceDoesNotExist)
        {
            return false;
        }
        if (queryCode != 0)
        {
            throw new ServiceAdminException(
                ServiceExitCodes.ServiceControlFailed,
                $"サービスの状態を確認できないため中断しました（code={queryCode}）: {queryOutput.Trim()}");
        }
        if (queryOutput.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 停止処理中などで失敗しても、このあと止まることがあるため、結果は状態の確認で判断する
        var (stopCode, stopOutput) = runSc($"stop \"{IpcConstants.ServiceName}\"");
        for (var i = 0; i < maxPolls; i++)
        {
            waitForNextPoll();
            var (code, output) = runSc(query);
            if (code == serviceDoesNotExist ||
                (code == 0 && output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        throw new ServiceAdminException(
            ServiceExitCodes.ServiceControlFailed,
            $"サービスが時間内に停止しなかったため中断しました（code={stopCode}）: {stopOutput.Trim()}");
    }

    private static void StartServiceAndWait()
    {
        var (startCode, startOut, startErr) = RunSystemExe("sc.exe", $"start \"{IpcConstants.ServiceName}\"");
        // 1056 = ERROR_SERVICE_ALREADY_RUNNING
        if (startCode != 0 && startCode != 1056)
        {
            throw new ServiceAdminException(
                ServiceExitCodes.ServiceControlFailed,
                $"サービスの起動に失敗しました（code={startCode}）: {(string.IsNullOrWhiteSpace(startErr) ? startOut : startErr).Trim()}");
        }

        for (var i = 0; i < 20; i++)
        {
            var (code, output, _) = RunSystemExe("sc.exe", $"query \"{IpcConstants.ServiceName}\"");
            if (code == 0 && output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            Thread.Sleep(500);
        }

        throw new ServiceAdminException(
            ServiceExitCodes.ServiceControlFailed,
            "サービスが起動状態（RUNNING）になるまで待機しましたが、時間内に完了しませんでした。");
    }

    private static void RemoveLegacyScheduledTask()
    {
        try
        {
            _ = RunSystemExe("schtasks.exe", $"/Delete /TN \"{StartupTaskXmlBuilder.TaskName}\" /F");
        }
        catch
        {
            // 旧タスクが存在しない場合は無視
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSystemExe(string exeName, string arguments)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, exeName),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        proc.Start();
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        return (proc.ExitCode, stdout, stderr);
    }
}
