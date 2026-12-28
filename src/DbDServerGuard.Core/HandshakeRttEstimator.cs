namespace DbDServerGuard.Core;

/// <summary>
/// DbD（Unreal Engine）のロビー接続開始時の UDP 通信（送信→受信の往復）から
/// 実測 Ping（RTT, ms）をパッシブ推定するクラス。
/// 送信時刻キューで複数送信のバーストに対応し、初回サンプルが取れるまで最大 20 秒間計測を継続する。
/// </summary>
public sealed class HandshakeRttEstimator
{
    private const double HandshakeWindowMs = 8000.0;
    private const double FallbackWindowWhenEmptyMs = 20000.0;
    private const double IdleGapForReprobeMs = 150.0;
    private const double MinValidRttMs = 4.0;
    private const double MinFirstPacketRttMs = 1.0;
    private const double MaxValidRttMs = 500.0;
    private const int MaxSamples = 8;
    private const int MaxPendingSends = 16;

    private double? _firstPacketMs;
    private double? _lastActivityMs;
    private readonly Queue<double> _pendingSends = new();
    private readonly List<double> _samples = new();

    public int SampleCount => _samples.Count;
    public int ObservedSentCount { get; private set; }
    public int ObservedReceivedCount { get; private set; }

    /// <summary>
    /// 収集済みサンプルの中央値（2件時は低い方）をミリ秒整数で返す。サンプルなしなら null。
    /// </summary>
    public int? EstimatedPingMs
    {
        get
        {
            if (_samples.Count == 0)
            {
                return null;
            }
            var sorted = _samples.OrderBy(v => v).ToList();
            double chosen = sorted.Count switch
            {
                1 => sorted[0],
                2 => sorted[0],
                _ => sorted[sorted.Count / 2],
            };
            return Math.Max(1, (int)Math.Round(chosen));
        }
    }

    public void OnPacket(PacketDirection direction, double timestampMs)
    {
        _firstPacketMs ??= timestampMs;
        var elapsedSinceStart = timestampMs - _firstPacketMs.Value;
        var idleGap = _lastActivityMs.HasValue ? timestampMs - _lastActivityMs.Value : double.MaxValue;

        if (direction == PacketDirection.Sent)
        {
            ObservedSentCount++;
        }
        else
        {
            ObservedReceivedCount++;
        }

        if (_samples.Count >= MaxSamples)
        {
            _lastActivityMs = timestampMs;
            return;
        }

        if (direction == PacketDirection.Sent)
        {
            var inWindow = elapsedSinceStart <= HandshakeWindowMs
                || (_samples.Count == 0 && elapsedSinceStart <= FallbackWindowWhenEmptyMs)
                || idleGap >= IdleGapForReprobeMs;

            if (inWindow)
            {
                // 古すぎる送信（500ms超）を先頭から掃除
                while (_pendingSends.Count > 0 && (timestampMs - _pendingSends.Peek()) > MaxValidRttMs)
                {
                    _pendingSends.Dequeue();
                }

                // 同時刻（1ms未満）の重複記録を避けつつキューへ積む
                if (_pendingSends.Count == 0 || (timestampMs - _pendingSends.Last()) >= 1.0)
                {
                    if (_pendingSends.Count >= MaxPendingSends)
                    {
                        _pendingSends.Dequeue();
                    }
                    _pendingSends.Enqueue(timestampMs);
                }
            }
        }
        else if (direction == PacketDirection.Received)
        {
            // 古すぎる送信を破棄
            while (_pendingSends.Count > 0 && (timestampMs - _pendingSends.Peek()) > MaxValidRttMs)
            {
                _pendingSends.Dequeue();
            }

            if (_pendingSends.Count > 0)
            {
                var minThreshold = (_samples.Count == 0 && ObservedReceivedCount <= 2)
                    ? MinFirstPacketRttMs
                    : MinValidRttMs;

                // 最も古い送信から順にチェックし、妥当な RTT に収まる最初の送信とペアリングする
                // （まだ直近に送ったばかりの 1〜3ms 未満の送信は消さずに残す）
                double? matchedRtt = null;
                var remaining = new Queue<double>();
                var matched = false;

                while (_pendingSends.Count > 0)
                {
                    var sendMs = _pendingSends.Dequeue();
                    var diff = timestampMs - sendMs;

                    if (!matched && diff >= minThreshold && diff <= MaxValidRttMs)
                    {
                        matchedRtt = diff;
                        matched = true;
                    }
                    else if (diff < minThreshold)
                    {
                        // この受信はさらに前の送信への応答なので、直前の新しい送信は温存する
                        remaining.Enqueue(sendMs);
                    }
                }

                while (remaining.Count > 0)
                {
                    _pendingSends.Enqueue(remaining.Dequeue());
                }

                if (matchedRtt.HasValue)
                {
                    _samples.Add(matchedRtt.Value);
                }
            }
        }

        _lastActivityMs = timestampMs;
    }
}
