namespace DbDServerGuard.Core;

public enum ApplyOutcome
{
    Applied,
    NoRegionSelected,
    Cancelled,
    Failed,
}

public sealed record ApplyNotification(string Title, string Body, bool IsWarning)
{
    /// <summary>適用結果に対応するトレイ通知の内容を返す。</summary>
    public static ApplyNotification For(ApplyOutcome outcome, string label) => outcome switch
    {
        ApplyOutcome.Applied => new("接続モードを適用しました", label, IsWarning: false),
        ApplyOutcome.Cancelled => new("適用を取り消しました", "適用中に別の操作が行われたため、中止しました。", IsWarning: true),
        ApplyOutcome.NoRegionSelected => new("適用できませんでした", "許可するリージョンが選択されていません。", IsWarning: true),
        _ => new("適用に失敗しました", "アプリの画面で現在の設定状態を確認してください。", IsWarning: true),
    };
}
