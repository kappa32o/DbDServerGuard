using System.Text.Json;

namespace DbDServerGuard.Core;

public sealed record GeoIpLocation(
    string CountryCode,
    string Country,
    string RegionName,
    string City,
    string? MappedAwsRegion);

/// <summary>
/// GeoIP（ip-api.com）の応答を解析し、DbD が使用する AWS リージョンコードへマッピングする。
/// AWS ip-ranges.json で region="GLOBAL" 扱いになる EC2 プール（例: 54.115.0.0/16）の補完に使用する。
/// </summary>
public static class GeoIpRegionMapper
{
    private const int MaxGeoFieldLength = 64;

    public static GeoIpLocation? ParseIpApiJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("status", out var statusElem) ||
                !string.Equals(statusElem.GetString(), "success", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var countryCode = SanitizeField(ReadStringProp(root, "countryCode"), 8);
            var country = SanitizeField(ReadStringProp(root, "country"), MaxGeoFieldLength);
            var regionName = SanitizeField(ReadStringProp(root, "regionName"), MaxGeoFieldLength);
            var city = SanitizeField(ReadStringProp(root, "city"), MaxGeoFieldLength);

            if (string.IsNullOrWhiteSpace(countryCode))
            {
                return null;
            }

            var mapped = MapToAwsRegion(countryCode, regionName, city);
            return new GeoIpLocation(countryCode.ToUpperInvariant(), country, regionName, city, mapped);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// HTTPS GeoIP API（freeipapi.com / ipwho.is / get.geojs.io / ip-api 互換形式）の JSON 応答を解析する。
    /// </summary>
    public static GeoIpLocation? ParseHttpsGeoJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // ipwho.is の失敗応答: {"success": false, ...}
            if (root.TryGetProperty("success", out var successElem) &&
                successElem.ValueKind == JsonValueKind.False)
            {
                return null;
            }

            // ip-api 互換の失敗応答: {"status": "fail", ...}
            if (root.TryGetProperty("status", out var statusElem) &&
                statusElem.ValueKind == JsonValueKind.String &&
                !string.Equals(statusElem.GetString(), "success", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var countryCode = SanitizeField(
                ReadStringProp(root, "country_code") ?? ReadStringProp(root, "countryCode"),
                8);
            if (string.IsNullOrWhiteSpace(countryCode) || countryCode.Length != 2 || !countryCode.All(char.IsAsciiLetter))
            {
                return null;
            }

            var country = SanitizeField(
                ReadStringProp(root, "country") ?? ReadStringProp(root, "countryName"),
                MaxGeoFieldLength);
            var regionName = SanitizeField(
                ReadStringProp(root, "region") ?? ReadStringProp(root, "regionName"),
                MaxGeoFieldLength);
            var city = SanitizeField(
                ReadStringProp(root, "city") ?? ReadStringProp(root, "cityName"),
                MaxGeoFieldLength);

            var mapped = MapToAwsRegion(countryCode, regionName, city);
            return new GeoIpLocation(countryCode.ToUpperInvariant(), country, regionName, city, mapped);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadStringProp(JsonElement root, string name) =>
        root.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String
            ? elem.GetString()
            : null;

    private static string SanitizeField(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }
        var cleaned = new string(value.Trim().Where(c => !char.IsControl(c)).ToArray());
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    public static string? MapToAwsRegion(string? countryCode, string? regionName, string? city)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return null;
        }

        var cc = countryCode.Trim().ToUpperInvariant();
        var rn = (regionName ?? string.Empty).Trim().ToLowerInvariant();
        var ct = (city ?? string.Empty).Trim().ToLowerInvariant();

        return cc switch
        {
            "JP" => "ap-northeast-1",
            "KR" => "ap-northeast-2",
            "HK" => "ap-east-1",
            "SG" => "ap-southeast-1",
            "IN" => "ap-south-1",
            "AU" => "ap-southeast-2",
            "GB" => "eu-west-2",
            "IE" => "eu-west-1",
            "DE" => "eu-central-1",
            "CA" => "ca-central-1",
            "BR" => "sa-east-1",
            "US" => MapUsRegion(rn, ct),
            _ => null,
        };
    }

    private static string? MapUsRegion(string regionNameLower, string cityLower)
    {
        if (regionNameLower.Contains("virginia") || cityLower.Contains("ashburn")) return "us-east-1";
        if (regionNameLower.Contains("ohio") || cityLower.Contains("columbus") || cityLower.Contains("dublin")) return "us-east-2";
        if (regionNameLower.Contains("california") || cityLower.Contains("san jose") || cityLower.Contains("san francisco")) return "us-west-1";
        if (regionNameLower.Contains("oregon") || cityLower.Contains("boardman") || cityLower.Contains("portland")) return "us-west-2";
        return null;
    }

    private static readonly string[] DistantCountriesFromJapan =
    {
        "United States",
        "Canada",
        "Brazil",
        "United Kingdom",
        "Germany",
        "Ireland",
        "France",
        "Australia",
    };

    /// <summary>
    /// AWS 共有プール（54.115.x.x 等）に対する GeoIP の WHOIS 本社誤判定（Amazon 本社 Seattle 等）や、
    /// 実測 Ping と物理的に矛盾する遠方国ラベルを検知する。
    /// </summary>
    public static bool IsLikelyWhoisHqArtifact(
        string? fallbackLocationLabel, int? estimatedPingMs, bool isNearJapanOrKorea = true)
    {
        if (string.IsNullOrWhiteSpace(fallbackLocationLabel))
        {
            return false;
        }

        var trimmed = fallbackLocationLabel.Trim();

        // DbD の AWS リージョンにシアトルは存在しない（us-west-2 はオレゴン）。
        // 低 Ping または未計測で "United States / Seattle" が返るのは Amazon 本社の WHOIS 登録情報。
        if (trimmed.Contains("Seattle", StringComparison.OrdinalIgnoreCase) &&
            trimmed.Contains("United States", StringComparison.OrdinalIgnoreCase) &&
            (!estimatedPingMs.HasValue || estimatedPingMs.Value < 70))
        {
            return true;
        }

        // 日本から欧米・豪州・南米へは光ファイバーの物理距離上 65ms 未満になり得ない
        // （欧米などに住む利用者には当てはまらない）
        if (isNearJapanOrKorea &&
            estimatedPingMs.HasValue && estimatedPingMs.Value < 65 &&
            DistantCountriesFromJapan.Any(c => trimmed.StartsWith(c, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// AWS GLOBAL プール等で優先地域と誤判定されたサーバーや不明サーバーについて、
    /// ゲーム上の Ping が閾値以上の場合は予備の地域へ補正する（日本優先なら 東京 → ソウル）。
    /// すでにほかの海外リージョンと確定している場合はそのまま維持する。
    ///
    /// 韓国優先のときは逆向きも補正する。共有プールの IP はソウルにあっても GeoIP で日本と出ることがあり、
    /// そのままではソウルの試合を海外サーバーと誤って警告するため、GeoIP だけが根拠で Ping が閾値未満なら
    /// ソウルとみなす。AWS の公式情報で東京と分かった場合は補正しない。
    /// </summary>
    /// <param name="regions">優先地域の組。省略時は日本優先。東京とソウル以外の組では補正しない。</param>
    /// <param name="isGeoIpEstimate">検出した地域の根拠が GeoIP だけか。</param>
    /// <param name="canDistinguishByPing">計測した Ping で両地域を見分けられる回線か。</param>
    public static (string? RegionCode, bool CorrectedByPing) ApplyPingRegionCorrection(
        string? detectedRegionCode,
        int? gamePingMs,
        int highPingThresholdMs,
        RegionPreference? regions = null,
        bool isGeoIpEstimate = false,
        bool canDistinguishByPing = true)
    {
        regions ??= RegionPreference.JapanFirst;
        if (!regions.CanIdentifyBackupByPing)
        {
            return (detectedRegionCode, false);
        }

        if (gamePingMs.HasValue &&
            gamePingMs.Value >= highPingThresholdMs &&
            (string.IsNullOrWhiteSpace(detectedRegionCode) ||
             regions.IsPrimary(detectedRegionCode)))
        {
            return (regions.Backup, true);
        }

        if (regions == RegionPreference.KoreaFirst &&
            isGeoIpEstimate &&
            canDistinguishByPing &&
            gamePingMs < highPingThresholdMs &&
            regions.IsBackup(detectedRegionCode))
        {
            return (regions.Primary, true);
        }

        return (detectedRegionCode, false);
    }
}
