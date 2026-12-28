using System.Runtime.InteropServices;

namespace DbDServerGuard.Service;

/// <summary>
/// 外部 NuGet に依存せず、advapi32.dll の SCM API（3 関数）のみで Windows サービスとして動作させるホスト。
/// </summary>
public sealed class WindowsServiceHost
{
    private const uint ServiceWin32OwnProcess = 0x00000010;

    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;

    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceAcceptPowerEvent = 0x00000040;

    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlInterrogate = 0x00000004;
    private const uint ServiceControlShutdown = 0x00000005;
    private const uint ServiceControlPowerEvent = 0x0000000D;

    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;

    private readonly string _serviceName;
    private readonly Func<CancellationToken, Task> _runAsync;
    private readonly Action? _onPowerResume;
    private readonly ServiceMainCallback _serviceMainCallback;
    private readonly ServiceControlHandlerEx _controlHandlerCallback;
    private readonly CancellationTokenSource _stopCts = new();
    private IntPtr _statusHandle;
    private uint _checkPoint;

    public WindowsServiceHost(string serviceName, Func<CancellationToken, Task> runAsync, Action? onPowerResume = null)
    {
        _serviceName = serviceName;
        _runAsync = runAsync;
        _onPowerResume = onPowerResume;
        // ネイティブコールバック中に GC 回収されないようフィールドに固定保持する
        _serviceMainCallback = ServiceMain;
        _controlHandlerCallback = ControlHandler;
    }

    public int Run()
    {
        var namePtr = Marshal.StringToHGlobalUni(_serviceName);
        try
        {
            var table = new SERVICE_TABLE_ENTRYW[]
            {
                new()
                {
                    lpServiceName = namePtr,
                    lpServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMainCallback),
                },
                new()
                {
                    lpServiceName = IntPtr.Zero,
                    lpServiceProc = IntPtr.Zero,
                },
            };

            if (!StartServiceCtrlDispatcherW(table))
            {
                return Marshal.GetLastWin32Error();
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private void ServiceMain(uint argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerExW(_serviceName, _controlHandlerCallback, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        ReportStatus(ServiceStartPending, win32ExitCode: 0, waitHintMs: 5000);
        uint exitCode = 0;

        try
        {
            var task = _runAsync(_stopCts.Token);
            ReportStatus(ServiceRunning, win32ExitCode: 0, waitHintMs: 0);
            task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch
        {
            exitCode = 1;
        }
        finally
        {
            ReportStatus(ServiceStopped, win32ExitCode: exitCode, waitHintMs: 0);
        }
    }

    private uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                ReportStatus(ServiceStopPending, win32ExitCode: 0, waitHintMs: 5000);
                try { _stopCts.Cancel(); } catch { }
                return 0;

            case ServiceControlInterrogate:
                return 0;

            case ServiceControlPowerEvent:
                if (eventType is PbtApmResumeSuspend or PbtApmResumeAutomatic)
                {
                    try { _onPowerResume?.Invoke(); } catch { }
                }
                return 0;

            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private void ReportStatus(uint currentState, uint win32ExitCode, uint waitHintMs)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var status = new SERVICE_STATUS
        {
            dwServiceType = ServiceWin32OwnProcess,
            dwCurrentState = currentState,
            dwControlsAccepted = currentState == ServiceRunning
                ? (ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptPowerEvent)
                : 0,
            dwWin32ExitCode = win32ExitCode,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = currentState is ServiceRunning or ServiceStopped ? 0 : ++_checkPoint,
            dwWaitHint = waitHintMs,
        };

        _ = SetServiceStatus(_statusHandle, ref status);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ServiceMainCallback(uint argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ServiceControlHandlerEx(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_TABLE_ENTRYW
    {
        public IntPtr lpServiceName;
        public IntPtr lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool StartServiceCtrlDispatcherW([In] SERVICE_TABLE_ENTRYW[] serviceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(
        string serviceName,
        ServiceControlHandlerEx handlerProc,
        IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref SERVICE_STATUS status);
}
