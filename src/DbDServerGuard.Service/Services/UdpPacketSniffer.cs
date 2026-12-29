using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// DbD 試合サーバー（UDP 7777-7820）との通信を監視し、接続先とハンドシェイク RTT を計測する。
/// 第一優先で Windows カーネル ETW（NIC オフロードの影響を受けず送受信両方取得）を使用し、
/// ETW 開始に失敗した場合のみ従来の Raw Socket（SIO_RCVALL）へフォールバックする。
/// </summary>
public sealed class UdpPacketSniffer : IDisposable
{
    private const int MaxTrackedServersPerInterval = 64;
    private const double RttStateExpireMs = 60_000.0;
    private const int MaxTracePacketsPerConnection = 30;

    private readonly List<Socket> _sockets = new();
    private readonly ConcurrentDictionary<(IPAddress Ip, ushort Port), TrafficCounter> _counters = new();
    private readonly ConcurrentDictionary<(IPAddress Ip, ushort Port), RttTrackerEntry> _rttTrackers = new();
    private readonly CaptureRestartPolicy _restartPolicy = new();
    private readonly string? _packetTracePath;
    private readonly EtwUdpSniffer _etwSniffer;
    private List<IPAddress> _capturedAddresses = new();
    private CaptureSession? _session;
    private int _networkChanged;
    private int _resumed;
    private volatile bool _usingEtw;
    private volatile LocalizedMessage? _lastError;

    private sealed class TrafficCounter
    {
        public int Sent;
        public int Received;
    }

    private sealed class RttTrackerEntry
    {
        public readonly object Gate = new();
        public HandshakeRttEstimator Estimator = new();
        public double FirstSeenMs;
        public double LastSeenMs;
        public List<string> TraceLines = new();
        public bool TraceFlushed;
    }

    /// <summary>1回の Start に対応する状態。古い受信スレッドが新しい監視へ影響しないよう分ける。</summary>
    private sealed class CaptureSession
    {
        public CaptureHealth Health { get; } = new();
        public volatile bool IsStopping;
    }

    public UdpPacketSniffer(string? packetTracePath = null)
    {
        _packetTracePath = packetTracePath;
        _etwSniffer = new EtwUdpSniffer(RecordObservedPacket);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    /// <summary>Windows サービス（SCM）からスリープ復帰通知を受け取ったときに呼ぶ。</summary>
    public void NotifyPowerResumed() => Interlocked.Exchange(ref _resumed, 1);

    /// <summary>現在使用中の監視バックエンド名（ETW / RawSocket）。</summary>
    public string BackendName => _usingEtw ? "ETW" : "RawSocket";

    /// <summary>監視が正常に稼働しているか。</summary>
    public bool IsRunning => _usingEtw ? _etwSniffer.IsRunning : _session?.Health.IsHealthy == true;
    public string? LastError => (_usingEtw ? _etwSniffer.LastError : _lastError)?.ToString();

    /// <summary>1秒ごとに呼び出し、停止・ネットワーク変更・スリープ復帰を検知したら監視を再起動する。</summary>
    public void Maintain()
    {
        var now = Environment.TickCount64 / 1000;
        if (Interlocked.Exchange(ref _networkChanged, 0) == 1)
        {
            _restartPolicy.NotifyNetworkChanged(now);
        }
        if (Interlocked.Exchange(ref _resumed, 0) == 1)
        {
            _restartPolicy.NotifyResumed(now);
        }
        if (_restartPolicy.ShouldRestart(now, IsRunning, () => !_usingEtw && HaveAddressesChanged()))
        {
            Start();
        }
    }

    private bool HaveAddressesChanged() =>
        !GetActiveLocalIpv4Addresses().ToHashSet().SetEquals(_capturedAddresses);

    private void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        Interlocked.Exchange(ref _networkChanged, 1);

    public bool Start()
    {
        Stop();
        _lastError = null;

        // 1. 第一優先: Windows カーネル ETW（NICオフロード下でも送受信両方取得できる）
        if (_etwSniffer.Start())
        {
            _usingEtw = true;
            return true;
        }

        _usingEtw = false;
        _lastError = _etwSniffer.LastError;

        // 2. フォールバック: 従来の Raw Socket（SIO_RCVALL）
        var localIpv4s = GetActiveLocalIpv4Addresses();
        _capturedAddresses = localIpv4s;
        if (localIpv4s.Count == 0)
        {
            _lastError = L.Defer("監視可能なIPv4ネットワークインターフェースが見つかりませんでした。");
            return false;
        }

        var session = new CaptureSession();
        _session = session;
        foreach (var bindIp in localIpv4s)
        {
            Socket? socket = null;
            try
            {
                socket = new Socket(AddressFamily.InterNetwork, SocketType.Raw, ProtocolType.IP);
                socket.Bind(new IPEndPoint(bindIp, 0));
                socket.ReceiveTimeout = 500;

                var inValue = BitConverter.GetBytes(1);
                var outValue = new byte[4];
                socket.IOControl(IOControlCode.ReceiveAll, inValue, outValue);

                var captureSocket = socket;
                var thread = new Thread(() => RunCapture(session, captureSocket, localIpv4s))
                {
                    IsBackground = true,
                    Name = $"UdpSniffer-{bindIp}",
                };
                thread.Start();
                _sockets.Add(socket);
                session.Health.ReportStarted();
            }
            catch (Exception ex)
            {
                socket?.Dispose();
                _lastError = L.Raw(ex.Message);
            }
        }

        return IsRunning;
    }

    private void RunCapture(CaptureSession session, Socket socket, List<IPAddress> localAddresses)
    {
        try
        {
            CaptureLoop(session, socket, localAddresses);
        }
        catch (Exception ex)
        {
            if (!session.IsStopping)
            {
                _lastError = L.Raw(ex.Message);
            }
        }
        finally
        {
            session.Health.ReportStopped();
        }
    }

    public List<ServerTrafficSample> DrainSamples()
    {
        var nowMs = GetTimestampMs();
        var list = new List<ServerTrafficSample>();
        foreach (var key in _counters.Keys.ToList())
        {
            if (_counters.TryRemove(key, out var counter))
            {
                int? pingMs = null;
                if (_rttTrackers.TryGetValue(key, out var rttEntry))
                {
                    lock (rttEntry.Gate)
                    {
                        pingMs = rttEntry.Estimator.EstimatedPingMs;
                    }
                }
                list.Add(new ServerTrafficSample(key.Ip, key.Port, counter.Sent, counter.Received, pingMs));
            }
        }

        // 通信終了から一定時間経過した RTT トラッカーを掃除する
        foreach (var kv in _rttTrackers)
        {
            bool expired;
            lock (kv.Value.Gate)
            {
                expired = (nowMs - kv.Value.LastSeenMs) > RttStateExpireMs;
            }
            if (expired)
            {
                _rttTrackers.TryRemove(kv.Key, out _);
            }
        }

        return list;
    }

    private static double GetTimestampMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    private void CaptureLoop(CaptureSession session, Socket socket, List<IPAddress> localAddresses)
    {
        var buffer = new byte[65535];
        while (!session.IsStopping)
        {
            try
            {
                var n = socket.Receive(buffer);
                if (n <= 0)
                {
                    continue;
                }

                var parsed = UdpPacketParser.ParseIpv4Udp(buffer.AsSpan(0, n));
                if (parsed is null)
                {
                    continue;
                }

                var endpoint = UdpPacketParser.IdentifyGameServer(parsed.Value, localAddresses);
                if (endpoint is null)
                {
                    continue;
                }

                RecordObservedPacket(endpoint.Value, GetTimestampMs(), n);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.Interrupted or SocketError.WouldBlock)
            {
                // タイムアウトは終了フラグ確認のための正常挙動
            }
        }
    }

    private void RecordObservedPacket(DetectedGameEndpoint endpoint, double timestampMs, int payloadLength)
    {
        var key = (Ip: endpoint.RemoteAddress, Port: endpoint.RemotePort);
        if (_counters.Count >= MaxTrackedServersPerInterval && !_counters.ContainsKey(key))
        {
            return;
        }

        var counter = _counters.GetOrAdd(key, _ => new TrafficCounter());
        if (endpoint.Direction == PacketDirection.Sent)
        {
            Interlocked.Increment(ref counter.Sent);
        }
        else
        {
            Interlocked.Increment(ref counter.Received);
        }

        var rttEntry = _rttTrackers.GetOrAdd(key, _ => new RttTrackerEntry { FirstSeenMs = timestampMs, LastSeenMs = timestampMs });
        List<string>? linesToFlush = null;
        lock (rttEntry.Gate)
        {
            if ((timestampMs - rttEntry.LastSeenMs) > RttStateExpireMs)
            {
                rttEntry.Estimator = new HandshakeRttEstimator();
                rttEntry.FirstSeenMs = timestampMs;
                rttEntry.TraceLines.Clear();
                rttEntry.TraceFlushed = false;
            }
            rttEntry.LastSeenMs = timestampMs;
            rttEntry.Estimator.OnPacket(endpoint.Direction, timestampMs);

            if (_packetTracePath is not null && rttEntry.TraceLines.Count < MaxTracePacketsPerConnection)
            {
                var relMs = timestampMs - rttEntry.FirstSeenMs;
                var dirChar = endpoint.Direction == PacketDirection.Sent ? "S" : "R";
                rttEntry.TraceLines.Add(
                    $"{relMs,7:0.0}ms  {dirChar}  {key.Ip}:{key.Port}  len={payloadLength}  est={rttEntry.Estimator.EstimatedPingMs?.ToString() ?? "-"}  (S:{rttEntry.Estimator.ObservedSentCount}/R:{rttEntry.Estimator.ObservedReceivedCount})");

                if (rttEntry.TraceLines.Count == MaxTracePacketsPerConnection && !rttEntry.TraceFlushed)
                {
                    rttEntry.TraceFlushed = true;
                    linesToFlush = rttEntry.TraceLines.ToList();
                }
            }
        }

        if (linesToFlush is not null && _packetTracePath is not null)
        {
            var path = _packetTracePath;
            var backend = BackendName;
            var header = $"# Captured via [{backend}] at {DateTime.Now:yyyy-MM-dd HH:mm:ss} for {key.Ip}:{key.Port}";
            _ = Task.Run(() =>
            {
                try
                {
                    var text = string.Join(Environment.NewLine, new[] { header }.Concat(linesToFlush)) + Environment.NewLine;
                    SafeFileIo.WriteAllTextAtomic(path, text);
                }
                catch
                {
                    // 診断ログ書込失敗は無視
                }
            });
        }
    }

    public void Stop()
    {
        _usingEtw = false;
        _etwSniffer.Stop();

        if (_session is { } session)
        {
            session.IsStopping = true;
            _session = null;
        }
        foreach (var s in _sockets)
        {
            try { s.Close(); } catch { }
            try { s.Dispose(); } catch { }
        }
        _sockets.Clear();
        _counters.Clear();
        _rttTrackers.Clear();
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        Stop();
    }

    private static List<IPAddress> GetActiveLocalIpv4Addresses()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                if (props.GatewayAddresses.Count == 0)
                {
                    continue;
                }

                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(uni.Address))
                    {
                        list.Add(uni.Address);
                    }
                }
            }
        }
        catch
        {
            // 取得失敗時は空リストを返す
        }
        return list.Distinct().ToList();
    }
}
