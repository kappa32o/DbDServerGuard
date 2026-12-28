namespace DbDServerGuard.Core;

/// <summary>
/// 計測した往復時間を、ゲーム画面に出る Ping の目安へ換算する。
/// ゲーム側の表示には処理の遅れが乗り、通信だけの計測値より 5ms ほど大きくなるため。
/// 画面の表示と韓国判定の閾値はこの換算後の値で扱い、保存する計測値は換算しない。
/// </summary>
public static class GamePing
{
    public const int OffsetMs = 5;

    public static int FromMeasured(int measuredMs) => measuredMs + OffsetMs;

    public static int? FromMeasured(int? measuredMs) => measuredMs + OffsetMs;
}
