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
                items.Add(new DiagnosticItemDto { Title = "hosts ファイル整合性", Passed = true, Detail = $"読み取り正常・管理外との競合行なし（{_hostsService.HostsPath}）" });
            }
            else
            {
                items.Add(new DiagnosticItemDto { Title = "hosts ファイル整合性", Passed = false, Detail = $"管理外の競合行が {conflicts.Count} 件あります: {string.Join(" / ", conflicts.Take(2))}" });
            }
        }
        catch (Exception ex)
        {
            items.Add(new DiagnosticItemDto { Title = "hosts ファイル整合性", Passed = false, Detail = $"読み取りに失敗しました: {ex.Message}" });
        }

        // 2. 現在のサーバー優先設定の状態
        var observed = _engine.Observe();
        var status = ProtectionEvaluator.Evaluate(observed, catalog);
        var prefersJapan = status.AllowedRegions is not null && status.AllowedRegions.Contains("ap-northeast-1");
        var statusDetail = status.Health switch
        {
            ProtectionHealth.Active => $"{(prefersJapan ? "日本サーバー優先 ON" : "指定リージョン優先 ON")}（優先: {string.Join(", ", (status.AllowedRegions ?? new SortedSet<string>()).Select(catalog.GetShortName))}）",
            ProtectionHealth.Disabled => "現在通常モードです（制限なし）",
            ProtectionHealth.Unknown => "hosts を読み取れないため、現在の設定を確認できません",
            _ => $"一部不整合があります（理由: {status.WarnReason}）",
        };
        items.Add(new DiagnosticItemDto { Title = "サーバー優先設定の状態", Passed = status.Health is ProtectionHealth.Active or ProtectionHealth.Disabled, Detail = statusDetail });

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
                items.Add(new DiagnosticItemDto { Title = $"許可リージョン解決確認（{allowedRegion.NameJa}）", Passed = ok, Detail = detail });
            }

            if (blockedRegion is not null)
            {
                var sampleHost = blockedRegion.Hosts.Last();
                var (ok, detail) = await ProbeDnsResolutionAsync(sampleHost, expectBlocked: true);
                items.Add(new DiagnosticItemDto { Title = $"ブロックリージョン解決確認（{blockedRegion.NameJa}）", Passed = ok, Detail = detail });
            }
        }
        else if (observed.HostsReadFailed)
        {
            items.Add(new DiagnosticItemDto { Title = "DNSブロック実測", Passed = false, Detail = "hosts を読み取れないため確認できません" });
        }
        else
        {
            items.Add(new DiagnosticItemDto { Title = "DNSブロック実測", Passed = true, Detail = "現在ブロック無効のためスキップ（有効化後に再診断してください）" });
        }

        // 4. AWS IP リストキャッシュ（接続サーバーの地域判定用）
        var aws = _engine.CurrentAwsRanges;
        items.Add(new DiagnosticItemDto
        {
            Title = "AWS IPリストキャッシュ（地域判定用）",
            Passed = aws.Count > 0,
            Detail = aws.Count > 0 ? $"{aws.Count} プレフィックス読込済み（作成日: {aws.CreateDate ?? "不明"}）" : "未取得（サービス起動時に自動取得します）",
        });

        // 5. パケット監視（リアルタイムサーバー検知）
        items.Add(new DiagnosticItemDto
        {
            Title = "試合サーバー監視（UDP 7777-7820）",
            Passed = snifferRunning,
            Detail = snifferRunning ? $"稼働中 [{snifferBackend}]（LocalSystem サービスでロビー／試合の接続先とPingを検知中）" : $"停止中 [{snifferBackend}]（{snifferError ?? "権限またはNIC未検出"}）",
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
                    ? (true, $"{host} → {list}（正常に 0.0.0.0 でブロック済み）")
                    : (false, $"{host} → {list}（0.0.0.0 になっていません。DNSキャッシュやセキュリティソフトを確認してください）");
            }

            return !isZero && addrs.Length > 0
                ? (true, $"{host} → {list}（正常に実IPへ解決）")
                : (false, $"{host} → {list}（許可リージョンがブロックされています）");
        }
        catch (SocketException ex) when (expectBlocked && ex.SocketErrorCode is SocketError.NoData or SocketError.HostNotFound)
        {
            return (true, $"{host} → 解決拒否（{ex.SocketErrorCode}：hosts の 0.0.0.0 指定により正常にブロック済み）");
        }
        catch (Exception ex)
        {
            return (false, $"{host} の名前解決でエラー: {ex.Message}");
        }
    }

    public static string FormatReport(IReadOnlyList<DiagnosticItemDto> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.AppendLine($"{(item.Passed ? "[OK]" : "[注意]")} {item.Title}");
            sb.AppendLine($"     {item.Detail}");
        }
        return sb.ToString().TrimEnd();
    }
}
