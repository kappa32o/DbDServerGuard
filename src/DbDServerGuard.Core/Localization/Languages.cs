using System.Globalization;

namespace DbDServerGuard.Core;

/// <summary>画面に使える言語と、その言語を選んだときの優先地域の初期値。</summary>
/// <param name="Code">言語コード。日本語以外は Localization/{Code}.json に文言の表が必要。</param>
/// <param name="NativeName">言語の選択欄に出す名前。</param>
public sealed record LanguageInfo(
    string Code,
    string NativeName,
    string UiFontFamily,
    RegionPreference DefaultRegions);

public static class Languages
{
    /// <summary>文言の原文に使っている言語。表にない文言もこの言語で出る。</summary>
    public static LanguageInfo Japanese { get; } =
        new("ja", "日本語", "Yu Gothic UI, Meiryo, Segoe UI", RegionPreference.JapanFirst);

    public static LanguageInfo Korean { get; } =
        new("ko", "한국어", "Malgun Gothic, Segoe UI", RegionPreference.KoreaFirst);

    /// <summary>英語は使う人の国が決まらないため、優先地域を仮定しない。初回に計測して選んでもらう。</summary>
    public static LanguageInfo English { get; } =
        new("en", "English", "Segoe UI, Yu Gothic UI", new RegionPreference(null, null));

    public static IReadOnlyList<LanguageInfo> All { get; } = new[] { Japanese, Korean, English };

    /// <summary>言語コードから言語を返す。未対応のコードは null。</summary>
    public static LanguageInfo? Find(string? code) =>
        All.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>Windows の表示言語に合う言語を返す。対応していない言語なら英語にする。</summary>
    public static LanguageInfo Detect(CultureInfo uiCulture) =>
        Find(uiCulture.TwoLetterISOLanguageName) ?? English;
}
