namespace DbDServerGuard.Core;

/// <summary>
/// 1回の監視セッションについて、開始した受信ループがすべて動き続けているかを数える。
/// </summary>
public sealed class CaptureHealth
{
    private int _started;
    private int _stopped;

    public bool IsHealthy => Volatile.Read(ref _started) > 0 && Volatile.Read(ref _stopped) == 0;

    public void ReportStarted() => Interlocked.Increment(ref _started);

    public void ReportStopped() => Interlocked.Increment(ref _stopped);
}

/// <summary>
/// パケット監視を再起動すべきタイミングを決める。
/// 異常停止時は間隔を延ばしながら再試行し、ネットワーク変更時は落ち着くのを待って確認する。
/// </summary>
public sealed class CaptureRestartPolicy
{
    public const long SettleSeconds = 2;
    public const long InitialRetrySeconds = 5;
    public const long MaxRetrySeconds = 60;

    private long? _checkAt;
    private bool _forceRestart;
    private long _nextRetryAt = long.MinValue;
    private int _failures;

    public void NotifyNetworkChanged(long nowSeconds) => _checkAt = nowSeconds + SettleSeconds;

    /// <summary>スリープ復帰後はソケットが無反応のまま残ることがあるため、必ず再起動する。</summary>
    public void NotifyResumed(long nowSeconds)
    {
        _checkAt = nowSeconds + SettleSeconds;
        _forceRestart = true;
    }

    public bool ShouldRestart(long nowSeconds, bool isHealthy, Func<bool> haveAddressesChanged)
    {
        if (_checkAt is long checkAt)
        {
            if (nowSeconds < checkAt)
            {
                return false;
            }

            var forced = _forceRestart;
            _checkAt = null;
            _forceRestart = false;
            if (forced || !isHealthy || haveAddressesChanged())
            {
                _failures = 0;
                ScheduleNextRetry(nowSeconds);
                return true;
            }
        }

        if (isHealthy)
        {
            _failures = 0;
            return false;
        }

        if (nowSeconds < _nextRetryAt)
        {
            return false;
        }

        ScheduleNextRetry(nowSeconds);
        return true;
    }

    private void ScheduleNextRetry(long nowSeconds)
    {
        _nextRetryAt = nowSeconds + Math.Min(MaxRetrySeconds, InitialRetrySeconds << Math.Min(_failures, 4));
        _failures++;
    }
}
