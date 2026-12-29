namespace DbDServerGuard.Core;

public enum ServiceVersionComparison
{
    Match,
    ServiceOlder,
    ServiceNewer,
    Unknown,
}

/// <summary>
/// 通常権限 UI（DbDServerGuard.App）と LocalSystem サービス（DbDServerGuard.Service）間の
/// 名前付きパイプ IPC に関する定数と許可コマンド一覧。
/// </summary>
public static class IpcConstants
{
    public const string PipeName = "DbDServerGuard_Service_v1";
    public const string ServiceName = "DbDServerGuardService";
    public const string ServiceDisplayName = "DbDServerGuard Protection Service";
    public const string ServiceVersion = "1.1.0-svc7";
    public const int MaxMessageBytes = 64 * 1024;
    public const int DefaultTimeoutMs = 5_000;
    public const int ApplyTimeoutMs = 25_000;

    /// <summary>
    /// サービス応答のバージョンと期待値の新旧を比較する（形式: "major.minor.patch-svcN"）。
    /// 欠落・解析不能な場合は Unknown として扱う。
    /// </summary>
    public static ServiceVersionComparison CompareServiceVersion(string? actualVersion, string expectedVersion = ServiceVersion)
    {
        if (string.IsNullOrWhiteSpace(actualVersion))
        {
            return ServiceVersionComparison.Unknown;
        }

        var actualTrimmed = actualVersion.Trim();
        var expectedTrimmed = expectedVersion.Trim();
        if (string.Equals(actualTrimmed, expectedTrimmed, StringComparison.Ordinal))
        {
            return ServiceVersionComparison.Match;
        }

        if (!TryParseServiceVersion(actualTrimmed, out var actual) ||
            !TryParseServiceVersion(expectedTrimmed, out var expected))
        {
            return ServiceVersionComparison.Unknown;
        }

        var cmp = actual.CompareTo(expected);
        return cmp < 0
            ? ServiceVersionComparison.ServiceOlder
            : cmp > 0
                ? ServiceVersionComparison.ServiceNewer
                : ServiceVersionComparison.Match;
    }

    /// <summary>
    /// サービス応答のバージョンが期待値と食い違っているかを判定する。
    /// </summary>
    public static bool IsServiceVersionMismatch(string? actualVersion, string expectedVersion = ServiceVersion) =>
        CompareServiceVersion(actualVersion, expectedVersion) != ServiceVersionComparison.Match;

    private static bool TryParseServiceVersion(string value, out (int Major, int Minor, int Patch, int SvcRev) parsed)
    {
        parsed = default;
        var dashIdx = value.IndexOf('-');
        var verPart = dashIdx >= 0 ? value[..dashIdx] : value;
        var suffix = dashIdx >= 0 ? value[(dashIdx + 1)..] : string.Empty;

        var parts = verPart.Split('.');
        if (parts.Length < 2 || parts.Length > 3)
        {
            return false;
        }
        if (!int.TryParse(parts[0], out var major) || major < 0 ||
            !int.TryParse(parts[1], out var minor) || minor < 0)
        {
            return false;
        }
        var patch = 0;
        if (parts.Length == 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
        {
            return false;
        }

        var svcRev = 0;
        if (!string.IsNullOrEmpty(suffix))
        {
            if (!suffix.StartsWith("svc", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(suffix[3..], out svcRev) ||
                svcRev < 0)
            {
                return false;
            }
        }

        parsed = (major, minor, patch, svcRev);
        return true;
    }
}

/// <summary>
/// 都度 UAC で実行されるサービス管理操作（--install / --install-update / --uninstall / --reset-hosts / --save-regions）の終了コード。
/// UI が終了コードから具体的な失敗理由を表示できるようにする。
/// </summary>
public static class ServiceExitCodes
{
    public const int Success = 0;
    public const int GeneralError = 1;
    public const int InvalidArguments = 2;
    public const int UnsafeLocation = 10;
    public const int InvalidRegionsJson = 11;
    public const int ProtectionCleanupFailed = 12;
    public const int ServiceControlFailed = 13;
    public const int HostsResetFailed = 14;
    public const int MissingRequiredFiles = 15;
    public const int DowngradeBlocked = 16;
    public const int UpdateVerificationFailed = 17;

    /// <summary>処理は成功したが、旧 FW ルールの有無を確認できなかった（失敗として扱わない）。</summary>
    public const int SucceededWithFirewallWarning = 20;

    public static string Describe(int exitCode) => exitCode switch
    {
        Success => L.T("正常に完了しました。"),
        InvalidArguments => L.T("管理操作の引数が不正です（終了コード: 2）。"),
        UnsafeLocation => L.T("配置先フォルダのアクセス権またはリンク検証に失敗したため中止しました（終了コード: 10）。"),
        InvalidRegionsJson => L.T("regions.json の形式またはホスト名検証に失敗したため中止しました（終了コード: 11）。"),
        ProtectionCleanupFailed => L.T("hosts の制限解除または旧 FW ルールの掃除に失敗したため中止しました（終了コード: 12）。"),
        ServiceControlFailed => L.T("Windows サービスの登録・起動・停止・削除に失敗しました（終了コード: 13）。"),
        HostsResetFailed => L.T("hosts ファイルの初期化に失敗しました（終了コード: 14）。"),
        MissingRequiredFiles => L.T("配置に必要なファイル（DbDServerGuard.exe / DbDServerGuard.Service.exe / regions.json）が不足しています（終了コード: 15）。"),
        DowngradeBlocked => L.T("インストール済みのバックグラウンド機能のほうが新しいため、上書きせずに中止しました（終了コード: 16）。新しい配布版を使ってください。"),
        UpdateVerificationFailed => L.T("更新ファイルが本物か確認できなかったため、何も変更せずに中止しました（終了コード: 17）。"),
        SucceededWithFirewallWarning =>
            L.T("処理は完了しましたが、Windows ファイアウォールの状態を確認できませんでした（終了コード: 20）。\nv1.0.0 の厳格モードを使っていた場合は、旧ルールが残っている可能性があります。ファイアウォールを有効に戻したあと、「DbDServerGuard RegionLock」グループの規則が残っていれば削除してください。"),
        _ => L.F("管理操作が失敗しました（終了コード: {0}）。", exitCode),
    };
}

/// <summary>
/// サービスが IPC 経由で受け付ける固定コマンド名のホワイトリスト。
/// 破壊的操作（hosts 初期化・regions.json 書き換え・サービス登録/削除）は含めない。
/// </summary>
public static class IpcCommands
{
    public const string GetStatus = "GetStatus";
    public const string Apply = "Apply";
    public const string DisableAll = "DisableAll";
    public const string ReadTrafficTotals = "ReadTrafficTotals";
    public const string RunDiagnostics = "RunDiagnostics";
    public const string RefreshAwsRanges = "RefreshAwsRanges";
    public const string LookupAwsIps = "LookupAwsIps";
}

public sealed class IpcRequest
{
    public string Command { get; set; } = string.Empty;
    public List<string>? AllowedRegions { get; set; }
    public List<string>? IpAddresses { get; set; }

    /// <summary>応答の文言に使う言語と優先地域。文言にだけ使い、制限の内容には影響しない。</summary>
    public string? Language { get; set; }
    public string? PrimaryRegion { get; set; }
    public string? BackupRegion { get; set; }

    /// <summary>応答の文言に使う設定を返す。未対応の言語や、言語を送らない旧版の画面には日本語で答える。</summary>
    public LocalizationContext GetLocalization()
    {
        var language = Languages.Find(Language);
        return language is null
            ? new LocalizationContext(Languages.Japanese, RegionPreference.JapanFirst)
            : new LocalizationContext(language, RegionPreference.Sanitize(PrimaryRegion, BackupRegion));
    }
}

public sealed class IpcResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }

    /// <summary>処理自体は成功したが利用者に伝えるべき非致命的な警告（例: FW サービス停止により旧ルール確認をスキップ）。</summary>
    public string? Warning { get; set; }

    /// <summary>
    /// 応答を返したサービスのバージョン。JSON に欠落していた場合に自分の版と誤認しないよう既定値は null とする。
    /// </summary>
    public string? ServiceVersion { get; set; }
    public ServiceStatusDto? Status { get; set; }
    public TrafficBatchDto? TrafficBatch { get; set; }
    public List<DiagnosticItemDto>? Diagnostics { get; set; }
    public AwsRangesSummaryDto? AwsRanges { get; set; }
    public Dictionary<string, AwsIpLookupDto>? AwsIpLookups { get; set; }

    public static IpcResponse Fail(string error) => new()
    {
        Ok = false,
        Error = error,
        ServiceVersion = IpcConstants.ServiceVersion,
    };
}

public sealed class ServiceStatusDto
{
    public bool HasHostsBlock { get; set; }
    public List<string> BlockedHosts { get; set; } = new();
    public bool HasRedirectedEntries { get; set; }
    public bool HostsReadFailed { get; set; }
    public bool SnifferRunning { get; set; }
    public string SnifferBackend { get; set; } = "ETW";
    public string? SnifferError { get; set; }
    public int AwsRangesCount { get; set; }
    public string? AwsRangesCreateDate { get; set; }

    public ObservedSystemState ToObservedSystemState()
    {
        HostsBlockState? hosts = null;
        if (HasHostsBlock)
        {
            hosts = new HostsBlockState { HasRedirectedEntries = HasRedirectedEntries };
            foreach (var h in BlockedHosts)
            {
                hosts.BlockedHosts.Add(h);
            }
        }
        return new ObservedSystemState(hosts, HostsReadFailed);
    }
}

/// <summary>接続先ごとの累計。増えた分は、画面側の <see cref="TrafficDeltaReader"/> が求める。</summary>
public sealed class TrafficTotalDto
{
    public string ServerIp { get; set; } = string.Empty;
    public ushort Port { get; set; }
    public long StreamId { get; set; }
    public long SentPackets { get; set; }
    public long ReceivedPackets { get; set; }
    public int? EstimatedPingMs { get; set; }
    public string? AwsRegion { get; set; }
    public bool IsGlobalAccelerator { get; set; }
}

public sealed class TrafficBatchDto
{
    public List<TrafficTotalDto> Totals { get; set; } = new();
    public bool SnifferRunning { get; set; }
    public string SnifferBackend { get; set; } = "ETW";
    public string? SnifferError { get; set; }
}

public sealed class DiagnosticItemDto
{
    public string Title { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public string Detail { get; set; } = string.Empty;
}

public sealed class AwsRangesSummaryDto
{
    public int Count { get; set; }
    public string? CreateDate { get; set; }
}

public sealed class AwsIpLookupDto
{
    public string? Region { get; set; }
    public bool IsGlobalAccelerator { get; set; }
}
