namespace DbDServerGuard.Core;

public enum GameLifecycleEvent
{
    None,
    Started,
    Exited,
}

/// <summary>
/// DbDの起動（立ち上がり）および終了（連続不在による確定）を追跡する状態機械。
/// </summary>
public sealed class GameLifecycleTracker
{
    /// <summary>終了確定までの連続不在ティック数（再起動や一瞬の瞬断を除外する猶予）。</summary>
    public int ExitGraceTicks { get; }

    private bool _initialized;
    private bool _activeSession;
    private int _absentTicks;

    public bool IsRunning { get; private set; }

    public GameLifecycleTracker(int exitGraceTicks = 5)
    {
        ExitGraceTicks = Math.Max(1, exitGraceTicks);
    }

    /// <summary>
    /// 初回ポーリング時の状態を取り込む（アプリ起動前からDbDが動いていた場合はStartedを発火させない）。
    /// </summary>
    public void Initialize(bool isRunningNow)
    {
        _initialized = true;
        IsRunning = isRunningNow;
        _activeSession = isRunningNow;
        _absentTicks = 0;
    }

    /// <summary>
    /// 現在のプロセス有無を入力し、起動・終了イベントを返す。
    /// </summary>
    public GameLifecycleEvent Update(bool isRunningNow)
    {
        if (!_initialized)
        {
            Initialize(isRunningNow);
            return GameLifecycleEvent.None;
        }

        IsRunning = isRunningNow;

        if (isRunningNow)
        {
            _absentTicks = 0;
            if (!_activeSession)
            {
                _activeSession = true;
                return GameLifecycleEvent.Started;
            }
            return GameLifecycleEvent.None;
        }

        if (!_activeSession)
        {
            return GameLifecycleEvent.None;
        }

        _absentTicks++;
        if (_absentTicks >= ExitGraceTicks)
        {
            _activeSession = false;
            _absentTicks = 0;
            return GameLifecycleEvent.Exited;
        }

        return GameLifecycleEvent.None;
    }
}
