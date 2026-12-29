using System.Net;
using DbDServerGuard.Core;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Service;

/// <summary>
/// 名前付きパイプ経由で受信したコマンドを厳密なホワイトリストで検証・実行するハンドラ。
/// 破壊的操作（hosts 初期リセット・regions.json 書き換え・サービス削除）は一切受け付けない。
/// </summary>
public sealed class IpcCommandHandler
{
    private const int MaxLookupIpsPerRequest = 200;

    private readonly ProtectionEngine _engine;
    private readonly DiagnosticsService _diagnosticsService;
    private readonly Func<List<TrafficTotal>> _readTraffic;
    private readonly Func<(bool IsRunning, string BackendName, string? LastError)> _getSnifferState;
    private readonly string _regionsJsonPath;

    private readonly object _catalogGate = new();
    private RegionCatalog _catalog;
    private DateTime _catalogLastWriteUtc;

    public IpcCommandHandler(
        ProtectionEngine engine,
        DiagnosticsService diagnosticsService,
        Func<List<TrafficTotal>> readTraffic,
        Func<(bool IsRunning, string BackendName, string? LastError)> getSnifferState,
        string regionsJsonPath)
    {
        _engine = engine;
        _diagnosticsService = diagnosticsService;
        _readTraffic = readTraffic;
        _getSnifferState = getSnifferState;
        _regionsJsonPath = regionsJsonPath;

        (_catalog, _catalogLastWriteUtc) = LoadCatalogFresh();
    }

    public async Task<IpcResponse> HandleAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            return IpcResponse.Fail(L.T("コマンドが指定されていません。"));
        }

        using var localization = L.UseScope(request.GetLocalization());
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return IpcResponse.Fail(L.T("コマンドが指定されていません。"));
        }

        try
        {
            return request.Command switch
            {
                IpcCommands.GetStatus => HandleGetStatus(),
                IpcCommands.Apply => await HandleApplyAsync(request, cancellationToken),
                IpcCommands.DisableAll => HandleDisableAll(),
                IpcCommands.ReadTrafficTotals => HandleReadTrafficTotals(),
                IpcCommands.RunDiagnostics => await HandleRunDiagnosticsAsync(),
                IpcCommands.RefreshAwsRanges => await HandleRefreshAwsRangesAsync(cancellationToken),
                IpcCommands.LookupAwsIps => HandleLookupAwsIps(request.IpAddresses),
                _ => IpcResponse.Fail(L.F("許可されていないコマンドです: {0}", request.Command)),
            };
        }
        catch (OperationCanceledException)
        {
            return IpcResponse.Fail(L.T("処理がキャンセルされました。"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return IpcResponse.Fail(ex.Message);
        }
        catch
        {
            // 内部の予期しない例外文（NullReferenceException 等）をそのまま外部へ返さない
            return IpcResponse.Fail(L.T("要求の処理中に内部エラーが発生しました。"));
        }
    }

    private IpcResponse HandleGetStatus()
    {
        var observed = _engine.Observe();
        var sniffer = _getSnifferState();
        var aws = _engine.CurrentAwsRanges;

        return new IpcResponse
        {
            Ok = true,
            ServiceVersion = IpcConstants.ServiceVersion,
            Status = new ServiceStatusDto
            {
                HasHostsBlock = observed.Hosts is not null,
                BlockedHosts = observed.Hosts?.BlockedHosts.ToList() ?? new List<string>(),
                HasRedirectedEntries = observed.Hosts?.HasRedirectedEntries ?? false,
                HostsReadFailed = observed.HostsReadFailed,
                SnifferRunning = sniffer.IsRunning,
                SnifferBackend = sniffer.BackendName,
                SnifferError = sniffer.LastError,
                AwsRangesCount = aws.Count,
                AwsRangesCreateDate = aws.CreateDate,
            },
        };
    }

    private async Task<IpcResponse> HandleApplyAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        var catalog = GetCurrentCatalog();
        if (request.AllowedRegions is null || request.AllowedRegions.Count == 0)
        {
            return IpcResponse.Fail(L.T("許可するリージョンが 1 つも指定されていません。"));
        }

        if (request.AllowedRegions.Any(string.IsNullOrWhiteSpace))
        {
            return IpcResponse.Fail(L.T("不正なリージョン指定が含まれています。"));
        }

        // リージョンコードはサービス側が信頼する regions.json でサニタイズする
        var plan = BlockPlan.Create(request.AllowedRegions, catalog);
        if (plan is null)
        {
            return IpcResponse.Fail(L.T("有効なリージョンコードが指定されていません。"));
        }

        await _engine.ApplyAsync(plan, catalog, cancellationToken).ConfigureAwait(false);

        var statusResp = HandleGetStatus();
        return new IpcResponse
        {
            Ok = true,
            ServiceVersion = IpcConstants.ServiceVersion,
            Status = statusResp.Status,
        };
    }

    private IpcResponse HandleDisableAll()
    {
        var catalog = GetCurrentCatalog();
        var warning = _engine.DisableAll(catalog);

        var statusResp = HandleGetStatus();
        return new IpcResponse
        {
            Ok = true,
            Warning = warning,
            ServiceVersion = IpcConstants.ServiceVersion,
            Status = statusResp.Status,
        };
    }

    private IpcResponse HandleReadTrafficTotals()
    {
        var totals = _readTraffic();
        var sniffer = _getSnifferState();
        var aws = _engine.CurrentAwsRanges;

        var dtos = new List<TrafficTotalDto>(totals.Count);
        foreach (var s in totals)
        {
            dtos.Add(new TrafficTotalDto
            {
                ServerIp = s.ServerIp.ToString(),
                Port = s.Port,
                StreamId = s.StreamId,
                SentPackets = s.SentPackets,
                ReceivedPackets = s.ReceivedPackets,
                EstimatedPingMs = s.EstimatedPingMs,
                AwsRegion = aws.FindRegion(s.ServerIp),
                IsGlobalAccelerator = aws.IsGlobalAcceleratorIp(s.ServerIp),
            });
        }

        return new IpcResponse
        {
            Ok = true,
            ServiceVersion = IpcConstants.ServiceVersion,
            TrafficBatch = new TrafficBatchDto
            {
                Totals = dtos,
                SnifferRunning = sniffer.IsRunning,
                SnifferBackend = sniffer.BackendName,
                SnifferError = sniffer.LastError,
            },
        };
    }

    private async Task<IpcResponse> HandleRunDiagnosticsAsync()
    {
        var catalog = GetCurrentCatalog();
        var sniffer = _getSnifferState();
        var items = await _diagnosticsService.RunAsync(
            catalog,
            sniffer.IsRunning,
            sniffer.LastError,
            sniffer.BackendName);

        return new IpcResponse
        {
            Ok = true,
            ServiceVersion = IpcConstants.ServiceVersion,
            Diagnostics = items,
        };
    }

    private async Task<IpcResponse> HandleRefreshAwsRangesAsync(CancellationToken cancellationToken)
    {
        var updated = await _engine.RefreshAwsRangesAsync(cancellationToken);
        return new IpcResponse
        {
            Ok = true,
            ServiceVersion = IpcConstants.ServiceVersion,
            AwsRanges = new AwsRangesSummaryDto
            {
                Count = updated.Count,
                CreateDate = updated.CreateDate,
            },
        };
    }

    private IpcResponse HandleLookupAwsIps(List<string>? ipAddresses)
    {
        var result = new Dictionary<string, AwsIpLookupDto>(StringComparer.Ordinal);
        if (ipAddresses is not null)
        {
            var aws = _engine.CurrentAwsRanges;
            foreach (var raw in ipAddresses.Take(MaxLookupIpsPerRequest))
            {
                if (!string.IsNullOrWhiteSpace(raw) && IPAddress.TryParse(raw, out var ip) && UdpPacketParser.IsPublicIpv4(ip))
                {
                    var key = ip.ToString();
                    result[key] = new AwsIpLookupDto
                    {
                        Region = aws.FindRegion(ip),
                        IsGlobalAccelerator = aws.IsGlobalAcceleratorIp(ip),
                    };
                }
            }
        }

        return new IpcResponse
        {
            Ok = true,
            ServiceVersion = IpcConstants.ServiceVersion,
            AwsIpLookups = result,
        };
    }

    private RegionCatalog GetCurrentCatalog()
    {
        lock (_catalogGate)
        {
            try
            {
                var currentWrite = File.Exists(_regionsJsonPath)
                    ? File.GetLastWriteTimeUtc(_regionsJsonPath)
                    : DateTime.MinValue;
                if (currentWrite != _catalogLastWriteUtc)
                {
                    (_catalog, _catalogLastWriteUtc) = LoadCatalogFresh();
                }
            }
            catch
            {
                // 既存の有効カタログを維持する
            }
            return _catalog;
        }
    }

    private (RegionCatalog Catalog, DateTime LastWriteUtc) LoadCatalogFresh()
    {
        var lastWrite = File.Exists(_regionsJsonPath)
            ? File.GetLastWriteTimeUtc(_regionsJsonPath)
            : DateTime.MinValue;
        var (catalog, _) = RegionCatalog.LoadOrBuiltIn(_regionsJsonPath);
        return (catalog, lastWrite);
    }
}
