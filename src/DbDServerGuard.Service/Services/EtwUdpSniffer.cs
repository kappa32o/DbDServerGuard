using System.Diagnostics;
using System.Runtime.InteropServices;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// Windows カーネル ETW（Microsoft-Windows-Kernel-Network）を advapi32.dll P/Invoke のみで購読し、
/// NIC ハードウェアオフロードの影響を受けずに UDPv4 の送信（Event 42）と受信（Event 43）を
/// カーネル QPC 高精度タイムスタンプ付きで取得する。
/// </summary>
public sealed class EtwUdpSniffer : IDisposable
{
    private const string SessionName = "DbDServerGuard_UdpEtw";

    // Microsoft-Windows-Kernel-Network {7DD42A49-5329-4832-8DFD-43D979153A88}
    private static readonly Guid KernelNetworkProviderGuid = new("7DD42A49-5329-4832-8DFD-43D979153A88");
    private const ulong KeywordIpv4 = 0x10;

    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformational = 4;

    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeRawTimestamp = 0x00001000;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const ulong InvalidTraceHandle = ulong.MaxValue;

    private readonly Action<DetectedGameEndpoint, double, int> _onPacket;
    private readonly EventRecordCallback _recordCallback; // インスタンス寿命中 GC 回収されないよう固定保持
    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidTraceHandle;
    private Thread? _processThread;
    private volatile bool _stopping;

    public bool IsRunning => _processThread is { IsAlive: true } && !_stopping;
    /// <summary>直近のエラー。要求した画面の言語で返せるよう、訳す前の形で持つ。</summary>
    public LocalizedMessage? LastError { get; private set; }

    public EtwUdpSniffer(Action<DetectedGameEndpoint, double, int> onPacket)
    {
        _onPacket = onPacket;
        _recordCallback = OnEventRecord;
    }

    public static (int PropertiesSize, int LogfileSize, int RecordSize) GetStructSizes() =>
        (Marshal.SizeOf<EVENT_TRACE_PROPERTIES>(),
         Marshal.SizeOf<EVENT_TRACE_LOGFILEW>(),
         Marshal.SizeOf<EVENT_RECORD>());

    public bool Start()
    {
        Stop();
        LastError = null;

        if (!Environment.Is64BitProcess)
        {
            LastError = L.Defer("ETW ネイティブ監視は 64-bit プロセスのみ対応です。");
            return false;
        }

        // 前回クラッシュ等で同名セッションが残っていれば先に停止する
        StopExistingSession();

        var propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        var nameBufferBytes = (SessionName.Length + 1) * 2 + 64;
        var totalSize = propsSize + nameBufferBytes;
        var propsPtr = Marshal.AllocHGlobal(totalSize);

        try
        {
            ZeroMemory(propsPtr, totalSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)totalSize,
                    ClientContext = 1, // QPC（Stopwatch と同じ高精度クロック）
                    Flags = WnodeFlagTracedGuid,
                },
                BufferSize = 64,
                MinimumBuffers = 4,
                MaximumBuffers = 32,
                LogFileMode = EventTraceRealTimeMode,
                FlushTimer = 1,
                LoggerNameOffset = (uint)propsSize,
            };
            Marshal.StructureToPtr(props, propsPtr, false);

            var status = StartTraceW(out _sessionHandle, SessionName, propsPtr);
            if (status != 0)
            {
                LastError = L.Defer("StartTraceW 失敗 (code={0})", status);
                _sessionHandle = 0;
                return false;
            }

            var providerGuid = KernelNetworkProviderGuid;
            status = EnableTraceEx2(
                _sessionHandle,
                ref providerGuid,
                EventControlCodeEnableProvider,
                TraceLevelInformational,
                KeywordIpv4,
                0,
                0,
                IntPtr.Zero);
            if (status != 0)
            {
                LastError = L.Defer("EnableTraceEx2 失敗 (code={0})", status);
                Stop();
                return false;
            }

            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = SessionName,
                ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord | ProcessTraceModeRawTimestamp,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_recordCallback),
            };

            _traceHandle = OpenTraceW(ref logfile);
            if (_traceHandle == InvalidTraceHandle)
            {
                LastError = L.Defer("OpenTraceW 失敗 (win32={0})", Marshal.GetLastWin32Error());
                Stop();
                return false;
            }

            _stopping = false;
            var handleToProcess = _traceHandle;
            _processThread = new Thread(() => RunProcessTrace(handleToProcess))
            {
                IsBackground = true,
                Name = "EtwUdpSniffer",
            };
            _processThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            LastError = L.Raw(ex.Message);
            Stop();
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }
    }

    private void RunProcessTrace(ulong traceHandle)
    {
        try
        {
            var handles = new[] { traceHandle };
            var status = ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
            if (status != 0 && !_stopping)
            {
                LastError = L.Defer("ProcessTrace 終了 (code={0})", status);
            }
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                LastError = L.Raw(ex.Message);
            }
        }
    }

    private unsafe void OnEventRecord(IntPtr eventRecordPtr)
    {
        if (_stopping || eventRecordPtr == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var record = *(EVENT_RECORD*)eventRecordPtr;
            var eventId = record.EventHeader.EventDescriptor.Id;
            if (eventId is not (EtwUdpPayloadParser.EventIdUdpSendIpv4 or EtwUdpPayloadParser.EventIdUdpRecvIpv4))
            {
                return;
            }
            if (record.UserData == IntPtr.Zero || record.UserDataLength < 20)
            {
                return;
            }

            var payload = new ReadOnlySpan<byte>((void*)record.UserData, record.UserDataLength);
            var endpoint = EtwUdpPayloadParser.Parse(eventId, payload);
            if (endpoint is null)
            {
                return;
            }

            var rawSize = BitConverter.ToUInt32(payload.Slice(4, 4));
            var payloadSize = rawSize > int.MaxValue ? int.MaxValue : (int)rawSize;
            var timestampMs = record.EventHeader.TimeStamp * 1000.0 / Stopwatch.Frequency;
            _onPacket(endpoint.Value, timestampMs, payloadSize);
        }
        catch
        {
            // ネイティブ ETW コールバック境界を越えるマネージ例外はプロセス強制終了を引き起こすため捕捉する
        }
    }

    public void Stop()
    {
        _stopping = true;

        if (_traceHandle != InvalidTraceHandle)
        {
            try { CloseTrace(_traceHandle); } catch { }
            _traceHandle = InvalidTraceHandle;
        }

        if (_sessionHandle != 0)
        {
            StopExistingSession();
            _sessionHandle = 0;
        }

        var thread = _processThread;
        _processThread = null;
        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            try { thread.Join(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    public void Dispose() => Stop();

    private static void StopExistingSession()
    {
        var propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        var totalSize = propsSize + (SessionName.Length + 1) * 2 + 64;
        var ptr = Marshal.AllocHGlobal(totalSize);
        try
        {
            ZeroMemory(ptr, totalSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)totalSize },
                LoggerNameOffset = (uint)propsSize,
            };
            Marshal.StructureToPtr(props, ptr, false);
            _ = ControlTraceW(0, SessionName, ptr, EventTraceControlStop);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static unsafe void ZeroMemory(IntPtr ptr, int length)
    {
        new Span<byte>((void*)ptr, length).Clear();
    }

    // === Win32 ETW P/Invoke（x64 Windows 準拠レイアウト） ===

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void EventRecordCallback(IntPtr eventRecord);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint ProcessTrace(
        [In] ulong[] handleArray,
        uint handleCount,
        IntPtr startTime,
        IntPtr endTime);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CloseTrace(ulong traceHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public byte Type;
        public byte Level;
        public ushort Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LogFileName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }
}
