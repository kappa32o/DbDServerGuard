using System.Diagnostics;
using DbDServerGuard.Core;

namespace DbDServerGuard.App.Services;

/// <summary>
/// DbDのプロセスを監視し、起動（立ち上がり）と終了（5秒連続不在で確定）のイベントを通知する。
/// </summary>
public sealed class GameProcessWatcher
{
    private static readonly string[] TargetProcessNames =
    {
        "DeadByDaylight-Win64-Shipping",
        "DeadByDaylight-EGS-Shipping",
        "DeadByDaylight-WinGDK-Shipping",
    };

    private readonly GameLifecycleTracker _tracker = new(exitGraceTicks: 5);

    public bool IsGameRunning => _tracker.IsRunning;

    public GameProcessWatcher()
    {
        _tracker.Initialize(CheckRunningNow());
    }

    /// <summary>
    /// 1秒ごとに呼び出し、DbDの起動または終了イベントを返す。
    /// </summary>
    public GameLifecycleEvent Poll()
    {
        return _tracker.Update(CheckRunningNow());
    }

    private static bool CheckRunningNow()
    {
        foreach (var name in TargetProcessNames)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length > 0)
                {
                    foreach (var p in procs) p.Dispose();
                    return true;
                }
            }
            catch
            {
                // 権限や一時エラーは無視
            }
        }
        return false;
    }
}
