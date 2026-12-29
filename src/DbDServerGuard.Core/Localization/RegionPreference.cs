namespace DbDServerGuard.Core;

/// <summary>
/// 優先する地域と、過疎時に足す予備の地域（AWS リージョンコード）。決まっていなければ null。
/// </summary>
public sealed record RegionPreference(string? Primary, string? Backup)
{
    public const string Tokyo = "ap-northeast-1";
    public const string Seoul = "ap-northeast-2";

    public static RegionPreference JapanFirst { get; } = new(Tokyo, Seoul);
    public static RegionPreference KoreaFirst { get; } = new(Seoul, Tokyo);

    /// <summary>
    /// Ping から予備の地域を見分けてよい組か。
    /// 東京とソウルは共有 IP の地域情報が取り違えられやすく、互いの Ping の差で補正している。ほかの組では根拠がない。
    /// </summary>
    public bool CanIdentifyBackupByPing => this == JapanFirst || this == KoreaFirst;

    /// <summary>
    /// 利用者が日本か韓国の近くにいるとみなせるか。欧米などへの Ping は必ず大きいという前提が成り立つ。
    /// </summary>
    public bool IsNearJapanOrKorea => IsPrimary(Tokyo) || IsPrimary(Seoul);

    /// <summary>不正なコードを未設定に置き換える。</summary>
    public static RegionPreference Sanitize(string? primary, string? backup) => new(Clean(primary), Clean(backup));

    public bool IsPrimary(string? regionCode) =>
        Primary is not null && string.Equals(Primary, regionCode, StringComparison.OrdinalIgnoreCase);

    public bool IsBackup(string? regionCode) =>
        Backup is not null && string.Equals(Backup, regionCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>優先地域、予備地域、その他の順に並べる。</summary>
    public IEnumerable<string> Sort(IEnumerable<string> regionCodes) =>
        regionCodes.OrderBy(c => IsPrimary(c) ? 0 : IsBackup(c) ? 1 : 2);

    private static string? Clean(string? code) => RegionCatalog.IsValidRegionCode(code) ? code : null;
}
