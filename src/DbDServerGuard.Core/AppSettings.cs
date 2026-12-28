using System.Text.Json;

namespace DbDServerGuard.Core;

/// <summary>
/// DbDServerGuard のユーザー設定モデル。
/// </summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>許可するAWSリージョンコード一覧（既定: 東京のみ）。</summary>
    public List<string> SelectedRegions { get; set; } = new() { "ap-northeast-1" };

    /// <summary>初回起動時のスタートアップ常駐確認を表示済みか。</summary>
    public bool StartupPromptShown { get; set; } = false;

    /// <summary>DbDプロセスの起動を検知したら接続モードの選択ダイアログを自動表示する（既定: ON）。</summary>
    public bool PromptOnGameLaunch { get; set; } = true;

    /// <summary>DbDプロセスの終了を検知したら自動でブロックを解除する（既定: ON）。</summary>
    public bool AutoDisableOnGameExit { get; set; } = true;

    /// <summary>アプリを完全終了するときに自動でブロックを解除する（既定: OFF）。</summary>
    public bool AutoDisableOnAppExit { get; set; } = false;

    /// <summary>指定外の海外リージョンでロビーに入ったら警告通知を出す（既定: ON）。</summary>
    public bool WarnOnForeignLobby { get; set; } = true;

    /// <summary>海外ロビー警告時に警告音を鳴らす（既定: ON）。</summary>
    public bool WarnSoundEnabled { get; set; } = true;

    /// <summary>リージョン不明（Global Accelerator等の可能性）でも音・通知で警告する（既定: OFF、画面注意のみ）。</summary>
    public bool WarnOnUnknownRegion { get; set; } = false;

    /// <summary>推定Pingが閾値以上なら東京判定でも高Ping警告を出す（既定: ON）。</summary>
    public bool WarnOnHighPing { get; set; } = true;

    /// <summary>起動時に東京・ソウルのPingを自動実測して閾値を回線に合わせる（既定: ON）。</summary>
    public bool AutoPingThreshold { get; set; } = true;

    /// <summary>高Ping警告・韓国判定の閾値（ゲーム上の Ping、既定: 35ms以上）。</summary>
    public int HighPingThresholdMs { get; set; } = PingThresholdCalibrator.BaseThresholdMs;

    /// <summary>閾値の基準の版。0 = 計測値で「超」、1 = ゲーム上の Ping で「以上」。</summary>
    public int PingThresholdVersion { get; set; }

    /// <summary>自動計測した東京サーバーの基準Ping（表示用）。</summary>
    public int? MeasuredTokyoPingMs { get; set; }

    /// <summary>自動計測したソウルサーバーの基準Ping（表示用）。</summary>
    public int? MeasuredSeoulPingMs { get; set; }

    /// <summary>ロビー滞在中に画面隅へ透過オーバーレイでPingとリージョンを表示する（既定: ON）。</summary>
    public bool ShowLobbyOverlay { get; set; } = true;

    /// <summary>オーバーレイ表示位置（TopRight / TopLeft / BottomRight / BottomLeft）。</summary>
    public string OverlayPosition { get; set; } = "TopRight";

    /// <summary>ダークテーマを使うか（既定: ON）。</summary>
    public bool DarkTheme { get; set; } = true;

    private const int MaxSettingsBytes = 256 * 1024;
    private const int CurrentPingThresholdVersion = 1;

    public static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return CreateDefault();
            }
            var json = SafeFileIo.ReadAllTextBounded(path, MaxSettingsBytes);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return settings is null ? CreateDefault() : MigratePingThreshold(settings);
        }
        catch
        {
            return CreateDefault();
        }
    }

    private static AppSettings CreateDefault() => new() { PingThresholdVersion = CurrentPingThresholdVersion };

    /// <summary>旧基準（計測値が N を「超える」）の閾値を、同じ意味の新基準（ゲーム上の Ping が N「以上」）へ換算する。</summary>
    private static AppSettings MigratePingThreshold(AppSettings settings)
    {
        if (settings.PingThresholdVersion >= CurrentPingThresholdVersion)
        {
            return settings;
        }
        var converted = GamePing.FromMeasured(settings.HighPingThresholdMs) + 1;
        settings.HighPingThresholdMs = settings.AutoPingThreshold
            ? Math.Max(converted, PingThresholdCalibrator.BaseThresholdMs)
            : converted;
        settings.PingThresholdVersion = CurrentPingThresholdVersion;
        return settings;
    }

    public void Save(string path)
    {
        SafeFileIo.WriteAllTextAtomic(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
