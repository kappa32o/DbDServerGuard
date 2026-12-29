namespace DbDServerGuard.Core;

public enum DashboardTone
{
    Muted,
    Success,
    Warning,
    Danger,
}

public sealed record DashboardNodeState(string Subtitle, DashboardTone Tone);

public sealed record NetworkDashboardSnapshot(
    DashboardNodeState GameNode,
    DashboardNodeState HostsNode,
    DashboardNodeState ServerNode,
    DashboardTone Arrow1Tone,
    DashboardTone Arrow2Tone,
    string ServiceBadgeText,
    DashboardTone ServiceBadgeTone);

/// <summary>
/// 現在の保護状態・サービス稼働・ライブ接続から、トップ画面の簡易 NW ダッシュボード表示を組み立てる純粋ロジック。
/// </summary>
public static class NetworkDashboardBuilder
{
    public static NetworkDashboardSnapshot Build(
        bool serviceConnected,
        bool snifferRunning,
        string snifferBackend,
        bool isGameRunning,
        ProtectionStatus status,
        RegionCatalog catalog,
        string? connectionPhaseLabel = null,
        string? connectionRegionLabel = null,
        int? estimatedPingMs = null,
        bool isOutsideAllowed = false,
        bool isHighPing = false,
        bool isUnknownRegion = false)
    {
        // 1. DbD 本体ノード
        var gameNode = isGameRunning
            ? new DashboardNodeState(L.T("起動中"), DashboardTone.Success)
            : new DashboardNodeState(L.T("待機中"), DashboardTone.Muted);

        // 2. サービス＋監視バッジ
        string svcText;
        DashboardTone svcTone;
        if (!serviceConnected)
        {
            svcText = L.T("バックグラウンド機能: 未接続");
            svcTone = DashboardTone.Warning;
        }
        else if (snifferRunning)
        {
            svcText = L.F("バックグラウンド機能: 稼働中 · {0}監視", snifferBackend);
            svcTone = DashboardTone.Success;
        }
        else
        {
            svcText = L.T("バックグラウンド機能: 稼働中 · 監視停止");
            svcTone = DashboardTone.Warning;
        }

        // 3. hosts 案内ノード
        DashboardNodeState hostsNode;
        if (!serviceConnected)
        {
            hostsNode = new DashboardNodeState(L.T("確認不可"), DashboardTone.Muted);
        }
        else if (status.Health == ProtectionHealth.Unknown)
        {
            hostsNode = new DashboardNodeState(L.T("読取不可"), DashboardTone.Warning);
        }
        else if (status.Health == ProtectionHealth.Warning &&
                 status.WarnReason == ProtectionWarnReason.HostsOutdated)
        {
            hostsNode = new DashboardNodeState(L.T("要確認"), DashboardTone.Warning);
        }
        else if (status.AllowedRegions is { Count: > 0 } allowed &&
                 status.Health is ProtectionHealth.Active or ProtectionHealth.Warning)
        {
            var shortNames = L.Regions.Sort(allowed).Select(catalog.GetShortName).ToList();
            var label = shortNames.Count == 1
                ? L.F("ON · {0}のみ", shortNames[0])
                : L.F("ON · {0}他{1}", shortNames[0], shortNames.Count - 1);
            hostsNode = new DashboardNodeState(label, DashboardTone.Success);
        }
        else
        {
            hostsNode = new DashboardNodeState(L.T("OFF · 全地域"), DashboardTone.Muted);
        }

        // 4. 接続先サーバーノード
        DashboardNodeState serverNode;
        if (!serviceConnected)
        {
            serverNode = new DashboardNodeState(L.T("未セットアップ"), DashboardTone.Warning);
        }
        else if (string.IsNullOrWhiteSpace(connectionPhaseLabel))
        {
            serverNode = new DashboardNodeState(L.T("未接続"), DashboardTone.Muted);
        }
        else
        {
            var regionPart = string.IsNullOrWhiteSpace(connectionRegionLabel) ? L.T("確認中") : connectionRegionLabel;
            var pingSuffix = estimatedPingMs.HasValue ? $" {estimatedPingMs.Value}ms" : "";
            var text = $"{connectionPhaseLabel} · {regionPart}{pingSuffix}";
            var tone = (isOutsideAllowed || isHighPing)
                ? DashboardTone.Danger
                : isUnknownRegion
                    ? DashboardTone.Warning
                    : DashboardTone.Success;
            serverNode = new DashboardNodeState(text, tone);
        }

        var arrow1 = gameNode.Tone == DashboardTone.Success ? DashboardTone.Success : DashboardTone.Muted;
        var arrow2 = serverNode.Tone is DashboardTone.Danger or DashboardTone.Warning or DashboardTone.Success
            ? serverNode.Tone
            : hostsNode.Tone;

        return new NetworkDashboardSnapshot(
            gameNode,
            hostsNode,
            serverNode,
            arrow1,
            arrow2,
            svcText,
            svcTone);
    }
}
