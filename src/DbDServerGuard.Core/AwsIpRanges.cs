using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbDServerGuard.Core;

/// <summary>
/// AWS公式 ip-ranges.json を解析し、IP→リージョン最長一致検索と Global Accelerator 判定を行う。
/// </summary>
public sealed class AwsIpRanges
{
    public const string OfficialUrl = "https://ip-ranges.amazonaws.com/ip-ranges.json";

    private sealed class PrefixEntry
    {
        public uint Network { get; init; }
        public byte PrefixLength { get; init; }
        public string Region { get; init; } = string.Empty;
        public bool IsGlobalAccelerator { get; set; }
    }

    private sealed class RawDocument
    {
        [JsonPropertyName("createDate")]
        public string? CreateDate { get; set; }

        [JsonPropertyName("prefixes")]
        public List<RawPrefix>? Prefixes { get; set; }
    }

    private sealed class RawPrefix
    {
        [JsonPropertyName("ip_prefix")]
        public string? IpPrefix { get; set; }

        [JsonPropertyName("region")]
        public string? Region { get; set; }

        [JsonPropertyName("service")]
        public string? Service { get; set; }
    }

    private readonly List<PrefixEntry> _prefixes;

    public string? CreateDate { get; }
    public int Count => _prefixes.Count;

    private AwsIpRanges(List<PrefixEntry> prefixes, string? createDate)
    {
        _prefixes = prefixes;
        CreateDate = createDate;
    }

    public static AwsIpRanges Empty { get; } = new(new List<PrefixEntry>(), null);

    /// <summary>
    /// ip-ranges.json の本文をパースする。
    /// </summary>
    public static AwsIpRanges Parse(string json)
    {
        var doc = JsonSerializer.Deserialize<RawDocument>(json)
            ?? throw new InvalidDataException(L.T("AWS ip-ranges.json の解析に失敗しました。"));

        if (doc.Prefixes is null || doc.Prefixes.Count == 0)
        {
            throw new InvalidDataException(L.T("AWS ip-ranges.json に IPv4 プレフィックスが含まれていません。"));
        }

        var map = new Dictionary<(uint Net, byte Len, string Region), PrefixEntry>();
        foreach (var raw in doc.Prefixes)
        {
            if (string.IsNullOrWhiteSpace(raw.IpPrefix) || string.IsNullOrWhiteSpace(raw.Region))
            {
                continue;
            }
            if (!TryParseCidr(raw.IpPrefix, out var net, out var len))
            {
                continue;
            }

            var isGa = string.Equals(raw.Service, "GLOBALACCELERATOR", StringComparison.OrdinalIgnoreCase);
            var key = (net, len, raw.Region);

            if (map.TryGetValue(key, out var existing))
            {
                existing.IsGlobalAccelerator |= isGa;
            }
            else
            {
                map[key] = new PrefixEntry
                {
                    Network = net,
                    PrefixLength = len,
                    Region = raw.Region,
                    IsGlobalAccelerator = isGa,
                };
            }
        }

        if (map.Count == 0)
        {
            throw new InvalidDataException(L.T("有効な IPv4 プレフィックスが見つかりませんでした。"));
        }

        var list = map.Values
            .OrderBy(p => p.Network)
            .ThenBy(p => p.PrefixLength)
            .ThenBy(p => p.Region, StringComparer.Ordinal)
            .ToList();

        return new AwsIpRanges(list, doc.CreateDate);
    }

    /// <summary>
    /// IPv4アドレスが属するAWSリージョンを最長一致で検索する（GLOBALは除外）。
    /// </summary>
    public string? FindRegion(IPAddress ip)
    {
        if (!TryToUInt32(ip, out var value))
        {
            return null;
        }

        PrefixEntry? best = null;
        foreach (var p in _prefixes)
        {
            if (string.Equals(p.Region, "GLOBAL", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if ((value & BuildMask(p.PrefixLength)) == p.Network)
            {
                if (best is null || p.PrefixLength > best.PrefixLength)
                {
                    best = p;
                }
            }
        }
        return best?.Region;
    }

    /// <summary>
    /// IPv4アドレスが AWS Global Accelerator のレンジに含まれるかを判定する。
    /// </summary>
    public bool IsGlobalAcceleratorIp(IPAddress ip)
    {
        if (!TryToUInt32(ip, out var value))
        {
            return false;
        }

        foreach (var p in _prefixes)
        {
            if (p.IsGlobalAccelerator && (value & BuildMask(p.PrefixLength)) == p.Network)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// EC2逆引きDNS名（例: ec2-3-120-1-2.ap-northeast-1.compute.amazonaws.com）からリージョン名を抽出する。
    /// </summary>
    public static string? ExtractRegionFromReverseDns(string? hostName)
    {
        if (string.IsNullOrWhiteSpace(hostName))
        {
            return null;
        }

        var normalized = hostName.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.EndsWith(".compute-1.amazonaws.com", StringComparison.Ordinal))
        {
            return "us-east-1";
        }

        const string suffix = ".compute.amazonaws.com";
        if (!normalized.EndsWith(suffix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = normalized[..^suffix.Length];
        var lastDot = rest.LastIndexOf('.');
        var region = lastDot >= 0 ? rest[(lastDot + 1)..] : rest;
        var parts = region.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[^1].All(char.IsAsciiDigit))
        {
            return region;
        }
        return null;
    }

    private const int MaxAwsRangesBytes = 16 * 1024 * 1024;
    private const int MaxEtagBytes = 1024;

    /// <summary>
    /// キャッシュ済みファイルを読み込む（存在しないか破損時は null）。
    /// </summary>
    public static AwsIpRanges? TryLoadCached(string cachePath)
    {
        try
        {
            if (!File.Exists(cachePath))
            {
                return null;
            }
            string json;
            lock (CacheFileGate)
            {
                json = SafeFileIo.ReadAllTextBounded(cachePath, MaxAwsRangesBytes);
            }
            return Parse(json);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// キャッシュファイルの読み書きを直列化する。
    /// サービス起動時の更新と画面からの更新が重なると、同じファイルの置き換えが衝突して片方が失敗するため。
    /// </summary>
    private static readonly object CacheFileGate = new();

    /// <summary>
    /// ETagを使った条件付きGETで AWS ip-ranges.json を更新し、オフライン時はキャッシュへフォールバックする。
    /// </summary>
    public static async Task<AwsIpRanges> RefreshAsync(
        HttpClient httpClient,
        string cachePath,
        CancellationToken cancellationToken = default)
    {
        var etagPath = cachePath + ".etag";
        var cached = TryLoadCached(cachePath);
        string? etag = null;
        if (cached is not null && File.Exists(etagPath))
        {
            try
            {
                lock (CacheFileGate)
                {
                    etag = SafeFileIo.ReadAllTextBounded(etagPath, MaxEtagBytes).Trim();
                }
            }
            catch
            {
                etag = null;
            }
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, OfficialUrl);
            if (!string.IsNullOrWhiteSpace(etag) && EntityTagHeaderValue.TryParse(etag, out var parsedEtag))
            {
                req.Headers.IfNoneMatch.Add(parsedEtag);
            }

            using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (resp.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                return cached;
            }

            resp.EnsureSuccessStatusCode();
            var body = await BoundedHttp.ReadStringAsync(resp, MaxAwsRangesBytes, cancellationToken);
            var parsed = Parse(body);

            var newEtag = resp.Headers.ETag?.ToString();
            lock (CacheFileGate)
            {
                SafeFileIo.WriteAllTextAtomic(cachePath, body);
                if (!string.IsNullOrWhiteSpace(newEtag) && newEtag.Length <= MaxEtagBytes)
                {
                    SafeFileIo.WriteAllTextAtomic(etagPath, newEtag);
                }
            }

            return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (cached is not null)
            {
                return cached;
            }
            throw;
        }
    }

    public static bool TryParseCidr(string cidr, out uint network, out byte prefixLength)
    {
        network = 0;
        prefixLength = 0;
        var slash = cidr.IndexOf('/');
        if (slash <= 0 || slash == cidr.Length - 1)
        {
            return false;
        }
        if (!IPAddress.TryParse(cidr[..slash], out var ip) || !TryToUInt32(ip, out var raw))
        {
            return false;
        }
        if (!byte.TryParse(cidr[(slash + 1)..], out var len) || len > 32)
        {
            return false;
        }

        prefixLength = len;
        network = raw & BuildMask(len);
        return true;
    }

    private static uint BuildMask(byte prefixLength) =>
        prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);

    private static bool TryToUInt32(IPAddress ip, out uint value)
    {
        value = 0;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }
        var b = ip.GetAddressBytes();
        value = ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        return true;
    }

    private static IPAddress ToIpv4(uint value)
    {
        return new IPAddress(new[]
        {
            (byte)(value >> 24),
            (byte)(value >> 16),
            (byte)(value >> 8),
            (byte)value,
        });
    }
}
