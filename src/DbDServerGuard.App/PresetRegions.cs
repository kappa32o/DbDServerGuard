using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>ワンクリック切替、トレイ、起動確認で共通に使う地域の組。</summary>
internal static class PresetRegions
{
    public static IReadOnlyList<string> PrimaryOnly => Collect(L.Regions.Primary);
    public static IReadOnlyList<string> PrimaryAndBackup => Collect(L.Regions.Primary, L.Regions.Backup);

    private static IReadOnlyList<string> Collect(params string?[] codes) => codes.OfType<string>().ToList();
}
