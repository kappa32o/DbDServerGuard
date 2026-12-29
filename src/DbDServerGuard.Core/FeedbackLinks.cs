namespace DbDServerGuard.Core;

/// <summary>
/// 要望の受付ページ。アプリは何も送信せず、既定のブラウザーでページを開くだけにする。
/// アドレスに付けるのはアプリの版番号だけ。IP アドレス、パス、設定、履歴は付けない。
/// </summary>
public static class FeedbackLinks
{
    private const string VersionToken = "{version}";

    /// <summary>
    /// アカウントなしで書けるフォームのアドレス。まだ作っていない間は空にし、画面にも出さない。
    /// 版番号の欄を自動で埋めるときは、その値の位置に {version} と書く。
    /// </summary>
    private const string FormUrlTemplate = "";

    private const string GitHubUrlTemplate =
        "https://github.com/kappa32o/DbDServerGuard/issues/new?template=request.yml&version=" + VersionToken;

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
