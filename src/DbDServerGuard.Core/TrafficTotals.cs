using System.Net;

namespace DbDServerGuard.Core;

/// <summary>1 つの接続先について、観測を始めてからの累計。</summary>
/// <param name="StreamId">観測の開始ごとに変わる番号。違っていれば累計は最初から数え直されている。</param>
public readonly record struct TrafficTotal(
    IPAddress ServerIp,
    ushort Port,
    long StreamId,
    long SentPackets,
    long ReceivedPackets,
    int? EstimatedPingMs = null);

/// <summary>
/// サービス側で接続先ごとの通信量を累計する。
/// 読み取っても消さないため、同じ PC の別のプログラムが読んでも、画面に届くデータは減らない。
/// </summary>
public sealed class TrafficLedger
{
    public const int MaxEndpoints = 64;
    public const double ExpireMs = 60_000.0;

    private sealed class Entry
    {
        public required long StreamId;
        public double LastSeenMs;
        public long Sent;
        public long Received;
    }

    private readonly object _gate = new();
    private readonly Dictionary<(IPAddress Ip, ushort Port), Entry> _entries = new();

    // サービスを再起動しても以前の番号と重ならないよう、時刻から始める
    private long _nextStreamId = DateTime.UtcNow.Ticks;

    /// <summary>
    /// 通信を 1 件数える。上限を超えたときは、最後の通信が最も古い接続先を外して返す。
    /// 新しい接続先を断ると、無関係な通信で枠が埋まったときに試合サーバーを見落とすため。
    /// </summary>
    public (IPAddress Ip, ushort Port)? Record(DetectedGameEndpoint endpoint, double timestampMs)
    {
        var key = (endpoint.RemoteAddress, endpoint.RemotePort);
        (IPAddress Ip, ushort Port)? evicted = null;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry) || timestampMs - entry.LastSeenMs > ExpireMs)
            {
                if (entry is null && _entries.Count >= MaxEndpoints)
                {
                    evicted = _entries.MinBy(e => e.Value.LastSeenMs).Key;
                    _entries.Remove(evicted.Value);
                }
                entry = new Entry { StreamId = _nextStreamId++, LastSeenMs = timestampMs };
                _entries[key] = entry;
            }

            entry.LastSeenMs = Math.Max(entry.LastSeenMs, timestampMs);
            if (endpoint.Direction == PacketDirection.Sent)
            {
                entry.Sent++;
            }
            else
            {
                entry.Received++;
            }
        }
        return evicted;
    }

    /// <summary>累計を返す。しばらく通信のない接続先は除く。</summary>
    public List<TrafficTotal> Snapshot(double nowMs)
    {
        lock (_gate)
        {
            foreach (var key in _entries.Where(e => nowMs - e.Value.LastSeenMs > ExpireMs).Select(e => e.Key).ToList())
            {
                _entries.Remove(key);
            }
            return _entries
                .Select(e => new TrafficTotal(e.Key.Ip, e.Key.Port, e.Value.StreamId, e.Value.Sent, e.Value.Received))
                .ToList();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}

/// <summary>画面側で、前回読んだ累計との差から、その間に増えた通信を求める。</summary>
public sealed class TrafficDeltaReader
{
    private Dictionary<(IPAddress Ip, ushort Port), TrafficTotal>? _previous;

    /// <summary>
    /// 前回から増えた分だけを返す。最初の 1 回は基準として覚えるだけで、何も返さない。
    /// 画面を開く前の通信を、いまの通信と取り違えないため。
    /// </summary>
    public List<ServerTrafficSample> Read(IEnumerable<TrafficTotal> totals)
    {
        var current = new Dictionary<(IPAddress Ip, ushort Port), TrafficTotal>();
        var samples = new List<ServerTrafficSample>();
        foreach (var total in totals)
        {
            var key = (total.ServerIp, total.Port);
            current[key] = total;
            if (_previous is null)
            {
                continue;
            }

            var isSameStream = _previous.TryGetValue(key, out var before) && before.StreamId == total.StreamId;
            var sent = total.SentPackets - (isSameStream ? before.SentPackets : 0);
            var received = total.ReceivedPackets - (isSameStream ? before.ReceivedPackets : 0);
            if (sent > 0 || received > 0)
            {
                samples.Add(new ServerTrafficSample(
                    total.ServerIp, total.Port, ToCount(sent), ToCount(received), total.EstimatedPingMs));
            }
        }
        _previous = current;
        return samples;
    }

    private static int ToCount(long value) => (int)Math.Clamp(value, 0, int.MaxValue);
}
