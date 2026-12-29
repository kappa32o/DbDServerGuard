using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using DbDServerGuard.App;
using DbDServerGuard.Core;

namespace DbDServerGuard.Tests;

/// <summary>言語の切り替え、優先地域の入れ替え、訳し漏れの検査。</summary>
internal static class LocalizationTests
{
    private const string Tokyo = RegionPreference.Tokyo;
    private const string Seoul = RegionPreference.Seoul;

    private static readonly LocalizationContext Korean = new(Languages.Korean, RegionPreference.KoreaFirst);

    private static readonly LocalizationContext EnglishFrankfurt =
        new(Languages.English, new RegionPreference("eu-central-1", "eu-west-2"));

    /// <summary>画面に出ない（インストーラーの内部メッセージ、hosts 内のコメントなど）ため訳さないファイル。</summary>
    private static readonly HashSet<string> NotShownToUsers = new(StringComparer.Ordinal)
    {
        "HostsBlockEngine.cs", "StartupTaskXmlBuilder.cs", "Languages.cs", "L.cs",
        "Program.cs", "ServiceRuntime.cs", "ServiceInstaller.cs", "UpdateInstaller.cs", "AppFileSwap.cs", "ProtectedDataDirectory.cs", "ProtectedLocationChecker.cs",
    };

    private static readonly Regex Japanese = new(@"[\u3041-\u30FA\u4E00-\u9FFF]");
    private static readonly Regex Placeholder = new(@"\{\d+[^}]*\}|%\w+%");

    public static void RunAll(Action<string, Action> test)
    {
        test("多言語: すべての言語で、文言の抜け・余り・差し込み記号の食い違いがない", TablesMatchSource);
        test("多言語: 画面に出る日本語が、翻訳を通さずに残っていない", NoUntranslatedLiterals);
        test("多言語: 韓国語と英語の画面を実際に作り、日本語が残っていない", TranslatedWindowsHaveNoJapanese);
        test("多言語: 英語では選んだ地域の名前が文言に入り、国を仮定しない", EnglishUsesChosenRegions);
        test("設定: 英語は優先地域を未設定で始め、選ぶと選択リージョンも決まる", EnglishStartsWithoutRegions);
        test("多言語: 日本語・日本優先の文言は従来どおり", JapaneseTextIsUnchanged);
        test("多言語: 韓国優先では文言とプリセットの日本と韓国が入れ替わる", KoreanTextSwapsRegions);
        test("多言語: Windows の表示言語から初期値を選ぶ", DetectsLanguage);
        test("設定: 旧版の設定は日本語・日本優先のまま引き継ぐ", OldSettingsStayJapanese);
        test("設定: 言語を変えると初期値のままの地域だけが入れ替わる", ChangingLanguageSwapsOnlyDefaults);
        test("設定: 壊れた言語と地域の値を既定値と未設定に直す", InvalidLocalizationIsSanitized);
        test("Ping 補正: 韓国優先では高 Ping を東京、GeoIP だけの低 Ping をソウルとみなす", KoreanPingCorrection);
        test("Ping 補正: 東京とソウル以外の組と未設定では補正しない", NoCorrectionForOtherPairs);
        test("サービス: 要求の言語で答え、未対応の言語と旧版の画面には日本語で答える", RequestLanguageIsApplied);
        test("サービス: 同時の要求で言語が混ざらない", ConcurrentScopesDoNotMix);
    }

    private static void TablesMatchSource()
    {
        var used = CollectSourceKeys();
        Check(used.Count > 400, $"原文を集められていない: {used.Count} 件");
        foreach (var language in Languages.All.Where(l => l != Languages.Japanese))
        {
            var table = TranslationTables.Get(language);
            var missing = used.Where(k => !table.ContainsKey(k)).ToList();
            var unused = table.Keys.Where(k => !used.Contains(k)).ToList();
            var broken = table.Where(kv => !Placeholders(kv.Key, language).SetEquals(Placeholders(kv.Value, language))).Select(kv => kv.Key).ToList();
            var empty = table.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
            Check(missing.Count == 0, $"{language.Code}: 訳がない: {string.Join(" | ", missing)}");
            Check(unused.Count == 0, $"{language.Code}: 使われていない: {string.Join(" | ", unused)}");
            Check(broken.Count == 0, $"{language.Code}: 差し込み記号が違う: {string.Join(" | ", broken)}");
            Check(empty.Count == 0, $"{language.Code}: 訳が空: {string.Join(" | ", empty)}");
            var stillJapanese = table.Where(kv => Japanese.IsMatch(kv.Value)).Select(kv => kv.Key).ToList();
            Check(stillJapanese.Count == 0, $"{language.Code}: 訳に日本語が残る: {string.Join(" | ", stillJapanese)}");
        }
    }

    private static void NoUntranslatedLiterals()
    {
        // コメント、文字リテラル、文字列の順に読み、L の呼び出しの引数でない日本語の文字列を探す
        var token = new Regex("""//[^\n]*|'(?:\\.[^']*|[^'\\])'|(?<call>\bL\.(?:T|F|Defer)\(\s*)?\$?(?<text>"(?:[^"\\\n]|\\.)*")""");
        var found = new List<string>();
        foreach (var file in SourceFiles(".cs").Where(f => !NotShownToUsers.Contains(Path.GetFileName(f))))
        {
            foreach (Match m in token.Matches(File.ReadAllText(file)))
            {
                if (m.Groups["text"].Success && !m.Groups["call"].Success && Japanese.IsMatch(m.Value))
                {
                    found.Add($"{Path.GetFileName(file)}: {m.Value}");
                }
            }
        }
        foreach (var file in SourceFiles(".xaml"))
        {
            found.AddRange(XDocument.Load(file).Descendants().SelectMany(e => e.Attributes())
                .Where(a => Japanese.IsMatch(a.Value) && !a.Value.StartsWith("{l:Tr ", StringComparison.Ordinal) && a.Value != "言語 / 언어 / Language:")
                .Select(a => $"{Path.GetFileName(file)}: {a.Value}"));
        }
        Check(found.Count == 0, string.Join(" | ", found));
    }

    private static void TranslatedWindowsHaveNoJapanese()
    {
        var korean = new List<string>();
        var english = new List<string>();
        var unset = new List<string>();
        RunOnUiThread(() =>
        {
            var app = new DbDServerGuard.App.App();
            app.InitializeComponent();
            FeedbackTests.CheckWindow();
            CollectWindowTexts(Korean, korean);
            CollectWindowTexts(EnglishFrankfurt, english);
            CollectWindowTexts(new LocalizationContext(Languages.English, Languages.English.DefaultRegions), unset);
        });
        foreach (var texts in new[] { korean, english, unset })
        {
            Check(texts.Count > 80, $"画面の文言を集められていない: {texts.Count} 件");
            var remaining = texts.Where(t => Japanese.IsMatch(t)).ToList();
            Check(remaining.Count == 0, string.Join(" | ", remaining));
            Check(!texts.Any(t => t.Contains('%')), "置き換え記号が画面に残っている");
        }
        Check(korean.Any(t => t.Contains("한국 서버 우선(서울만")), "起動確認にソウル優先が出ない");
        Check(english.Any(t => t.Contains("Prefer Frankfurt (Frankfurt only")), "起動確認に選んだ地域が出ない");
    }

    private static void CollectWindowTexts(LocalizationContext context, List<string> texts)
    {
        using var scope = L.UseScope(context);
        var windows = new Window[]
        {
            new HowItWorksWindow(),
            new FeedbackWindow(),
            new LaunchPromptWindow(new[] { Seoul }, "서울", autoDisableOnGameExit: true),
            new FirstRunStartupWindow(needsServiceSetup: true),
            new FirstRunStartupWindow(needsServiceSetup: false),
            new RegionsJsonEditorWindow(Path.Combine(Path.GetTempPath(), "dsg-missing-regions.json")),
            new LobbyOverlayWindow(),
            new RegionSetupWindow(LoadCatalog(), context.Regions, restartsAfterSave: true),
        };
        foreach (var window in windows)
        {
            CollectTexts(window, texts);
            window.Close();
        }
    }

    private static void EnglishUsesChosenRegions()
    {
        using var scope = L.UseScope(EnglishFrankfurt);
        Check(L.T("%primaryCountry%サーバー優先 ON") == "Preferring Frankfurt", L.T("%primaryCountry%サーバー優先 ON"));
        Check(L.T("%primary%＋%backup%（過疎時）") == "Frankfurt + London", L.T("%primary%＋%backup%（過疎時）"));
        var summary = PingThresholdCalibrator.Calculate(14, 22).Summary;
        Check(summary == "Frankfurt 19 ms / London 27 ms → warns at 35 ms or more on Frankfurt", summary);
    }

    private static void EnglishStartsWithoutRegions() => WithTempFile(path =>
    {
        var settings = AppSettings.Load(path);
        settings.ChangeLanguage(Languages.English);
        settings.Save(path);
        settings = AppSettings.Load(path);
        Check(settings.Language == "en" && settings.Regions == new RegionPreference(null, null), "英語で地域を仮定している");
        Check(settings.SelectedRegions.Count == 0, "東京が選ばれたまま残っている");

        settings.ChangeRegions(new RegionPreference("eu-central-1", "eu-west-2"));
        Check(settings.SelectedRegions.SequenceEqual(new[] { "eu-central-1" }), "選んだ地域が選択リージョンにならない");
        settings.ChangeLanguage(Languages.Japanese);
        Check(settings.PrimaryRegion == "eu-central-1", "自分で選んだ地域が言語の変更で消えた");
    });

    private static void JapaneseTextIsUnchanged()
    {
        Check(L.Current.Language == Languages.Japanese, "既定が日本語でない");
        Check(L.T("%primaryCountry%サーバー優先（%primary%のみ）") == "日本サーバー優先（東京のみ）", "日本語の文言が変わった");
        Check(L.T("%primary%＋%backup%（過疎時）") == "東京＋ソウル（過疎時）", "日本語の文言が変わった");
        Check(PingThresholdCalibrator.Calculate(11, 33).Summary == "東京 16ms / ソウル 38ms → 35ms 以上を韓国と判定", "計測結果の文言が変わった");
    }

    private static void KoreanTextSwapsRegions()
    {
        using var scope = L.UseScope(Korean);
        var catalog = LoadCatalog();
        Check(L.T("%primaryCountry%サーバー優先（%primary%のみ）") == "한국 서버 우선(서울만)", L.T("%primaryCountry%サーバー優先（%primary%のみ）"));
        Check(L.T("%primary%＋%backup%（過疎時）") == "서울+도쿄(인원 적을 때)", L.T("%primary%＋%backup%（過疎時）"));
        Check(catalog.GetDisplayName(Seoul) == "서울 (ap-northeast-2)", catalog.GetDisplayName(Seoul));
        Check(L.F("{0}分{1}秒", 2, 15) == "2분 15초", L.F("{0}分{1}秒", 2, 15));

        var summary = PingThresholdCalibrator.Calculate(8, 33).Summary;
        Check(summary == "서울 13ms / 도쿄 38ms → 35ms 이상을 일본으로 판정", summary);

        // 優先地域を先に出す（コード順では東京が先になる）
        var snapshot = NetworkDashboardBuilder.Build(
            true, true, "ETW", true,
            new ProtectionStatus(ProtectionHealth.Active, ProtectionWarnReason.None, new SortedSet<string> { Tokyo, Seoul }),
            catalog);
        Check(snapshot.HostsNode.Subtitle == "ON · 서울 외 1", snapshot.HostsNode.Subtitle);
    }

    private static void DetectsLanguage()
    {
        Check(Languages.Detect(CultureInfo.GetCultureInfo("ko-KR")) == Languages.Korean, "韓国語 Windows を判定できない");
        Check(Languages.Detect(CultureInfo.GetCultureInfo("de-DE")) == Languages.English, "未対応の言語の Windows が英語にならない");
        Check(Languages.Detect(CultureInfo.GetCultureInfo("ja-JP")) == Languages.Japanese, "日本語 Windows を判定できない");
    }

    private static void OldSettingsStayJapanese() => WithTempFile(path =>
    {
        File.WriteAllText(path, """{"SelectedRegions":["ap-northeast-1"],"PingThresholdVersion":1}""");
        var settings = AppSettings.Load(path);
        Check(settings.Language == "ja" && settings.Regions == RegionPreference.JapanFirst, "旧版の設定が日本語・日本優先にならない");
        Check(AppSettings.Load(path + ".none").Language is null, "新規の設定で言語が決まってしまっている");
    });

    private static void ChangingLanguageSwapsOnlyDefaults() => WithTempFile(path =>
    {
        // 初回起動と同じく、設定ファイルがない状態から始める
        var settings = AppSettings.Load(path);
        settings.MeasuredPrimaryPingMs = 11;
        settings.HighPingThresholdMs = 50;
        settings.ChangeLanguage(Languages.Korean);
        settings.Save(path);
        settings = AppSettings.Load(path);
        Check(settings.Language == "ko" && settings.Regions == RegionPreference.KoreaFirst, "韓国優先にならない");
        Check(settings.SelectedRegions.SequenceEqual(new[] { Seoul }), "選択リージョンがソウルにならない");
        Check(settings.MeasuredPrimaryPingMs is null && settings.HighPingThresholdMs == 35, "東京で測った値が残っている");

        settings.ChangeLanguage(Languages.Japanese);
        Check(settings.Regions == RegionPreference.JapanFirst && settings.SelectedRegions.SequenceEqual(new[] { Tokyo }), "日本優先に戻らない");

        var custom = new AppSettings { Language = "ja", SelectedRegions = { "ap-east-1" }, AutoPingThreshold = false, HighPingThresholdMs = 60 };
        custom.ChangeRegions(new RegionPreference("ap-southeast-1", null));
        custom.ChangeLanguage(Languages.Korean);
        Check(custom.Regions == new RegionPreference("ap-southeast-1", null), "自分で選んだ地域が書き換わった");
        Check(custom.SelectedRegions.SequenceEqual(new[] { Tokyo, "ap-east-1" }), "自分で選んだリージョンが書き換わった");
        Check(custom.HighPingThresholdMs == 60, "手動の閾値が書き換わった");
    });

    private static void InvalidLocalizationIsSanitized() => WithTempFile(path =>
    {
        File.WriteAllText(path, """{"Language":"xx","PrimaryRegion":"bad code\n","BackupRegion":"ap-east-1"}""");
        var settings = AppSettings.Load(path);
        Check(settings.Language == "ja" && settings.PrimaryRegion is null && settings.BackupRegion == "ap-east-1", "不正な値が残った");
        var text = settings.CreateLocalization().Translate("%primary%のみ");
        Check(text == "未設定のみ", $"未設定の地域で文言を作れない: {text}");
    });

    private static void KoreanPingCorrection()
    {
        var kr = RegionPreference.KoreaFirst;
        Check(Correct(Seoul, 40, kr) == (Tokyo, true), "高 Ping のソウル判定が東京に補正されない");
        Check(Correct(null, 35, kr) == (Tokyo, true), "高 Ping の不明サーバーが東京に補正されない");
        Check(Correct(Seoul, 12, kr) == (Seoul, false), "低 Ping のソウルが変わった");
        Check(Correct(Tokyo, 12, kr, geoIp: true) == (Seoul, true), "GeoIP だけの低 Ping がソウルに補正されない");
        Check(Correct(Tokyo, 12, kr, geoIp: false) == (Tokyo, false), "公式情報の東京がソウルに書き換わった");
        Check(Correct(Tokyo, null, kr, geoIp: true) == (Tokyo, false), "Ping がないのに補正した");
        Check(Correct(Tokyo, 12, kr, geoIp: true, canDistinguish: false) == (Tokyo, false), "見分けられない回線で補正した");
        Check(Correct("ap-east-1", 56, kr) == ("ap-east-1", false), "香港が書き換わった");
        Check(Correct(Seoul, 12, RegionPreference.JapanFirst, geoIp: true) == (Seoul, false), "日本優先の動きが変わった");
    }

    private static void NoCorrectionForOtherPairs()
    {
        Check(Correct("ap-southeast-1", 80, new RegionPreference("ap-southeast-1", "ap-east-1")) == ("ap-southeast-1", false), "ほかの組で補正した");
        Check(Correct(null, 80, new RegionPreference(null, null)) == (null, false), "未設定で補正した");
        Check(Correct(Tokyo, 80, new RegionPreference(Tokyo, null)) == (Tokyo, false), "予備が未設定なのに補正した");
    }

    private static (string?, bool) Correct(
        string? region, int? ping, RegionPreference regions, bool geoIp = false, bool canDistinguish = true) =>
        GeoIpRegionMapper.ApplyPingRegionCorrection(region, ping, 35, regions, geoIp, canDistinguish);

    private static void RequestLanguageIsApplied()
    {
        Check(Reply(new IpcRequest { Language = "ko", PrimaryRegion = Seoul, BackupRegion = Tokyo }) == "한국 서버 우선 ON", "韓国語で答えない");
        Check(Reply(new IpcRequest()) == "日本サーバー優先 ON", "旧版の画面に日本語で答えない");
        Check(Reply(new IpcRequest { Language = "../ko", PrimaryRegion = Seoul }) == "日本サーバー優先 ON", "未対応の言語を受け付けた");
        Check(Reply(new IpcRequest { Language = "ko", PrimaryRegion = "x\n0.0.0.0 evil" }) == "미설정 서버 우선 ON", "不正な地域名が文言に入った");
        Check(L.Current.Language == Languages.Japanese, "要求の言語が処理後も残っている");

        // 監視のエラーは要求より前に起きるため、返すときの言語で訳す
        var error = L.Defer("StartTraceW 失敗 (code={0})", 5);
        using var scope = L.UseScope(Korean);
        Check(error.ToString() == "StartTraceW 실패 (code=5)", error.ToString());
        Check(L.Raw("原文 {0}").ToString() == "原文 {0}", "OS のエラー文を書き換えた");

        static string Reply(IpcRequest request)
        {
            using var scope = L.UseScope(request.GetLocalization());
            return L.T("%primaryCountry%サーバー優先 ON");
        }
    }

    private static void ConcurrentScopesDoNotMix()
    {
        async Task<bool> RunAsync(LocalizationContext context, string expected)
        {
            using var scope = L.UseScope(context);
            for (var i = 0; i < 50; i++)
            {
                await Task.Yield();
                if (L.T("エラー") != expected) return false;
            }
            return true;
        }

        var japanese = new LocalizationContext(Languages.Japanese, RegionPreference.JapanFirst);
        var results = Task.WhenAll(Enumerable.Range(0, 40)
            .Select(i => Task.Run(() => i % 2 == 0 ? RunAsync(Korean, "오류") : RunAsync(japanese, "エラー")))).GetAwaiter().GetResult();
        Check(results.All(ok => ok), "同時の要求で言語が混ざった");
    }

    private static HashSet<string> CollectSourceKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { "日本", "韓国", "未設定" };
        var call = new Regex("""\bL\.(?:T|F|Defer)\(\s*("(?:[^"\\]|\\.)*")""");
        foreach (var file in SourceFiles(".cs"))
        {
            keys.UnionWith(call.Matches(File.ReadAllText(file)).Select(m => JsonSerializer.Deserialize<string>(m.Groups[1].Value)!));
        }
        var markup = new Regex(@"^\{l:Tr '(.*)'\}$", RegexOptions.Singleline);
        foreach (var file in SourceFiles(".xaml"))
        {
            keys.UnionWith(XDocument.Load(file, LoadOptions.PreserveWhitespace).Descendants().SelectMany(e => e.Attributes())
                .Select(a => markup.Match(a.Value))
                .Where(m => m.Success)
                .Select(m => Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1")));
        }
        foreach (var region in LoadCatalog().Regions)
        {
            keys.Add(region.NameJa);
            keys.Add(region.Group);
        }
        return keys;
    }

    private static IEnumerable<string> SourceFiles(string extension)
    {
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(FindRepositoryRoot(), "src"), "*" + extension, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}"));
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DbDServerGuard.sln")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("リポジトリの場所が見つかりません。");
    }

    private static RegionCatalog LoadCatalog() =>
        RegionCatalog.LoadFromFile(Path.Combine(AppContext.BaseDirectory, "regions.json"));

    /// <summary>英語は利用者の国を仮定しないため、国名の代わりに地域名を使ってよい。</summary>
    private static HashSet<string> Placeholders(string text, LanguageInfo language) =>
        Placeholder.Matches(text)
            .Select(m => language == Languages.English ? m.Value.Replace("Country%", "%") : m.Value)
            .ToHashSet(StringComparer.Ordinal);

    private static void CollectTexts(DependencyObject element, List<string> texts)
    {
        void Add(object? value)
        {
            if (value is string { Length: > 0 } text) texts.Add(text);
        }

        if (element is Window window) Add(window.Title);
        if (element is TextBlock block) Add(block.Text);
        if (element is System.Windows.Controls.TextBox box) Add(box.Text);
        if (element is ContentControl content) Add(content.Content);
        if (element is HeaderedContentControl headered) Add(headered.Header);
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
        {
            CollectTexts(child, texts);
        }
    }

    private static void RunOnUiThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.ToString(), failure);
        }
    }

    private static void WithTempFile(Action<string> action)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dsg-l10n-{Guid.NewGuid():N}.json");
        try { action(path); }
        finally { File.Delete(path); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
