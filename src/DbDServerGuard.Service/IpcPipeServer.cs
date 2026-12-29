using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using DbDServerGuard.Core;
using Microsoft.Win32.SafeHandles;

namespace DbDServerGuard.Service;

/// <summary>
/// LocalSystem サービス側で待ち受ける名前付きパイプ IPC サーバー。
/// - ACL: SYSTEM / Administrators フルコントロール、INTERACTIVE（ローカル対話ユーザー）ReadWrite | Synchronize のみ（CreateNewInstance なし）
/// - 初回作成時は PipeOptions.FirstPipeInstance を指定し、一時的な同名パイプ占有があった場合も
///   FirstPipeInstance を維持したまま再試行して相手解放後に自動復帰する
/// - 接続制限を「要求受信待ち（無言接続）」と「処理中の要求」に分離し、
///   無言接続は 1 PID 2 本で即時切断しつつ、正規 UI の並行要求（最大 8 本）および
///   解除操作（DisableAll は上限免除）を阻害しない
/// </summary>
public sealed class IpcPipeServer
{
    private const int MaxServerInstances = 16;
    private const int InitialReadTimeoutMs = 2_000;
    private const int FirstInstanceRetryDelayMs = 250;
    public const int DefaultMaxConnectionsPerPid = 2;
    public const int DefaultMaxActiveRequestsPerPid = 8;

    private readonly string _pipeName;
    private readonly IpcCommandHandler _handler;
    private readonly bool _currentUserOnlyForTests;
    private readonly int _maxReadingConnectionsPerPid;
    private readonly int _maxActiveRequestsPerPid;
    private readonly object _pidGate = new();
    private readonly Dictionary<uint, int> _readingConnectionsByPid = new();
    private readonly Dictionary<uint, int> _activeRequestsByPid = new();

    public IpcPipeServer(
        IpcCommandHandler handler,
        string pipeName = IpcConstants.PipeName,
        bool currentUserOnlyForTests = false,
        int maxConnectionsPerPid = DefaultMaxConnectionsPerPid,
        int maxActiveRequestsPerPid = DefaultMaxActiveRequestsPerPid)
    {
        _handler = handler;
        _pipeName = pipeName;
        _currentUserOnlyForTests = currentUserOnlyForTests;
        _maxReadingConnectionsPerPid = Math.Max(1, maxConnectionsPerPid);
        _maxActiveRequestsPerPid = Math.Max(1, maxActiveRequestsPerPid);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var isFirstInstance = true;
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreatePipeInstance(firstPipeInstance: isFirstInstance);
                isFirstInstance = false;
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                var connectedPipe = server;
                server = null; // 接続ハンドラまたは即時破棄へ所有権移譲

                uint clientPid = 0;
                var hasPid = GetNamedPipeClientProcessId(connectedPipe.SafePipeHandle, out clientPid) && clientPid != 0;
                if (hasPid && !TryAcquirePidSlot(clientPid))
                {
                    // 要求未送信（無言）のまま張られた接続が上限を超えたら即時切断し、正規クライアント用の枠を守る
                    connectedPipe.Dispose();
                    continue;
                }

                var trackedPid = hasPid ? clientPid : 0u;
                _ = Task.Run(() => HandleClientAsync(connectedPipe, trackedPid, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                server?.Dispose();
                break;
            }
            catch (UnauthorizedAccessException) when (isFirstInstance)
            {
                // 同名パイプが一時的に先取りされている場合は FirstPipeInstance を保ったまま待機・再試行し、
                // 相手が解放した瞬間に正規サーバーとして自動復帰する。
                server?.Dispose();
                try
                {
                    await Task.Delay(FirstInstanceRetryDelayMs, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch
            {
                server?.Dispose();
                try
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>要求受信待ち（無言接続）枠を PID 単位で確保する。</summary>
    internal bool TryAcquirePidSlot(uint pid) =>
        TryAcquireSlot(_readingConnectionsByPid, pid, _maxReadingConnectionsPerPid);

    /// <summary>要求受信待ち（無言接続）枠を解放する。</summary>
    internal void ReleasePidSlot(uint pid) =>
        ReleaseSlot(_readingConnectionsByPid, pid);

    private bool TryAcquireActiveRequestSlot(uint pid) =>
        TryAcquireSlot(_activeRequestsByPid, pid, _maxActiveRequestsPerPid);

    private void ReleaseActiveRequestSlot(uint pid) =>
        ReleaseSlot(_activeRequestsByPid, pid);

    private bool TryAcquireSlot(Dictionary<uint, int> map, uint pid, int limit)
    {
        lock (_pidGate)
        {
            map.TryGetValue(pid, out var current);
            if (current >= limit)
            {
                return false;
            }
            map[pid] = current + 1;
            return true;
        }
    }

    private void ReleaseSlot(Dictionary<uint, int> map, uint pid)
    {
        if (pid == 0)
        {
            return;
        }
        lock (_pidGate)
        {
            if (map.TryGetValue(pid, out var current))
            {
                if (current <= 1)
                {
                    map.Remove(pid);
                }
                else
                {
                    map[pid] = current - 1;
                }
            }
        }
    }

    private static bool IsPriorityUnlockCommand(string? command) =>
        command is IpcCommands.DisableAll;

    private async Task HandleClientAsync(NamedPipeServerStream pipe, uint trackedPid, CancellationToken serviceStopping)
    {
        var readingSlotHeld = trackedPid != 0;
        var activeSlotHeld = false;
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                IpcRequest request;
                try
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
                    readCts.CancelAfter(InitialReadTimeoutMs);

                    request = await IpcFraming.ReadMessageAsync<IpcRequest>(
                        pipe,
                        IpcConstants.MaxMessageBytes,
                        readCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    // 要求フレームを読み終えた時点で無言接続用の枠を即座に空ける
                    if (readingSlotHeld)
                    {
                        ReleasePidSlot(trackedPid);
                        readingSlotHeld = false;
                    }
                }

                using var localization = L.UseScope(request.GetLocalization());
                IpcResponse response;
                var isPriority = IsPriorityUnlockCommand(request.Command);
                if (!isPriority && trackedPid != 0)
                {
                    if (!TryAcquireActiveRequestSlot(trackedPid))
                    {
                        response = IpcResponse.Fail(L.T("同時処理数の上限に達しました。しばらく待ってから再試行してください。"));
                        using var rejectWriteCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
                        rejectWriteCts.CancelAfter(IpcConstants.DefaultTimeoutMs);
                        await IpcFraming.WriteMessageAsync(pipe, response, IpcConstants.MaxMessageBytes, rejectWriteCts.Token).ConfigureAwait(false);
                        return;
                    }
                    activeSlotHeld = true;
                }

                var timeoutMs = request.Command is IpcCommands.Apply or IpcCommands.RefreshAwsRanges or IpcCommands.RunDiagnostics
                    ? IpcConstants.ApplyTimeoutMs
                    : IpcConstants.DefaultTimeoutMs;

                using var handleCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
                handleCts.CancelAfter(timeoutMs);

                response = await _handler.HandleAsync(request, handleCts.Token).ConfigureAwait(false);

                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serviceStopping);
                writeCts.CancelAfter(IpcConstants.DefaultTimeoutMs);

                await IpcFraming.WriteMessageAsync(pipe, response, IpcConstants.MaxMessageBytes, writeCts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 不正フレーム・タイムアウト・切断は静かに閉じて次の要求を待つ
        }
        finally
        {
            if (readingSlotHeld)
            {
                ReleasePidSlot(trackedPid);
            }
            if (activeSlotHeld)
            {
                ReleaseActiveRequestSlot(trackedPid);
            }
        }
    }

    internal NamedPipeServerStream CreatePipeInstance(bool firstPipeInstance)
    {
        var options = PipeOptions.Asynchronous;
        if (firstPipeInstance)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        if (_currentUserOnlyForTests)
        {
            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                MaxServerInstances,
                PipeTransmissionMode.Byte,
                options | PipeOptions.CurrentUserOnly);
        }

        var security = BuildPipeSecurity();
        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            MaxServerInstances,
            PipeTransmissionMode.Byte,
            options,
            inBufferSize: 0,
            outBufferSize: 0,
            security);
    }

    public static PipeSecurity BuildPipeSecurity()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var interactive = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);

        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            interactive,
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));

        return security;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
