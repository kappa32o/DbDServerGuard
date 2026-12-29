using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using DbDServerGuard.Core;
using Microsoft.Win32.SafeHandles;

namespace DbDServerGuard.App.Services;

/// <summary>
/// 通常権限の WPF UI から LocalSystem サービス（DbDServerGuard.Service）へ
/// 名前付きパイプ経由で通信するクライアント、および都度 UAC で実行する管理操作の呼び出し口。
/// 接続直後に GetNamedPipeServerProcessId で接続先 PID が登録済み Windows サービスと一致するかを検証する。
/// </summary>
public sealed class ServiceIpcClient
{
    public const string ServiceExeName = "DbDServerGuard.Service.exe";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const int RetryConnectTimeoutMs = 1_000;
    private const int RetryDelayMinMs = 40;
    private const int RetryDelayMaxMs = 120;

    private readonly string _pipeName;
    private readonly bool _verifyServiceProcess;

    public ServiceIpcClient(string pipeName = IpcConstants.PipeName, bool verifyServiceProcess = true)
    {
        _pipeName = pipeName;
        _verifyServiceProcess = verifyServiceProcess;
    }

    public static string ProgramFilesDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "DbDServerGuard");

    public static string InstalledUiExecutable { get; } = Path.Combine(ProgramFilesDirectory, "DbDServerGuard.exe");
    public static string InstalledServiceExecutable { get; } = Path.Combine(ProgramFilesDirectory, ServiceExeName);
    public static string InstalledRegionsPath { get; } = Path.Combine(ProgramFilesDirectory, "regions.json");

    public Task<IpcResponse> GetStatusAsync(CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommands.GetStatus },
            IpcConstants.DefaultTimeoutMs,
            cancellationToken);

    public Task<IpcResponse> ApplyAsync(
        IEnumerable<string> allowedRegions,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest
            {
                Command = IpcCommands.Apply,
                AllowedRegions = allowedRegions.ToList(),
            },
            IpcConstants.ApplyTimeoutMs,
            cancellationToken);

    public Task<IpcResponse> DisableAllAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new IpcRequest { Command = IpcCommands.DisableAll }, IpcConstants.DefaultTimeoutMs, cancellationToken);

    public Task<IpcResponse> ReadTrafficTotalsAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new IpcRequest { Command = IpcCommands.ReadTrafficTotals }, IpcConstants.DefaultTimeoutMs, cancellationToken);

    public Task<IpcResponse> RunDiagnosticsAsync(CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommands.RunDiagnostics },
            IpcConstants.ApplyTimeoutMs,
            cancellationToken);

    public Task<IpcResponse> RefreshAwsRangesAsync(CancellationToken cancellationToken = default) =>
        SendAsync(new IpcRequest { Command = IpcCommands.RefreshAwsRanges }, IpcConstants.ApplyTimeoutMs, cancellationToken);

    public Task<IpcResponse> LookupAwsIpsAsync(IEnumerable<string> ips, CancellationToken cancellationToken = default) =>
        SendAsync(
            new IpcRequest { Command = IpcCommands.LookupAwsIps, IpAddresses = ips.ToList() },
            IpcConstants.DefaultTimeoutMs,
            cancellationToken);

    /// <summary>
    /// 要求を送って応答を受け取る。
    /// サービスの接続枠（1 プロセス 2 本）に同時要求が重なると応答前に切断されるため、その場合だけ 1 回送り直す。
    /// どのコマンドも繰り返して同じ結果になるので、処理後の切断で送り直しても害はない。
    /// </summary>
    public async Task<IpcResponse> SendAsync(
        IpcRequest request,
        int timeoutMs = IpcConstants.DefaultTimeoutMs,
        CancellationToken cancellationToken = default)
    {
        request.Language = L.Current.Language.Code;
        request.PrimaryRegion = L.Regions.Primary;
        request.BackupRegion = L.Regions.Backup;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);

        try
        {
            return await SendOnceAsync(request, timeoutMs, cts).ConfigureAwait(false);
        }
        catch (IOException) when (!cts.IsCancellationRequested)
        {
            // 同時に切断された要求どうしが再び重ならないよう、待ち時間をばらつかせる
            await Task.Delay(Random.Shared.Next(RetryDelayMinMs, RetryDelayMaxMs), cts.Token).ConfigureAwait(false);
            return await SendOnceAsync(request, Math.Min(timeoutMs, RetryConnectTimeoutMs), cts).ConfigureAwait(false);
        }
    }

    private async Task<IpcResponse> SendOnceAsync(IpcRequest request, int connectTimeoutMs, CancellationTokenSource cts)
    {
        await using var client = new NamedPipeClientStream(
            serverName: ".",
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            options: PipeOptions.Asynchronous);

        await client.ConnectAsync(connectTimeoutMs, cts.Token).ConfigureAwait(false);

        if (_verifyServiceProcess)
        {
            VerifyServerIsRegisteredService(client.SafePipeHandle);
        }

        await IpcFraming.WriteMessageAsync(client, request, IpcConstants.MaxMessageBytes, cts.Token).ConfigureAwait(false);
        return await IpcFraming.ReadMessageAsync<IpcResponse>(client, IpcConstants.MaxMessageBytes, cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// 接続先パイプのサーバー PID が Windows SCM に登録された正規の DbDServerGuardService の PID と一致するか検証する。
    /// 同名パイプを別プロセスが事前占有して偽サービスになりすます攻撃を防ぐ。
    /// </summary>
    public static void VerifyServerIsRegisteredService(SafePipeHandle pipeHandle)
    {
        if (!GetNamedPipeServerProcessId(pipeHandle, out var serverPid) || serverPid == 0)
        {
            throw new UnauthorizedAccessException(L.T("接続先パイプのサーバープロセス ID を確認できませんでした。"));
        }

        var expectedPid = TryGetRegisteredServiceProcessId(IpcConstants.ServiceName);
        if (expectedPid is null || expectedPid.Value == 0 || serverPid != expectedPid.Value)
        {
            throw new UnauthorizedAccessException(
                L.F("接続先の名前付きパイプ（PID={0}）が正規の {1} プロセスと一致しません。", serverPid, IpcConstants.ServiceName));
        }
    }

    public static uint? TryGetRegisteredServiceProcessId(string serviceName)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var service = OpenServiceW(scm, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var size = Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, (uint)size, out _))
                    {
                        return null;
                    }
                    var status = Marshal.PtrToStructure<SERVICE_STATUS_PROCESS>(buffer);
                    return status.dwProcessId;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                _ = CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// セットアップ前に配布元フォルダへ必須 3 ファイルが揃っているかを検査する（UAC 前に早期通知）。
    /// 不足があれば案内文を返し、問題なければ null を返す。
    /// </summary>
    public static string? ValidateInstallSource(string sourceDirectory)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        var required = new[] { "DbDServerGuard.exe", ServiceExeName, "regions.json" };
        var missing = required
            .Where(name => !File.Exists(Path.Combine(source, name)))
            .ToList();
        if (missing.Count == 0)
        {
            return null;
        }
        return L.F("このフォルダに配置用ファイル（{0}）が不足しているためセットアップできません。\n配布用フォルダ（dist\\win-x64 など一式が入ったフォルダ）の DbDServerGuard.exe から起動してください。", string.Join(", ", missing));
    }

    /// <summary>
    /// 都度 UAC: Program Files へ配置して LocalSystem Windows サービスを登録・起動する。
    /// 成功したが利用者に伝えるべき警告がある場合は、その文言を返す（アンインストールと hosts 初期化も同じ）。
    /// </summary>
    public static Task<string?> RunElevatedInstallAsync(string? sourceDirectory = null)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory ?? AppContext.BaseDirectory));
        if (ValidateInstallSource(source) is string problem)
        {
            throw new InvalidOperationException(problem);
        }
        var svcExe = ResolveServiceExecutable(preferLocal: true);
        return RunElevatedServiceCommandAsync(svcExe, $"--install --source \"{source}\"");
    }

    /// <summary>
    /// 都度 UAC: ダウンロード済みの更新を検証して入れ替える。
    /// 利用者が書き換えられる場所の EXE を昇格させないよう、必ず Program Files に配置済みの EXE に検証させる。
    /// </summary>
    public static Task<string?> RunElevatedUpdateAsync(string packageDirectory) =>
        RunElevatedServiceCommandAsync(InstalledServiceExecutable, $"--install-update \"{Path.GetFullPath(packageDirectory)}\"");

    /// <summary>都度 UAC: 保護解除と Windows サービスの停止・削除を行う。</summary>
    public static Task<string?> RunElevatedUninstallAsync()
    {
        var svcExe = ResolveServiceExecutable(preferLocal: false);
        return RunElevatedServiceCommandAsync(svcExe, "--uninstall");
    }

    /// <summary>都度 UAC: hosts ファイルを Windows 初期状態へリセットする。</summary>
    public static Task<string?> RunElevatedResetHostsAsync()
    {
        var svcExe = ResolveServiceExecutable(preferLocal: false);
        return RunElevatedServiceCommandAsync(svcExe, "--reset-hosts");
    }

    /// <summary>都度 UAC: 検証済み JSON 一時ファイルを Program Files の regions.json へ保存する。</summary>
    public static Task RunElevatedSaveRegionsAsync(string tempJsonPath)
    {
        var svcExe = ResolveServiceExecutable(preferLocal: false);
        return RunElevatedServiceCommandAsync(svcExe, $"--save-regions \"{Path.GetFullPath(tempJsonPath)}\"");
    }

    /// <summary>
    /// 管理者として実行してよいサービス EXE の候補。アプリの隣と Program Files だけに限る。
    /// 親フォルダへさかのぼると、一般ユーザーが作れる C:\ 直下の EXE を実行しうるため。
    /// </summary>
    public static IReadOnlyList<string> GetServiceExecutableCandidates(bool preferLocal)
    {
        var besideExe = Path.Combine(AppContext.BaseDirectory, ServiceExeName);
        return preferLocal
            ? new[] { besideExe, InstalledServiceExecutable }
            : new[] { InstalledServiceExecutable, besideExe };
    }

    public static string ResolveServiceExecutable(bool preferLocal)
    {
        foreach (var path in GetServiceExecutableCandidates(preferLocal))
        {
            if (LocalPathValidator.IsSafeLocalPath(path, requireExeExtension: true) && File.Exists(path))
            {
                return Path.GetFullPath(path);
            }
        }

        throw new FileNotFoundException(
            L.F("サービス実行ファイル（{0}）が見つかりません。配布フォルダに同梱されているか確認してください。", ServiceExeName));
    }

    /// <summary>管理操作の終了コードを解釈する。成功なら null、警告付き成功なら警告文を返し、失敗なら例外を投げる。</summary>
    public static string? InterpretAdminExitCode(int exitCode) => exitCode switch
    {
        ServiceExitCodes.Success => null,
        ServiceExitCodes.SucceededWithFirewallWarning => ServiceExitCodes.Describe(exitCode),
        _ => throw new InvalidOperationException(ServiceExitCodes.Describe(exitCode)),
    };

    private static async Task<string?> RunElevatedServiceCommandAsync(string serviceExePath, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = serviceExePath,
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(serviceExePath) ?? AppContext.BaseDirectory,
        };

        try
        {
            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException(L.T("管理操作プロセスを起動できませんでした。"));
            await proc.WaitForExitAsync().ConfigureAwait(false);
            return InterpretAdminExitCode(proc.ExitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED（UAC キャンセル）
        {
            throw new OperationCanceledException(L.T("管理者権限の承認がキャンセルされました。"), ex);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool QueryServiceStatusEx(
        IntPtr service,
        int infoLevel,
        IntPtr buffer,
        uint bufSize,
        out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseServiceHandle(IntPtr scObject);
}
