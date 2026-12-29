using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbDServerGuard.Core;

/// <summary>
/// 選択可能なAWSリージョン定義。
/// </summary>
public sealed class RegionEntry
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("nameJa")]
    public string NameJa { get; set; } = string.Empty;

    [JsonPropertyName("group")]
    public string Group { get; set; } = string.Empty;

    [JsonPropertyName("hosts")]
    public List<string> Hosts { get; set; } = new();
}

/// <summary>
/// DbDが利用しないため常時ブロック対象とするリージョン定義。
/// </summary>
public sealed class AlwaysBlockedEntry
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = string.Empty;

    [JsonPropertyName("hosts")]
    public List<string> Hosts { get; set; } = new();
}

/// <summary>
/// 外部JSON（regions.json）から読み込むリージョンカタログ。
/// </summary>
public sealed class RegionCatalog
{
    private const string BuiltInResourceName = "regions.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    [JsonPropertyName("regions")]
    public List<RegionEntry> Regions { get; set; } = new();

    [JsonPropertyName("alwaysBlocked")]
    public List<AlwaysBlockedEntry> AlwaysBlocked { get; set; } = new();

    private const int MaxRegionsFileBytes = 512 * 1024;

    private static readonly string[] AllowedHostSuffixes =
    {
        ".amazonaws.com",
        ".amazonaws.com.cn",
        ".api.aws",
    };

    /// <summary>
    /// JSONファイルからカタログを読み込む。
    /// </summary>
    public static RegionCatalog LoadFromFile(string path)
    {
        var json = SafeFileIo.ReadAllTextBounded(path, MaxRegionsFileBytes);
        return Parse(json);
    }

    /// <summary>
    /// JSONファイルを読み込む。読み込めない場合は内蔵の定義を使い、理由を Error に入れて返す。
    /// ユーザーが編集したファイルを失わないよう、壊れたファイルは書き換えない。
    /// </summary>
    public static (RegionCatalog Catalog, string? Error) LoadOrBuiltIn(string path)
    {
        try
        {
            return (LoadFromFile(path), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return (LoadBuiltIn(), ex.Message);
        }
    }

    private static readonly Lazy<RegionCatalog> BuiltIn = new(LoadBuiltIn);

    /// <summary>内蔵の定義から、訳す前の地域名を返す。定義にないコードは null。</summary>
    public static string? GetBuiltInSourceName(string? regionCode) =>
        BuiltIn.Value.Regions.FirstOrDefault(r => string.Equals(r.Code, regionCode, StringComparison.OrdinalIgnoreCase))?.NameJa;

    private static RegionCatalog LoadBuiltIn()
    {
        using var stream = typeof(RegionCatalog).Assembly.GetManifestResourceStream(BuiltInResourceName)
            ?? throw new InvalidOperationException(L.T("内蔵のリージョン定義が見つかりません。"));
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// JSON文字列からカタログをパースする。
    /// </summary>
    public static RegionCatalog Parse(string json)
    {
        var catalog = JsonSerializer.Deserialize<RegionCatalog>(json, JsonOptions)
            ?? throw new InvalidDataException(L.T("regions.json の解析に失敗しました。"));

        if (catalog.Regions is null || catalog.Regions.Count == 0)
        {
            throw new InvalidDataException(L.T("regions.json に有効なリージョンが定義されていません。"));
        }

        // JSON に null があると、型の宣言にかかわらず null が入る
        var isValid = catalog.AlwaysBlocked is not null &&
            catalog.Regions.All(r => r is not null && r.NameJa is not null && r.Group is not null && HasCodeAndHosts(r.Code, r.Hosts)) &&
            catalog.AlwaysBlocked.All(r => r is not null && HasCodeAndHosts(r.Code, r.Hosts));
        if (!isValid)
        {
            throw new InvalidDataException(L.T("regions.json に、code・nameJa・group・hosts のどれかが正しくない項目があります。"));
        }

        return catalog;
    }

    private static bool HasCodeAndHosts(string? code, List<string>? hosts) =>
        IsValidRegionCode(code) &&
        hosts is { Count: > 0 } &&
        hosts.All(IsValidAllowedHost);

    /// <summary>リージョンコードが安全な英数字・ハイフン形式かを検証する。</summary>
    public static bool IsValidRegionCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 32)
        {
            return false;
        }
        if (!char.IsAsciiLetterOrDigit(code[0]) || !char.IsAsciiLetterOrDigit(code[^1]))
        {
            return false;
        }
        return code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    /// <summary>
    /// hosts ファイルへ安全に書き込める AWS / GameLift ホスト名かを検証する。
    /// 改行・空白・コメント記号・対象外ドメインの注入を拒否する。
    /// </summary>
    public static bool IsValidAllowedHost(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > 253)
        {
            return false;
        }
        if (host != host.Trim())
        {
            return false;
        }

        foreach (var c in host)
        {
            if (c <= 0x20 || c >= 0x7F)
            {
                return false;
            }
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
            {
                return false;
            }
        }

        var labels = host.Split('.');
        if (labels.Length < 3)
        {
            return false;
        }
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }
        }

        return AllowedHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// カタログに存在するリージョンコードのみを抽出・正規化する。
    /// </summary>
    public SortedSet<string> SanitizeAllowed(IEnumerable<string> codes)
    {
        var known = Regions.Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in codes)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }
            var code = raw.Trim();
            if (known.Contains(code))
            {
                var exact = Regions.First(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase)).Code;
                result.Add(exact);
            }
        }
        return result;
    }

    /// <summary>
    /// 本ツールが管理対象とする全ホスト名（小文字）を返す。
    /// </summary>
    public HashSet<string> GetManagedHosts()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Regions)
        {
            foreach (var h in r.Hosts)
            {
                set.Add(h.Trim().ToLowerInvariant());
            }
        }
        foreach (var r in AlwaysBlocked)
        {
            foreach (var h in r.Hosts)
            {
                set.Add(h.Trim().ToLowerInvariant());
            }
        }
        return set;
    }

    /// <summary>
    /// リージョンコードから、表示言語での名前とコードを取得する。
    /// </summary>
    public string GetDisplayName(string? regionCode)
    {
        if (string.IsNullOrWhiteSpace(regionCode))
        {
            return L.T("不明");
        }
        var found = Regions.FirstOrDefault(r => string.Equals(r.Code, regionCode, StringComparison.OrdinalIgnoreCase));
        return found is not null ? $"{L.T(found.NameJa)} ({found.Code})" : regionCode;
    }

    /// <summary>
    /// リージョンコードから、表示言語での短い名前のみを取得する。
    /// </summary>
    public string GetShortName(string? regionCode)
    {
        if (string.IsNullOrWhiteSpace(regionCode))
        {
            return L.T("不明");
        }
        var found = Regions.FirstOrDefault(r => string.Equals(r.Code, regionCode, StringComparison.OrdinalIgnoreCase));
        return found is not null ? L.T(found.NameJa) : regionCode;
    }
}
