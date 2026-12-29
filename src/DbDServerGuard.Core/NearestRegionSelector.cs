namespace DbDServerGuard.Core;

public sealed record RegionLatency(string Code, int MeasuredMs);

/// <summary>
/// 計測結果から選んだ「一番近い」「次に近い」リージョン。
/// Unmeasured に項目がある場合、本当に一番近いリージョンを見落としている可能性がある。
/// </summary>
public sealed record NearestRegions(
    RegionLatency Primary,
    RegionLatency? Backup,
    IReadOnlyList<RegionLatency> Ranked,
    IReadOnlyList<string> Unmeasured);

/// <summary>
/// 利用者の国を仮定せず、各リージョンの往復時間だけから優先リージョンを決める。
/// 言語や Windows の地域設定は、実際に住んでいる場所と一致しないことがあるため使わない。
/// </summary>
public static class NearestRegionSelector
{
    private const string BeaconHostPrefix = "gamelift-ping.";

    /// <summary>計測に使う Ping Beacon のホスト名。定義に無いリージョンは計測できないため null。</summary>
    public static string? GetBeaconHost(RegionEntry region) =>
        region.Hosts.FirstOrDefault(h => h.StartsWith(BeaconHostPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>1 件も計測できなかった場合は null を返す。呼び出し元は推測で選ばず、利用者に選んでもらう。</summary>
    public static NearestRegions? Select(IReadOnlyDictionary<string, int?> measuredMsByCode)
    {
        var ranked = measuredMsByCode
            .Where(p => p.Value is > 0)
            .Select(p => new RegionLatency(p.Key, p.Value!.Value))
            .OrderBy(r => r.MeasuredMs)
            .ThenBy(r => r.Code, StringComparer.Ordinal)
            .ToList();
        if (ranked.Count == 0)
        {
            return null;
        }

        var unmeasured = measuredMsByCode
            .Where(p => p.Value is not > 0)
            .Select(p => p.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
        return new NearestRegions(ranked[0], ranked.Count > 1 ? ranked[1] : null, ranked, unmeasured);
    }

    /// <summary>
    /// 許可したリージョンのうち一番遠いものを基準にした高 Ping 警告の閾値（ゲーム上の Ping）。
    /// 予備リージョンも許可しているときに、そこへの正常な接続を警告しないため。
    /// 許可したリージョンに未計測のものがあれば判断できないので null を返す。
    /// </summary>
    public static int? HighPingThreshold(
        IReadOnlyCollection<string> allowedCodes,
        IReadOnlyDictionary<string, int?> measuredMsByCode)
    {
        const int marginMs = 10;
        var farthest = 0;
        foreach (var code in allowedCodes)
        {
            if (!measuredMsByCode.TryGetValue(code, out var ms) || ms is not > 0)
            {
                return null;
            }
            farthest = Math.Max(farthest, ms.Value);
        }
        return allowedCodes.Count == 0
            ? null
            : Math.Max(PingThresholdCalibrator.BaseThresholdMs, GamePing.FromMeasured(farthest) + marginMs);
    }
}
