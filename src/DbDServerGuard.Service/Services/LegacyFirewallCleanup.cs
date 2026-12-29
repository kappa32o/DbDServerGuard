using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

public enum LegacyFirewallCleanupStatus
{
    /// <summary>FW 一覧を確認でき、旧ルールが 0 件またはすべて削除できた。</summary>
    Cleaned,

    /// <summary>Windows ファイアウォールサービスの停止等により一覧を確認できなかった（処理は続行し警告のみ返す）。</summary>
    Unavailable,

    /// <summary>旧 FW ルールを発見したが、削除に失敗した（処理の失敗として扱う）。</summary>
    DeleteFailed,
}

public sealed record LegacyFirewallCleanupResult(
    LegacyFirewallCleanupStatus Status,
    int RemovedCount,
    string? Message = null)
{
    public bool Succeeded => Status != LegacyFirewallCleanupStatus.DeleteFailed;
    public bool IsWarning => Status == LegacyFirewallCleanupStatus.Unavailable;

    public static LegacyFirewallCleanupResult Ok(int removedCount) =>
        new(LegacyFirewallCleanupStatus.Cleaned, removedCount);

    public static LegacyFirewallCleanupResult Unavailable(string reason) =>
        new(LegacyFirewallCleanupStatus.Unavailable, 0, reason);

    public static LegacyFirewallCleanupResult DeleteFailed(string reason) =>
        new(LegacyFirewallCleanupStatus.DeleteFailed, 0, reason);
}

/// <summary>
/// 旧バージョン（v1.0.0）の厳格モードで作成された Windows ファイアウォールルール
/// （グループ名: DbDServerGuard RegionLock）が残っていた場合のみ削除するクリーンアップ専用ヘルパー。
/// 新規ルールの作成機能は持たない。
/// </summary>
public static class LegacyFirewallCleanup
{
    public const string LegacyRuleGroup = "DbDServerGuard RegionLock";

    /// <summary>
    /// 旧厳格モードのファイアウォールルールが残っていればすべて削除する。
    /// - FW サービス停止等で一覧を確認できない場合: Unavailable（警告にとどめ、hosts 解除やセットアップを妨げない）
    /// - 旧ルールを発見したのに削除できない場合: DeleteFailed（失敗として上位へ伝える）
    /// </summary>
    public static LegacyFirewallCleanupResult RemoveLegacyRules()
    {
        dynamic rules;
        var targets = new List<string>();
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (policyType is null)
            {
                return LegacyFirewallCleanupResult.Unavailable(
                    L.T("Windows ファイアウォールの状態を確認できなかったため、旧 FW ルールの掃除をスキップしました。"));
            }

            dynamic policy = Activator.CreateInstance(policyType)!;
            rules = policy.Rules;

            foreach (dynamic rule in rules)
            {
                string? grouping = rule.Grouping;
                string? name = rule.Name;
                if (grouping == LegacyRuleGroup && !string.IsNullOrEmpty(name))
                {
                    targets.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            // Windows ファイアウォールサービス（mpssvc）停止・無効化等で一覧自体を参照できないケース
            return LegacyFirewallCleanupResult.Unavailable(
                L.F("Windows ファイアウォールの状態を確認できなかったため、旧 FW ルールの掃除をスキップしました（{0}）。", ex.Message));
        }

        if (targets.Count == 0)
        {
            return LegacyFirewallCleanupResult.Ok(0);
        }

        var removed = 0;
        var failures = new List<string>();
        foreach (var name in targets)
        {
            try
            {
                rules.Remove(name);
                removed++;
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.Message}");
            }
        }

        return failures.Count == 0
            ? LegacyFirewallCleanupResult.Ok(removed)
            : LegacyFirewallCleanupResult.DeleteFailed(
                L.F("旧 FW ルールの削除に一部失敗しました（成功 {0}/{1} 件: {2}）", removed, targets.Count, failures[0]));
    }
}
