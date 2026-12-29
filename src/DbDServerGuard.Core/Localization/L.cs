using System.Globalization;
using System.Text.Json;

namespace DbDServerGuard.Core;

/// <summary>表示に使う言語と優先地域の組。</summary>
public sealed class LocalizationContext
{
    public LanguageInfo Language { get; }
    public RegionPreference Regions { get; }

    private readonly IReadOnlyDictionary<string, string> _table;
    private readonly (string Token, string Value)[] _tokens;

    public LocalizationContext(LanguageInfo language, RegionPreference regions)
    {
        Language = language;
        Regions = regions;
        _table = TranslationTables.Get(language);
        _tokens = new[]
        {
            ("%primaryCountry%", CountryName(regions.Primary)),
            ("%backupCountry%", CountryName(regions.Backup)),
            ("%primary%", RegionName(regions.Primary)),
            ("%backup%", RegionName(regions.Backup)),
        };
    }

    public string Translate(string source)
    {
        var text = Lookup(source);
        if (!text.Contains('%'))
        {
            return text;
        }
        foreach (var (token, value) in _tokens)
        {
            text = text.Replace(token, value, StringComparison.Ordinal);
        }
        return text;
    }

    private string Lookup(string source) => _table.TryGetValue(source, out var translated) ? translated : source;

    private string RegionName(string? code) => Lookup(RegionCatalog.GetBuiltInSourceName(code) ?? code ?? "未設定");

    private string CountryName(string? code) => code switch
    {
        RegionPreference.Tokyo => Lookup("日本"),
        RegionPreference.Seoul => Lookup("韓国"),
        _ => RegionName(code),
    };
}

/// <summary>
/// 画面の文言を翻訳する。日本語の原文がそのままキーになる。
/// 原文の %primary% %backup% %primaryCountry% %backupCountry% は優先地域・予備地域の名前に置き換わる。
/// </summary>
public static class L
{
    private static LocalizationContext _default = new(Languages.Japanese, RegionPreference.JapanFirst);

    /// <summary>サービスが要求ごとに言語を切り替えるための、現在の処理だけに効く設定。</summary>
    private static readonly AsyncLocal<LocalizationContext?> Scoped = new();

    public static LocalizationContext Current => Scoped.Value ?? Volatile.Read(ref _default);
    public static RegionPreference Regions => Current.Regions;

    public static void SetDefault(LocalizationContext context) => Volatile.Write(ref _default, context);

    /// <summary>破棄するまで、この処理の流れだけ別の言語と地域で訳す。</summary>
    public static IDisposable UseScope(LocalizationContext context)
    {
        var previous = Scoped.Value;
        Scoped.Value = context;
        return new Scope(previous);
    }

    /// <summary>文言を訳す。</summary>
    public static string T(string source) => Current.Translate(source);

    /// <summary>{0} などの差し込みがある文言を訳す。</summary>
    public static string F(string source, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Current.Translate(source), args);

    /// <summary>作った時点ではなく、表示する時点の言語で訳す文言。</summary>
    public static LocalizedMessage Defer(string source, params object?[] args) => new(source, args, IsLocalizable: true);

    /// <summary>訳さずそのまま出す文言（OS が返したエラー文など）。</summary>
    public static LocalizedMessage Raw(string text) => new(text, Array.Empty<object?>(), IsLocalizable: false);

    private sealed class Scope(LocalizationContext? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}

public sealed record LocalizedMessage(string Source, object?[] Args, bool IsLocalizable)
{
    public override string ToString() => IsLocalizable ? L.F(Source, Args) : Source;
}

/// <summary>アプリに埋め込まれた文言の表。利用者が書き換えられる場所からは読まない。</summary>
public static class TranslationTables
{
    private static readonly Dictionary<string, Lazy<IReadOnlyDictionary<string, string>>> Tables =
        Languages.All.ToDictionary(l => l.Code, l => new Lazy<IReadOnlyDictionary<string, string>>(() => Load(l)));

    public static IReadOnlyDictionary<string, string> Get(LanguageInfo language) => Tables[language.Code].Value;

    private static IReadOnlyDictionary<string, string> Load(LanguageInfo language)
    {
        if (language == Languages.Japanese)
        {
            return new Dictionary<string, string>();
        }
        var name = $"lang.{language.Code}.json";
        using var stream = typeof(TranslationTables).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing translation resource: {name}");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException($"Empty translation resource: {name}");
    }
}
