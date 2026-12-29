namespace DbDServerGuard.Core;

/// <summary>接続先の地域ごとに、高 Ping とみなす閾値（ゲーム上の Ping）を決める。</summary>
public static class HighPingPolicy
{
    /// <summary>計測値に対する通常のゆれとして許す幅。</summary>
    private const int MarginMs = 10;

    /// <summary>警告する閾値を返す。正常な Ping が分からない地域では、誤って警告しないよう null を返す。</summary>
    public static int? ThresholdFor(string? regionCode, RegionPreference regions, AppSettings settings)
    {
        // 東京とソウルの組は、閾値を地域の判定にも使うため常に同じ値にする。手動の値は利用者の指定どおりに使う。
        if (regions.CanIdentifyBackupByPing || !settings.AutoPingThreshold)
        {
            return settings.HighPingThresholdMs;
        }
        if (regionCode is null || regions.IsPrimary(regionCode))
        {
            return settings.MeasuredPrimaryPingMs.HasValue ? settings.HighPingThresholdMs : null;
        }
        // 遠い予備地域への正常な接続を、優先地域の基準で警告しない
        return regions.IsBackup(regionCode) && GamePing.FromMeasured(settings.MeasuredBackupPingMs) is int backup
            ? Math.Max(settings.HighPingThresholdMs, backup + MarginMs)
            : null;
    }
}
