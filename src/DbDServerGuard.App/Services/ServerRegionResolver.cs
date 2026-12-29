using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using DbDServerGuard.Core;

namespace DbDServerGuard.App.Services;

public sealed record ResolvedServerInfo(
    string? RegionCode,
    string? FallbackLocationLabel,
    bool IsGlobalAccelerator,
    bool LookupPending)
{
    /// <summary>地域の根拠が GeoIP だけか。GeoIP の結果にだけ地名が付き、AWS 公式リストと逆引き DNS には付かない。</summary>
    public bool IsGeoIpEstimate => RegionCode is not null && FallbackLocationLabel is not null;
}

/// <summary>
/// ゲームサーバーIPからAWSリージョンを多段階で特定するリゾルバ。
/// 1. AWS ip-ranges.json（region != GLOBAL 最長一致）
/// 2. EC2 PTR 逆引きDNS
/// 3. GeoIP（ip-api.com）＋ローカル永続キャッシュ（AWS EC2 GLOBAL プール 54.115.x.x 等に対応）
/// </summary>
public sealed class ServerRegionResolver
{
    private const long CacheTtlSeconds = 7 * 24 * 3600;
    private const int MaxGeoResponseBytes = 32 * 1024;
    private const int MaxGeoCacheBytes = 1024 * 1024;
    private const int MaxGeoCacheEntries = 1000;

    private static readonly string[] HttpsGeoIpUrlTemplates =
    {
        "https://freeipapi.com/api/json/{0}",
        "https://ipwho.is/{0}",
        "https://get.geojs.io/v1/ip/geo/{0}.json",
    };

    private sealed class CachedGeoEntry
    {
        public string? RegionCode { get; set; }
        public string? FallbackLabel { get; set; }
        public long CachedAtUnixSeconds { get; set; }
    }

    private sealed class LookupState
    {
        public bool Running;
        public int Misses;
        public long NextRetryUnixSeconds;
    }

    private readonly HttpClient _httpClient;
    private readonly string _cachePath;
    private readonly object _gate = new();
    private readonly Dictionary<string, CachedGeoEntry> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LookupState> _states = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ServerRegionResolver(HttpClient httpClient, string cachePath)
    {
        _httpClient = httpClient;
        _cachePath = cachePath;
        LoadCache();
    }

    /// <summary>
    /// サービス側で解決済みの AWS リージョン情報を受け取り、未特定時のみバックグラウンドで PTR + HTTPS GeoIP 照会を行う。
    /// </summary>
    public ResolvedServerInfo Resolve(IPAddress ip, string? awsRegion, bool isGlobalAccelerator, long nowUnixSeconds)
    {
        if (!string.IsNullOrWhiteSpace(awsRegion))
        {
            return new ResolvedServerInfo(awsRegion, null, isGlobalAccelerator, LookupPending: false);
        }

        var key = ip.ToString();
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) &&
                nowUnixSeconds - cached.CachedAtUnixSeconds <= CacheTtlSeconds)
            {
                return new ResolvedServerInfo(cached.RegionCode, cached.FallbackLabel, isGlobalAccelerator, LookupPending: false);
            }

            if (!_states.TryGetValue(key, out var state))
            {
                state = new LookupState();
                _states[key] = state;
            }

            if (state.Running)
            {
                return new ResolvedServerInfo(null, null, isGlobalAccelerator, LookupPending: true);
            }

            if (nowUnixSeconds < state.NextRetryUnixSeconds)
            {
                return new ResolvedServerInfo(null, null, isGlobalAccelerator, LookupPending: false);
            }

            state.Running = true;
        }

        _ = Task.Run(() => LookupAsync(ip, key));
        return new ResolvedServerInfo(null, null, isGlobalAccelerator, LookupPending: true);
    }

    /// <summary>
    /// 同期的に現在の判定結果を返す。未特定の場合はバックグラウンドで PTR + GeoIP 照会を開始する。
    /// </summary>
    public ResolvedServerInfo Resolve(IPAddress ip, AwsIpRanges awsRanges, long nowUnixSeconds) =>
        Resolve(ip, awsRanges.FindRegion(ip), awsRanges.IsGlobalAcceleratorIp(ip), nowUnixSeconds);

    /// <summary>
    /// 履歴再判定など向けに非同期で解決完了まで待機して返す（サービス側の AWS 判定結果を使用）。
    /// </summary>
    public async Task<ResolvedServerInfo> ResolveAsync(
        IPAddress ip,
        string? awsRegion,
        bool isGlobalAccelerator,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(awsRegion))
        {
            return new ResolvedServerInfo(awsRegion, null, isGlobalAccelerator, LookupPending: false);
        }

        var key = ip.ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached) &&
                now - cached.CachedAtUnixSeconds <= CacheTtlSeconds)
            {
                return new ResolvedServerInfo(cached.RegionCode, cached.FallbackLabel, isGlobalAccelerator, LookupPending: false);
            }
        }

        var (region, fallback) = await FetchPtrThenGeoIpAsync(ip, cancellationToken);
        if (region is not null || fallback is not null)
        {
            SaveCacheEntry(key, region, fallback);
        }
        return new ResolvedServerInfo(region, fallback, isGlobalAccelerator, LookupPending: false);
    }

    /// <summary>
    /// 履歴再判定など向けに非同期で解決完了まで待機して返す。
    /// </summary>
    public Task<ResolvedServerInfo> ResolveAsync(IPAddress ip, AwsIpRanges awsRanges, CancellationToken cancellationToken = default) =>
        ResolveAsync(ip, awsRanges.FindRegion(ip), awsRanges.IsGlobalAcceleratorIp(ip), cancellationToken);

    private async Task LookupAsync(IPAddress ip, string key)
    {
        string? region = null;
        string? fallback = null;

        try
        {
            (region, fallback) = await FetchPtrThenGeoIpAsync(ip, CancellationToken.None);
        }
        catch
        {
            // 無視してバックオフへ
        }

        var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (region is not null || fallback is not null)
        {
            SaveCacheEntry(key, region, fallback);
            lock (_gate)
            {
                if (_states.TryGetValue(key, out var state))
                {
                    state.Running = false;
                    state.Misses = 0;
                    state.NextRetryUnixSeconds = 0;
                }
            }
        }
        else
        {
            lock (_gate)
            {
                if (_states.TryGetValue(key, out var state))
                {
                    state.Running = false;
                    state.Misses++;
                    var wait = Math.Min(600L, 30L << Math.Min(state.Misses - 1, 5));
                    state.NextRetryUnixSeconds = finishedAt + wait;
                }
            }
        }
    }

    private async Task<(string? RegionCode, string? FallbackLabel)> FetchPtrThenGeoIpAsync(
        IPAddress ip,
        CancellationToken cancellationToken)
    {
        // Step A: EC2 PTR 逆引き DNS
        try
        {
            using var ptrCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ptrCts.CancelAfter(TimeSpan.FromSeconds(2));
            var hostEntry = await Dns.GetHostEntryAsync(ip.ToString(), ptrCts.Token);
            var ptrRegion = AwsIpRanges.ExtractRegionFromReverseDns(hostEntry.HostName);
            if (ptrRegion is not null)
            {
                return (ptrRegion, null);
            }
        }
        catch
        {
            // PTR なしは通常（54.115.x.x 等）のため次へ進む
        }

        // パブリック IPv4 以外は外部 GeoIP に送信しない
        if (!UdpPacketParser.IsPublicIpv4(ip))
        {
            return (null, null);
        }

        // Step B: HTTPS GeoIP 照会（平文 HTTP は使用しない）
        foreach (var template in HttpsGeoIpUrlTemplates)
        {
            try
            {
                using var geoCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                geoCts.CancelAfter(TimeSpan.FromSeconds(5));
                var url = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, ip);
                var json = await BoundedHttp.GetStringAsync(_httpClient, url, MaxGeoResponseBytes, geoCts.Token);
                var geo = GeoIpRegionMapper.ParseHttpsGeoJson(json);
                if (geo is not null)
                {
                    var label = !string.IsNullOrWhiteSpace(geo.City)
                        ? $"{geo.Country} / {geo.City}"
                        : geo.Country;
                    // Amazon 本社（United States / Seattle）等の WHOIS 登録情報しか返らない場合は採用せず次プロバイダを試す
                    if (geo.MappedAwsRegion is null && GeoIpRegionMapper.IsLikelyWhoisHqArtifact(label, estimatedPingMs: null))
                    {
                        continue;
                    }
                    return (geo.MappedAwsRegion, label);
                }
            }
            catch
            {
                // ミラー失敗・レート制限時は次の HTTPS エンドポイントへフォールバック
            }
        }

        return (null, null);
    }

    private void SaveCacheEntry(string key, string? region, string? fallback)
    {
        Dictionary<string, CachedGeoEntry> snapshot;
        lock (_gate)
        {
            _cache[key] = new CachedGeoEntry
            {
                RegionCode = region,
                FallbackLabel = fallback,
                CachedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            if (_cache.Count > MaxGeoCacheEntries)
            {
                var oldestKeys = _cache
                    .OrderBy(kv => kv.Value.CachedAtUnixSeconds)
                    .Take(_cache.Count - MaxGeoCacheEntries)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var oldKey in oldestKeys)
                {
                    _cache.Remove(oldKey);
                }
            }
            snapshot = new Dictionary<string, CachedGeoEntry>(_cache, StringComparer.Ordinal);
        }

        try
        {
            SafeFileIo.WriteAllTextAtomic(_cachePath, JsonSerializer.Serialize(snapshot, JsonOptions));
        }
        catch
        {
            // キャッシュ書込失敗は致命的ではないため無視
        }
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cachePath))
            {
                return;
            }
            var raw = SafeFileIo.ReadAllTextBounded(_cachePath, MaxGeoCacheBytes);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, CachedGeoEntry>>(raw);
            if (loaded is null)
            {
                return;
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_gate)
            {
                foreach (var kv in loaded)
                {
                    if (now - kv.Value.CachedAtUnixSeconds <= CacheTtlSeconds &&
                        !(kv.Value.RegionCode is null && GeoIpRegionMapper.IsLikelyWhoisHqArtifact(kv.Value.FallbackLabel, estimatedPingMs: null)))
                    {
                        _cache[kv.Key] = kv.Value;
                    }
                }
            }
        }
        catch
        {
            // キャッシュ破損時は空から開始
        }
    }
}
