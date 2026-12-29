namespace DbDServerGuard.Core;

/// <summary>
/// 要望の受付ページ。アプリは何も送信せず、既定のブラウザーでページを開くだけにする。
/// アドレスに付けるのはアプリの版番号だけ。IP アドレス、パス、設定、履歴は付けない。
/// </summary>
public static class FeedbackLinks
{
    private const string VersionToken = "{version}";

    /// <summary>
    /// アカウントなしで書ける Google フォームのアドレス。空にすると、画面にフォームのボタンを出さない。
    /// entry の番号は「アプリの版」の欄。フォームの質問を作り直すと変わる。
    /// </summary>
    private const string FormUrlTemplate =
        "https://docs.google.com/forms/d/e/1FAIpQLScy9dUd2_ytpAaPPYsz1CAPDWGydXQNAzBgEyATKFdjyB-wcA/viewform?usp=pp_url&entry.600945466=" + VersionToken;

    private const string GitHubUrlTemplate =
        "https://github.com/kappa32o/DbDServerGuard/issues/new?template=request.yml&version=" + VersionToken;

    /// <summary>受け付けた要望の公開一覧。👍 の多い順に並べ、対応済みと見送りも含める。</summary>
    public static Uri List { get; } = new("https://github.com/kappa32o/DbDServerGuard/issues?q=is%3Aissue%20sort%3Areactions-%2B1-desc");

    public static Uri? Form(Version? appVersion) => Build(FormUrlTemplate, appVersion);

    public static Uri GitHub(Version? appVersion) => Build(GitHubUrlTemplate, appVersion)!;

    /// <summary>空なら null。https 以外は、既定のアプリで別のものを開いてしまうため受け付けない。</summary>
    public static Uri? Build(string template, Version? appVersion)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }
        var url = template.Replace(VersionToken, appVersion?.ToString(3) ?? "", StringComparison.Ordinal);
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : throw new InvalidOperationException($"Feedback URL must be https: {url}");
    }
}
