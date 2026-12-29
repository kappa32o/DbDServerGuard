using System.Text.Json;
using System.Text.Json.Serialization;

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

    /// <summary>画面の言語（<see cref="Languages"/> のコード）。null は初回起動でまだ決まっていない状態。</summary>
    public string? Language { get; set; }

    /// <summary>優先するリージョン。ワンクリック切替、待ち時間、Ping の基準に使う。未設定なら null。</summary>
    public string? PrimaryRegion { get; set; } = RegionPreference.Tokyo;

    /// <summary>過疎時に優先リージョンへ足す予備のリージョン。未設定なら null。</summary>
    public string? BackupRegion { get; set; } = RegionPreference.Seoul;

    /// <summary>優先リージョンを選ぶ画面を初回起動で表示済みか。</summary>
    public bool RegionPromptShown { get; set; }

    /// <summary>許可するAWSリージョンコード一覧（既定: 優先リージョンのみ）。</summary>
    public List<string> SelectedRegions { get; set; } = new() { RegionPreference.Tokyo };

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

    /// <summary>推定Pingが閾値以上なら優先リージョンの判定でも高Ping警告を出す（既定: ON）。</summary>
    public bool WarnOnHighPing { get; set; } = true;

    /// <summary>起動時に優先・予備リージョンのPingを自動実測して閾値を回線に合わせる（既定: ON）。</summary>
    public bool AutoPingThreshold { get; set; } = true;

    /// <summary>高Ping警告・予備リージョン判定の閾値（ゲーム上の Ping、既定: 35ms以上）。</summary>
    public int HighPingThresholdMs { get; set; } = PingThresholdCalibrator.BaseThresholdMs;

    /// <summary>閾値の基準の版。0 = 計測値で「超」、1 = ゲーム上の Ping で「以上」。</summary>
    public int PingThresholdVersion { get; set; }

    /// <summary>自動計測した優先リージョンの基準Ping（表示用）。</summary>
    public int? MeasuredPrimaryPingMs { get; set; }

    /// <summary>自動計測した予備リージョンの基準Ping（表示用）。</summary>
    public int? MeasuredBackupPingMs { get; set; }

    /// <summary>ロビー滞在中に画面隅へ透過オーバーレイでPingとリージョンを表示する（既定: ON）。</summary>
    public bool ShowLobbyOverlay { get; set; } = true;

    /// <summary>オーバーレイ表示位置（TopRight / TopLeft / BottomRight / BottomLeft）。</summary>
    public string OverlayPosition { get; set; } = "TopRight";

    /// <summary>ダークテーマを使うか（既定: ON）。</summary>
    public bool DarkTheme { get; set; } = true;

    /// <summary>起動時と 24 時間ごとに、新しい版がないか GitHub で確認する（既定: ON）。</summary>
    public bool CheckForUpdates { get; set; } = true;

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
            return settings is null ? CreateDefault() : MigratePingThreshold(NormalizeLocalization(settings));
        }
        catch
        {
            return CreateDefault();
        }
    }

    private static AppSettings CreateDefault() => new() { PingThresholdVersion = CurrentPingThresholdVersion };

    [JsonIgnore]
    public RegionPreference Regions => RegionPreference.Sanitize(PrimaryRegion, BackupRegion);

    public LocalizationContext CreateLocalization() => new(Languages.Find(Language) ?? Languages.Japanese, Regions);

    /// <summary>
    /// 言語を変える。優先地域が変更前の言語の初期値のままなら、新しい言語の初期値へ入れ替える。
    /// 利用者が自分で選んだ地域と、hosts に適用中の制限は変えない。
    /// </summary>
    public void ChangeLanguage(LanguageInfo language)
    {
        var previousDefaults = (Languages.Find(Language) ?? Languages.Japanese).DefaultRegions;
        Language = language.Code;
        if (Regions == previousDefaults && previousDefaults != language.DefaultRegions)
        {
            ChangeRegions(language.DefaultRegions);
        }
    }

    /// <summary>優先地域を変える。以前の地域で測った Ping は使えないため、自動調整の閾値も基準へ戻す。</summary>
    public void ChangeRegions(RegionPreference regions)
    {
        var selectedOnlyPrimary = SelectedRegions.Count == 1 && Regions.IsPrimary(SelectedRegions[0]);
        PrimaryRegion = regions.Primary;
        BackupRegion = regions.Backup;
        if (selectedOnlyPrimary || SelectedRegions.Count == 0)
        {
            // 未設定にするときは選択も空にする。以前の言語の地域を選んだまま残さないため
            SelectedRegions = regions.Primary is null ? new List<string>() : new List<string> { regions.Primary };
        }
        MeasuredPrimaryPingMs = null;
        MeasuredBackupPingMs = null;
        if (AutoPingThreshold)
        {
            HighPingThresholdMs = PingThresholdCalibrator.BaseThresholdMs;
        }
    }

    /// <summary>言語の項目がない旧版の設定は、これまでどおり日本語・日本優先として引き継ぐ。</summary>
    private static AppSettings NormalizeLocalization(AppSettings settings)
    {
        settings.Language = (Languages.Find(settings.Language) ?? Languages.Japanese).Code;
        (settings.PrimaryRegion, settings.BackupRegion) = settings.Regions;
        return settings;
    }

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
