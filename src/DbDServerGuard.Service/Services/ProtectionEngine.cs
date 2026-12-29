using System.Net.Http;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// hosts 適用・解除・DNSフラッシュ、および監視用 AWS IP リストの取得を一貫した順序で制御するオーケストレーター。
/// </summary>
public sealed class ProtectionEngine
{
    private readonly WindowsHostsService _hostsService;
    private readonly HttpClient _httpClient;
    private readonly string _awsCachePath;
    private readonly Func<LegacyFirewallCleanupResult> _cleanupLegacyFirewall;

    /// <summary>hosts の書き換えを 1 つずつ実行するためのロック。</summary>
    private readonly object _commitGate = new();
    private CancellationTokenSource? _pendingApply;

    public AwsIpRanges CurrentAwsRanges { get; private set; }

    public ProtectionEngine(
        WindowsHostsService hostsService,
        HttpClient httpClient,
        string awsCachePath,
        Func<LegacyFirewallCleanupResult>? cleanupLegacyFirewall = null)
    {
        _hostsService = hostsService;
        _httpClient = httpClient;
        _awsCachePath = awsCachePath;
        _cleanupLegacyFirewall = cleanupLegacyFirewall ?? LegacyFirewallCleanup.RemoveLegacyRules;
        CurrentAwsRanges = AwsIpRanges.TryLoadCached(awsCachePath) ?? AwsIpRanges.Empty;
    }

    public async Task<AwsIpRanges> RefreshAwsRangesAsync(CancellationToken cancellationToken = default)
    {
        var updated = await AwsIpRanges.RefreshAsync(_httpClient, _awsCachePath, cancellationToken);
        CurrentAwsRanges = updated;
        return updated;
    }

    public ObservedSystemState Observe()
    {
        HostsBlockState? hostsState = null;
        var hostsReadFailed = false;
        try
        {
            var decoded = _hostsService.Read();
            hostsState = HostsBlockEngine.ReadBlock(decoded.Text);
        }
        catch
        {
            // 「制限なし」と区別し、状態不明として扱う
            hostsReadFailed = true;
        }

        return new ObservedSystemState(hostsState, hostsReadFailed);
    }

    /// <summary>
    /// hosts ブロック計画を適用し、DNS キャッシュをフラッシュする。
    /// 待機中に解除や別の適用が行われた場合は、何も変更せず OperationCanceledException を投げる。
    /// </summary>
    public Task ApplyAsync(
        BlockPlan plan,
        RegionCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        var applyToken = BeginApply(cancellationToken);

        lock (_commitGate)
        {
            applyToken.ThrowIfCancellationRequested();
            _hostsService.SetBlock(plan.RenderHostsBlock(catalog), catalog);
            _hostsService.FlushDnsCache();
        }
        return Task.CompletedTask;
    }

    /// <summary>待機中の適用があれば取り消す。書き換えが始まっている適用には影響しない。</summary>
    public void CancelPendingApply() => Interlocked.Exchange(ref _pendingApply, null)?.Cancel();

    private CancellationToken BeginApply(CancellationToken cancellationToken)
    {
        var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Interlocked.Exchange(ref _pendingApply, current)?.Cancel();
        return current.Token;
    }

    /// <summary>
    /// hosts 制限を完全に解除し、旧バージョン由来の FW ルールが残っていれば併せて削除する。
    /// - FW サービス停止等で確認できなかった場合: 警告文字列を返しつつ解除を完了する。
    /// - 旧ルールを発見したのに削除できなかった場合: hosts 解除と DNS 消去を完了したうえで例外を上げる。
    /// </summary>
    public string? DisableAll(RegionCatalog catalog)
    {
        CancelPendingApply();
        lock (_commitGate)
        {
            Exception? hostsError = null;
            try
            {
                _hostsService.SetBlock(null, catalog);
            }
            catch (Exception ex)
            {
                hostsError = ex;
            }

            LegacyFirewallCleanupResult fwCleanup;
            try
            {
                fwCleanup = _cleanupLegacyFirewall();
            }
            catch (Exception ex)
            {
                fwCleanup = LegacyFirewallCleanupResult.DeleteFailed(ex.Message);
            }

            _hostsService.FlushDnsCache();

            if (hostsError is not null)
            {
                throw hostsError;
            }
            if (fwCleanup.Status == LegacyFirewallCleanupStatus.DeleteFailed)
            {
                throw new InvalidOperationException(
                    L.F("hosts の制限は解除しましたが、旧バージョン由来の FW ルールを削除できませんでした: {0}", fwCleanup.Message));
            }
            return fwCleanup.IsWarning ? fwCleanup.Message : null;
        }
    }

    /// <summary>
    /// hosts ファイルを Windows 初期状態にリセットし、旧バージョン由来の FW ルールも削除する。
    /// </summary>
    public string? ResetHostsToDefault()
    {
        CancelPendingApply();
        lock (_commitGate)
        {
            Exception? hostsError = null;
            try
            {
                _hostsService.ResetToDefault();
            }
            catch (Exception ex)
            {
                hostsError = ex;
            }

            LegacyFirewallCleanupResult fwCleanup;
            try
            {
                fwCleanup = _cleanupLegacyFirewall();
            }
            catch (Exception ex)
            {
                fwCleanup = LegacyFirewallCleanupResult.DeleteFailed(ex.Message);
            }

            _hostsService.FlushDnsCache();

            if (hostsError is not null)
            {
                throw hostsError;
            }
            if (fwCleanup.Status == LegacyFirewallCleanupStatus.DeleteFailed)
            {
                throw new InvalidOperationException(
                    L.F("hosts は初期化しましたが、旧バージョン由来の FW ルールを削除できませんでした: {0}", fwCleanup.Message));
            }
            return fwCleanup.IsWarning ? fwCleanup.Message : null;
        }
    }
}
