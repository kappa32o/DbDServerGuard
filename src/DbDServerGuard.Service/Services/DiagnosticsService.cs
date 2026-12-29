using System.Net;
using System.Net.Sockets;
using System.Text;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

public sealed record DiagnosticCheckItem(string Title, bool Passed, string Detail);

/// <summary>
/// hosts ブロックの実効性（OS の DNS 解決結果）、競合行、AWS リストキャッシュ、監視状態を一括診断する。
/// </summary>
public sealed class DiagnosticsService
{
    private readonly WindowsHostsService _hostsService;
    private readonly ProtectionEngine _engine;

    public DiagnosticsService(WindowsHostsService hostsService, ProtectionEngine engine)
    {
        _hostsService = hostsService;
        _engine = engine;
    }

    public async Task<List<DiagnosticItemDto>> RunAsync(
        RegionCatalog catalog,
        bool snifferRunning,
        string? snifferError,
        string snifferBackend = "ETW")
    {
        var items = new List<DiagnosticItemDto>();

        // 1. hosts ファイル読み取り＆競合チェック
        try
        {
            var hostsText = _hostsService.Read().Text;
            var conflicts = HostsBlockEngine.FindConflicts(hostsText, catalog.GetManagedHosts());
            if (conflicts.Count == 0)
            {
                items.Add(new DiagnosticItemDto { Title = L.T("hosts ファイル整合性"), Passed = true, Detail = L.F("読み取り正常・管理外との競合行なし（{0}）", _hostsService.HostsPath) });
            }
            else
            {
                items.Add(new DiagnosticItemDto { Title = L.T("hosts ファイル整合性"), Passed = false, Detail = L.F("管理外の競合行が {0} 件あります: {1}", conflicts.Count, string.Join(" / ", conflicts.Take(2))) });
            }
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItemDto { Title = L.T("hosts ファイル整合性"), Passed = false, Detail = L.F("読み取りに失敗しました: {0}", ex.Message) });
        }

        // 2. 現在のサーバー優先設定の状態
        var observed = _engine.Observe();
        var status = ProtectionEvaluator.Evaluate(observed, catalog);
        var prefersPrimary = status.AllowedRegions?.Any(L.Regions.IsPrimary) == true;
        var statusDetail = status.Health switch
        {
            ProtectionHealth.Active => L.F("{0}（優先: {1}）", (prefersPrimary ? L.T("%primaryCountry%サーバー優先 ON") : L.T("指定リージョン優先 ON")), string.Join(", ", L.Regions.Sort(status.AllowedRegions ?? new SortedSet<string>()).Select(catalog.GetShortName))),
            ProtectionHealth.Disabled => L.T("現在通常モードです（制限なし）"),
            ProtectionHealth.Unknown => L.T("hosts を読み取れないため、現在の設定を確認できません"),
            _ => L.F("一部不整合があります（理由: {0}）", status.WarnReason),
        };
        items.Add(new DiagnosticItemDto { Title = L.T("サーバー優先設定の状態"), Passed = status.Health is ProtectionHealth.Active or ProtectionHealth.Disabled, Detail = statusDetail });

        // 3. OS 名前解決の実測テスト（hosts が実際に効いているか）
        if (observed.Hosts is not null)
        {
            var allowed = observed.Hosts.GetAllowedRegions(catalog);
            var allowedRegion = catalog.Regions.FirstOrDefault(r => allowed.Contains(r.Code));
            var blockedRegion = catalog.Regions.FirstOrDefault(r => !allowed.Contains(r.Code));

            if (allowedRegion is not null)
            {
                var sampleHost = allowedRegion.Hosts.Last();
                var (ok, detail) = await ProbeDnsResolutionAsync(sampleHost, expectBlocked: false);
                items.Add(new DiagnosticItemDto { Title = L.F("許可リージョン解決確認（{0}）", L.T(allowedRegion.NameJa)), Passed = ok, Detail = detail });
            }

            if (blockedRegion is not null)
            {
                var sampleHost = blockedRegion.Hosts.Last();
                var (ok, detail) = await ProbeDnsResolutionAsync(sampleHost, expectBlocked: true);
                items.Add(new DiagnosticItemDto { Title = L.F("ブロックリージョン解決確認（{0}）", L.T(blockedRegion.NameJa)), Passed = ok, Detail = detail });
            }
        }
        else if (observed.HostsReadFailed)
        {
            items.Add(new DiagnosticItemDto { Title = L.T("DNSブロック実測"), Passed = false, Detail = L.T("hosts を読み取れないため確認できません") });
        }
        else
        {
            items.Add(new DiagnosticItemDto { Title = L.T("DNSブロック実測"), Passed = true, Detail = L.T("現在ブロック無効のためスキップ（有効化後に再診断してください）") });
        }

        // 4. AWS IP リストキャッシュ（接続サーバーの地域判定用）
        var aws = _engine.CurrentAwsRanges;
        items.Add(new DiagnosticItemDto
        {
            Title = L.T("AWS IPリストキャッシュ（地域判定用）"),
            Passed = aws.Count > 0,
            Detail = aws.Count > 0 ? L.F("{0} プレフィックス読込済み（作成日: {1}）", aws.Count, aws.CreateDate ?? L.T("不明")) : L.T("未取得（サービス起動時に自動取得します）"),
        });

        // 5. パケット監視（リアルタイムサーバー検知）
        items.Add(new DiagnosticItemDto
        {
            Title = L.T("試合サーバー監視（UDP 7777-7820）"),
            Passed = snifferRunning,
            Detail = snifferRunning ? L.F("稼働中 [{0}]（LocalSystem サービスでロビー／試合の接続先とPingを検知中）", snifferBackend) : L.F("停止中 [{0}]（{1}）", snifferBackend, snifferError ?? L.T("権限またはNIC未検出")),
        });

        return items;
    }

    private static async Task<(bool Ok, string Detail)> ProbeDnsResolutionAsync(string host, bool expectBlocked)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var addrs = await Dns.GetHostAddressesAsync(host, cts.Token);
            var list = string.Join(", ", addrs.Select(a => a.ToString()));
            var isZero = addrs.Any(a => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any));

            if (expectBlocked)
            {
                return isZero
                    ? (true, L.F("{0} → {1}（正常に 0.0.0.0 でブロック済み）", host, list))
                    : (false, L.F("{0} → {1}（0.0.0.0 になっていません。DNSキャッシュやセキュリティソフトを確認してください）", host, list));
            }

            return !isZero && addrs.Length > 0
                ? (true, L.F("{0} → {1}（正常に実IPへ解決）", host, list))
                : (false, L.F("{0} → {1}（許可リージョンがブロックされています）", host, list));
        }
        catch (SocketException ex) when (expectBlocked && ex.SocketErrorCode is SocketError.NoData or SocketError.HostNotFound)
        {
            return (true, L.F("{0} → 解決拒否（{1}：hosts の 0.0.0.0 指定により正常にブロック済み）", host, ex.SocketErrorCode));
        }
        catch (Exception ex)
        {
            return (false, L.F("{0} の名前解決でエラー: {1}", host, ex.Message));
        }
    }

    public static string FormatReport(IReadOnlyList<DiagnosticItemDto> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.AppendLine($"{(item.Passed ? "[OK]" : L.T("[注意]"))} {item.Title}");
            sb.AppendLine($"     {item.Detail}");
        }
        return sb.ToString().TrimEnd();
    }
}
