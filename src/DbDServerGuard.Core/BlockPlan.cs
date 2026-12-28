namespace DbDServerGuard.Core;

/// <summary>
/// 適用予定の hosts ブロック計画。
/// </summary>
public sealed class BlockPlan
{
    public SortedSet<string> AllowedRegions { get; }

    private BlockPlan(SortedSet<string> allowedRegions)
    {
        AllowedRegions = allowedRegions;
    }

    /// <summary>
    /// 許可リージョンを正規化して計画を生成する。有効なリージョンが空なら null。
    /// </summary>
    public static BlockPlan? Create(IEnumerable<string> allowedRegions, RegionCatalog catalog)
    {
        var sanitized = catalog.SanitizeAllowed(allowedRegions);
        return sanitized.Count == 0 ? null : new BlockPlan(sanitized);
    }

    /// <summary>hosts ブロック本文を生成する。</summary>
    public string RenderHostsBlock(RegionCatalog catalog) => HostsBlockEngine.RenderBlock(AllowedRegions, catalog);
}

/// <param name="Hosts">管理ブロックの内容。管理ブロックがない場合と、hosts を読み取れない場合は null。</param>
/// <param name="HostsReadFailed">hosts を読み取れず、制限の有無が分からないか。</param>
public sealed record ObservedSystemState(
    HostsBlockState? Hosts,
    bool HostsReadFailed = false);

public enum ProtectionHealth
{
    Disabled,
    Active,
    Warning,

    /// <summary>hosts を読み取れず、制限中かどうか分からない。</summary>
    Unknown,
}

public enum ProtectionWarnReason
{
    None,
    HostsOutdated,
}

public sealed record ProtectionStatus(
    ProtectionHealth Health,
    ProtectionWarnReason WarnReason,
    SortedSet<string>? AllowedRegions);

/// <summary>
/// 観測された hosts の状態から現在の保護ステータスを判定する。
/// </summary>
public static class ProtectionEvaluator
{
    public static ProtectionStatus Evaluate(
        ObservedSystemState observed,
        RegionCatalog catalog)
    {
        if (observed.HostsReadFailed)
        {
            return new ProtectionStatus(
                ProtectionHealth.Unknown,
                ProtectionWarnReason.None,
                AllowedRegions: null);
        }

        if (observed.Hosts is null)
        {
            return new ProtectionStatus(
                ProtectionHealth.Disabled,
                ProtectionWarnReason.None,
                AllowedRegions: null);
        }

        var allowed = observed.Hosts.GetAllowedRegions(catalog);
        if (observed.Hosts.HasRedirectedEntries)
        {
            return new ProtectionStatus(
                ProtectionHealth.Warning,
                ProtectionWarnReason.HostsOutdated,
                allowed);
        }

        return new ProtectionStatus(
            ProtectionHealth.Active,
            ProtectionWarnReason.None,
            allowed);
    }
}
