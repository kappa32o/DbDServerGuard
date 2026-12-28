using System.Windows;

namespace DbDServerGuard.App;

public sealed record LaunchPromptSelection(
    IReadOnlyList<string> RegionCodes,
    string Label);

public partial class LaunchPromptWindow : Window
{
    private readonly IReadOnlyList<string> _lastRegions;

    public LaunchPromptSelection? Selection { get; private set; }

    public LaunchPromptWindow(
        IReadOnlyList<string> lastRegions,
        string lastRegionsDisplay,
        bool autoDisableOnGameExit)
    {
        InitializeComponent();

        _lastRegions = lastRegions;

        if (_lastRegions.Count == 0)
        {
            LastSettingsButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            LastSettingsSummaryText.Text = $"許可リージョン: {lastRegionsDisplay}";
        }

        AutoDisableHintText.Text = autoDisableOnGameExit
            ? "※DbD終了を検知すると自動でブロックが解除されます（設定タブで変更可能）"
            : "※DbD終了時の自動解除は現在OFFになっています（設定タブで変更可能）";
    }

    private void TokyoOnly_Click(object sender, RoutedEventArgs e)
    {
        Selection = new LaunchPromptSelection(new[] { "ap-northeast-1" }, "日本サーバー優先（東京のみ）");
        DialogResult = true;
    }

    private void LateNight_Click(object sender, RoutedEventArgs e)
    {
        Selection = new LaunchPromptSelection(new[] { "ap-northeast-1", "ap-northeast-2" }, "過疎時・安定（東京＋ソウル）");
        DialogResult = true;
    }

    private void LastSettings_Click(object sender, RoutedEventArgs e)
    {
        Selection = new LaunchPromptSelection(_lastRegions, "前回の設定");
        DialogResult = true;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        Selection = null;
        DialogResult = false;
    }
}
