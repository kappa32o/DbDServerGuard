using System.Text.Json;

namespace DbDServerGuard.Core;

public sealed class RegionOnlineStatus
{
    public Dictionary<string, bool> OnlineByRegion { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long? UpdatedUnixSeconds { get; set; }
}

public sealed record QueueEstimate(int KillerSeconds, int SurvivorSeconds);

/// <summary>
/// Dead by Queue API（deadbyqueue.com）から各リージョンの稼働状況と待ち時間を取得するクライアント。
/// </summary>
public sealed class DeadByQueueClient
{
    private static readonly string[] RegionStatusUrls =
    {
        "https://api2.deadbyqueue.com/regions",
        "https://api.deadbyqueue.com/regions",
    };

    private static readonly string[] AllQueuesUrls =
    {
        "https://api2.deadbyqueue.com/queues",
        "https://api.deadbyqueue.com/queues",
    };

    private static readonly string[] RegionQueueUrls =
    {
        "https://api2.deadbyqueue.com/queuetime?region=",
        "https://api.deadbyqueue.com/queuetime?region=",
    };

    private const int MaxQueueTextBytes = 16 * 1024;
    private const int MaxStatusJsonBytes = 512 * 1024;

    private readonly HttpClient _httpClient;

    public DeadByQueueClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    /// <summary>
    /// `/regions` と `/queues` の両ミラーから最も新しい稼働状況を取得して統合する。
    /// </summary>
    public async Task<RegionOnlineStatus?> FetchRegionStatusAsync(CancellationToken cancellationToken = default)
    {
        var regionsTask = FetchFreshestAsync(RegionStatusUrls, ParseRegionsJson, cancellationToken);
        var queuesTask = FetchFreshestAsync(AllQueuesUrls, ParseQueuesJson, cancellationToken);
        await Task.WhenAll(regionsTask, queuesTask);
        return MergeStatus(regionsTask.Result, queuesTask.Result);
    }

    /// <summary>
    /// 指定リージョンのキラー／サバイバー待ち時間を取得する。
    /// </summary>
    public async Task<QueueEstimate?> FetchQueueTimeAsync(string regionCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(regionCode) || !regionCode.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            return null;
        }

        foreach (var baseUrl in RegionQueueUrls)
        {
            try
            {
                var text = await BoundedHttp.GetStringAsync(_httpClient, baseUrl + regionCode, MaxQueueTextBytes, cancellationToken);
                var parsed = ParseQueueText(text);
                if (parsed is not null)
                {
                    return parsed;
                }
            }
            catch
            {
                // ミラー失敗時は次へフォールバック
            }
        }
        return null;
    }

    private async Task<RegionOnlineStatus?> FetchFreshestAsync(
        string[] urls,
        Func<string, RegionOnlineStatus?> parser,
        CancellationToken cancellationToken)
    {
        RegionOnlineStatus? best = null;
        foreach (var url in urls)
        {
            try
            {
                var body = await BoundedHttp.GetStringAsync(_httpClient, url, MaxStatusJsonBytes, cancellationToken);
                var parsed = parser(body);
                if (parsed is not null &&
                    (best is null || (parsed.UpdatedUnixSeconds ?? 0) > (best.UpdatedUnixSeconds ?? 0)))
                {
                    best = parsed;
                }
            }
            catch
            {
                // 次のミラーを試行
            }
        }
        return best;
    }

    public static RegionOnlineStatus? ParseRegionsJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("regions", out var regionsElem) ||
                regionsElem.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var status = new RegionOnlineStatus();
            foreach (var prop in regionsElem.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    status.OnlineByRegion[prop.Name] = prop.Value.GetBoolean();
                }
            }

            // 全リージョンがオフライン扱いになる異常レスポンスは無視する
            if (status.OnlineByRegion.Count == 0 || !status.OnlineByRegion.Values.Any(v => v))
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("lastupdated2", out var updatedElem) &&
                updatedElem.TryGetInt64(out var updated))
            {
                status.UpdatedUnixSeconds = updated;
            }
            return status;
        }
        catch
        {
            return null;
        }
    }

    public static RegionOnlineStatus? ParseQueuesJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("queues", out var queuesElem) ||
                !queuesElem.TryGetProperty("live", out var liveElem) ||
                liveElem.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var status = new RegionOnlineStatus();
            foreach (var prop in liveElem.EnumerateObject())
            {
                status.OnlineByRegion[prop.Name] = true;
            }

            if (status.OnlineByRegion.Count == 0)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("lastupdated2", out var updatedElem) &&
                updatedElem.TryGetInt64(out var updated))
            {
                status.UpdatedUnixSeconds = updated;
            }
            return status;
        }
        catch
        {
            return null;
        }
    }

    public static RegionOnlineStatus? MergeStatus(RegionOnlineStatus? regions, RegionOnlineStatus? queues)
    {
        if (queues is null) return regions;
        if (regions is null) return queues;

        var queuesNewer = (queues.UpdatedUnixSeconds ?? 0) > (regions.UpdatedUnixSeconds ?? 0);
        if (!queuesNewer || queues.OnlineByRegion.Count * 2 < regions.OnlineByRegion.Count)
        {
            return regions;
        }

        var merged = new RegionOnlineStatus { UpdatedUnixSeconds = queues.UpdatedUnixSeconds };
        foreach (var code in regions.OnlineByRegion.Keys)
        {
            merged.OnlineByRegion[code] = queues.OnlineByRegion.ContainsKey(code);
        }
        foreach (var kv in queues.OnlineByRegion)
        {
            merged.OnlineByRegion[kv.Key] = kv.Value;
        }
        return merged;
    }

    /// <summary>
    /// `Killer: 10m24s | Survivor: 12s` 形式のテキストを秒数へ変換する。
    /// </summary>
    public static QueueEstimate? ParseQueueText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int? killer = null;
        int? survivor = null;

        foreach (var part in text.Split('|'))
        {
            var sep = part.IndexOf(':');
            if (sep <= 0)
            {
                return null;
            }

            var label = part[..sep].Trim().ToLowerInvariant();
            var value = part[(sep + 1)..].Trim();
            if (!TryParseDurationSeconds(value, out var secs))
            {
                return null;
            }

            if (label == "killer") killer = secs;
            else if (label == "survivor") survivor = secs;
        }

        return killer is not null && survivor is not null
            ? new QueueEstimate(killer.Value, survivor.Value)
            : null;
    }

    public static bool TryParseDurationSeconds(string text, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var num = 0;
        var hasDigits = false;
        var hasAnyUnit = false;
        long total = 0;

        foreach (var ch in text)
        {
            if (char.IsAsciiDigit(ch))
            {
                num = num * 10 + (ch - '0');
                hasDigits = true;
            }
            else
            {
                if (!hasDigits)
                {
                    return false;
                }

                total += ch switch
                {
                    'h' => (long)num * 3600,
                    'm' => (long)num * 60,
                    's' => num,
                    _ => -1,
                };
                if (total < 0 || total > int.MaxValue)
                {
                    return false;
                }

                num = 0;
                hasDigits = false;
                hasAnyUnit = true;
            }
        }

        if (hasDigits || !hasAnyUnit)
        {
            return false;
        }

        seconds = (int)total;
        return true;
    }

    /// <summary>
    /// 秒数を日本語の読みやすい待ち時間表記（例: 2分15秒 / 35秒）に変換する。
    /// </summary>
    public static string FormatSecondsJa(int totalSeconds)
    {
        if (totalSeconds < 60)
        {
            return L.F("{0}秒", totalSeconds);
        }
        var mins = totalSeconds / 60;
        var secs = totalSeconds % 60;
        return secs == 0 ? L.F("{0}分", mins) : L.F("{0}分{1}秒", mins, secs);
    }
}
