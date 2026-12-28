using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbDServerGuard.Core;

public readonly record struct ServerTrafficSample(
    IPAddress ServerIp,
    ushort Port,
    int SentPackets,
    int ReceivedPackets,
    int? EstimatedPingMs = null);

public sealed class LiveServerConnection
{
    /// <summary>ロビー抜けと実際の試合を分ける継続秒数の閾値（4分）。</summary>
    public const long MatchAfterSeconds = 240;

    /// <summary>ロビー中オーバーレイを表示する最大継続秒数（試合移行後の誤表示防止）。</summary>
    public const long MaxLobbyOverlaySeconds = 150;

    /// <summary>マップロードによる一時無通信と判定する秒数（再開後は試合中とみなす）。</summary>
    public const long LoadingPauseSeconds = 4;

    /// <summary>サーバー応答が確認できた独立秒数の閾値（誤検知・ブロック済み通信を除外）。</summary>
    public const int ConnectedThresholdSeconds = 3;

    public IPAddress ServerIp { get; }
    public ushort Port { get; private set; }
    public long StartedUnixSeconds { get; }

    /// <summary>接続開始時点の許可リージョン。保護が無効または不明だった場合は null。</summary>
    public IReadOnlyList<string>? AllowedRegionsAtStart { get; }

    /// <summary>接続開始時点で、保護が有効かどうか分からなかったか。</summary>
    public bool IsProtectionUnknownAtStart { get; }

    public long LastSeenUnixSeconds { get; private set; }
    public long TotalSentPackets { get; private set; }
    public long TotalReceivedPackets { get; private set; }
    public int AnsweredSeconds { get; private set; }
    public int? EstimatedPingMs { get; private set; }

    /// <summary>マップロード中の一時無通信（4秒以上）のあとに通信再開したか。</summary>
    public bool PassedLoadingPause { get; private set; }

    public LiveServerConnection(
        IPAddress serverIp,
        ushort port,
        long nowUnixSeconds,
        IEnumerable<string>? allowedRegions = null,
        bool isProtectionUnknown = false)
    {
        ServerIp = serverIp;
        Port = port;
        AllowedRegionsAtStart = allowedRegions?.ToList();
        IsProtectionUnknownAtStart = isProtectionUnknown;
        StartedUnixSeconds = nowUnixSeconds;
        LastSeenUnixSeconds = nowUnixSeconds;
    }

    public void AddSample(long nowUnixSeconds, ServerTrafficSample sample)
    {
        // ロビー接続確立後に 4 秒以上の無通信を挟んで再開したらマップロード明け＝試合移行とみなす
        if (IsConnected && DurationSeconds >= 10 && (nowUnixSeconds - LastSeenUnixSeconds) >= LoadingPauseSeconds)
        {
            PassedLoadingPause = true;
        }

        Port = sample.Port;
        LastSeenUnixSeconds = nowUnixSeconds;
        TotalSentPackets += sample.SentPackets;
        TotalReceivedPackets += sample.ReceivedPackets;
        if (sample.ReceivedPackets > 0)
        {
            AnsweredSeconds++;
        }
        if (sample.EstimatedPingMs.HasValue)
        {
            EstimatedPingMs = sample.EstimatedPingMs;
        }
    }

    public long DurationSeconds => Math.Max(0, LastSeenUnixSeconds - StartedUnixSeconds);

    /// <summary>サーバーからの応答が継続して確認できているか（ロビー／試合接続中）。</summary>
    public bool IsConnected => AnsweredSeconds >= ConnectedThresholdSeconds;

    /// <summary>現在ロビー待機段階（試合開始前）とみなせるか。</summary>
    public bool IsLikelyLobby => IsConnected && !PassedLoadingPause && DurationSeconds < MaxLobbyOverlaySeconds;

    /// <summary>ロビー抜けではなく試合へ進んだ接続か。</summary>
    public bool IsMatch => IsConnected && DurationSeconds >= MatchAfterSeconds;
}

/// <summary>
/// 1秒単位のトラフィックサンプルから、現在接続中のサーバーと終了した接続を追跡する。
/// </summary>
public sealed class MatchTracker
{
    public const long EndAfterSilentSeconds = 30;
    public const long ShowCurrentWithinSeconds = 8;
    private const int MaxLiveConnections = 8;

    private readonly List<LiveServerConnection> _live = new();

    public List<LiveServerConnection> Tick(
        long nowUnixSeconds,
        IReadOnlyList<ServerTrafficSample> samples,
        IEnumerable<string>? allowedRegions = null,
        bool isProtectionUnknown = false)
    {
        foreach (var sample in samples)
        {
            if (sample.SentPackets + sample.ReceivedPackets <= 0)
            {
                continue;
            }

            var existing = _live.FirstOrDefault(c => c.ServerIp.Equals(sample.ServerIp));
            if (existing is not null)
            {
                existing.AddSample(nowUnixSeconds, sample);
            }
            else
            {
                var created = new LiveServerConnection(
                    sample.ServerIp, sample.Port, nowUnixSeconds, allowedRegions, isProtectionUnknown);
                created.AddSample(nowUnixSeconds, sample);
                _live.Add(created);
            }
        }

        var ended = new List<LiveServerConnection>();
        for (var i = _live.Count - 1; i >= 0; i--)
        {
            if (nowUnixSeconds - _live[i].LastSeenUnixSeconds > EndAfterSilentSeconds)
            {
                ended.Add(_live[i]);
                _live.RemoveAt(i);
            }
        }

        if (_live.Count > MaxLiveConnections)
        {
            _live.Sort((a, b) =>
            {
                var connCmp = b.IsConnected.CompareTo(a.IsConnected);
                return connCmp != 0 ? connCmp : b.LastSeenUnixSeconds.CompareTo(a.LastSeenUnixSeconds);
            });
            _live.RemoveRange(MaxLiveConnections, _live.Count - MaxLiveConnections);
        }

        return ended;
    }

    /// <summary>現在アクティブな最新接続（ロビーまたは試合）を返す。</summary>
    public LiveServerConnection? GetCurrent(long nowUnixSeconds)
    {
        return _live
            .Where(c => c.IsConnected && nowUnixSeconds - c.LastSeenUnixSeconds <= ShowCurrentWithinSeconds)
            .OrderByDescending(c => c.StartedUnixSeconds)
            .FirstOrDefault();
    }

    public List<LiveServerConnection> FinishAll()
    {
        var all = _live.ToList();
        _live.Clear();
        return all;
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MatchRegionCheck
{
    Allowed,
    OutsideAllowed,
    ProtectionOff,
    Unknown,
}

public sealed class MatchHistoryEntry
{
    public long StartedUnixSeconds { get; set; }
    public int DurationSeconds { get; set; }
    public string ServerIp { get; set; } = string.Empty;
    public string? RegionCode { get; set; }
    public int? EstimatedPingMs { get; set; }
    public bool IsGlobalAccelerator { get; set; }
    public MatchRegionCheck Check { get; set; }

    /// <summary>接続開始時点の許可リージョン。保護が無効または不明の場合と、この項目がない旧形式の履歴では null。</summary>
    public List<string>? AllowedRegions { get; set; }

    public static MatchHistoryEntry FromConnection(
        LiveServerConnection connection,
        string? regionCode,
        bool isGlobalAccelerator)
    {
        var allowed = connection.AllowedRegionsAtStart?.ToList();
        return new MatchHistoryEntry
        {
            StartedUnixSeconds = connection.StartedUnixSeconds,
            DurationSeconds = (int)connection.DurationSeconds,
            ServerIp = connection.ServerIp.ToString(),
            RegionCode = regionCode,
            EstimatedPingMs = connection.EstimatedPingMs,
            IsGlobalAccelerator = isGlobalAccelerator,
            AllowedRegions = allowed,
            Check = allowed is not null ? Judge(regionCode, allowed)
                : connection.IsProtectionUnknownAtStart ? MatchRegionCheck.Unknown
                : MatchRegionCheck.ProtectionOff,
        };
    }

    /// <summary>
    /// 後から判明したリージョンを反映した履歴を返す。
    /// 当時の許可リージョンが残っていない旧形式の履歴は、推測せず「判定不能」のままにする。
    /// </summary>
    public MatchHistoryEntry WithResolvedRegion(string regionCode, bool isGlobalAccelerator) => new()
    {
        StartedUnixSeconds = StartedUnixSeconds,
        DurationSeconds = DurationSeconds,
        ServerIp = ServerIp,
        RegionCode = regionCode,
        EstimatedPingMs = EstimatedPingMs,
        IsGlobalAccelerator = isGlobalAccelerator,
        AllowedRegions = AllowedRegions,
        Check = Check == MatchRegionCheck.Unknown && AllowedRegions is not null
            ? Judge(regionCode, AllowedRegions)
            : Check,
    };

    private static MatchRegionCheck Judge(string? regionCode, List<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(regionCode))
        {
            return MatchRegionCheck.Unknown;
        }
        return allowed.Contains(regionCode, StringComparer.OrdinalIgnoreCase)
            ? MatchRegionCheck.Allowed
            : MatchRegionCheck.OutsideAllowed;
    }
}

/// <summary>
/// ローカルに保存するマッチ履歴（直近100試合）。
/// </summary>
public sealed class MatchHistoryStore
{
    public const int MaxRecords = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public List<MatchHistoryEntry> Matches { get; set; } = new();

    public void Add(MatchHistoryEntry entry)
    {
        Matches.Add(entry);
        Matches = Matches
            .OrderByDescending(m => m.StartedUnixSeconds)
            .Take(MaxRecords)
            .ToList();
    }

    /// <summary>履歴を差し替える。待機中に履歴が消去されていた場合は何もせず false を返す。</summary>
    public bool Replace(MatchHistoryEntry current, MatchHistoryEntry updated)
    {
        var index = Matches.IndexOf(current);
        if (index < 0)
        {
            return false;
        }
        Matches = Matches.Select((m, i) => i == index ? updated : m).ToList();
        return true;
    }

    /// <summary>指定リージョン通りだった件数と判定可能総数を返す。</summary>
    public (int AllowedCount, int TotalDecided) GetSummary()
    {
        var allowed = 0;
        var total = 0;
        foreach (var m in Matches)
        {
            if (m.Check is MatchRegionCheck.Allowed or MatchRegionCheck.OutsideAllowed)
            {
                total++;
                if (m.Check == MatchRegionCheck.Allowed)
                {
                    allowed++;
                }
            }
        }
        return (allowed, total);
    }

    private const int MaxHistoryBytes = 2 * 1024 * 1024;

    public static MatchHistoryStore Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new MatchHistoryStore();
            }
            var json = SafeFileIo.ReadAllTextBounded(path, MaxHistoryBytes);
            return JsonSerializer.Deserialize<MatchHistoryStore>(json, JsonOptions) ?? new MatchHistoryStore();
        }
        catch
        {
            return new MatchHistoryStore();
        }
    }

    public void Save(string path)
    {
        SafeFileIo.WriteAllTextAtomic(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
