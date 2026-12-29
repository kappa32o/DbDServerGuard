using System.Windows;
using DbDServerGuard.Core;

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
            LastSettingsSummaryText.Text = L.F("許可リージョン: {0}", lastRegionsDisplay);
        }

        if (!PresetRegions.IsAvailable)
        {
            PrimaryOnlyButton.Visibility = Visibility.Collapsed;
            LateNightButton.Visibility = Visibility.Collapsed;
            QuestionText.Text = L.T("接続モードを選んでください（クリックすると即座に適用されます）。");
        }

        AutoDisableHintText.Text = autoDisableOnGameExit
            ? L.T("※DbD終了を検知すると自動でブロックが解除されます（設定タブで変更可能）")
            : L.T("※DbD終了時の自動解除は現在OFFになっています（設定タブで変更可能）");
    }

    private void PrimaryOnly_Click(object sender, RoutedEventArgs e)
    {
        Selection = new LaunchPromptSelection(PresetRegions.PrimaryOnly, L.T("%primaryCountry%サーバー優先（%primary%のみ）"));
        DialogResult = true;
    }

    private void LateNight_Click(object sender, RoutedEventArgs e)
    {
        Selection = new LaunchPromptSelection(PresetRegions.PrimaryAndBackup, L.T("過疎時・安定（%primary%＋%backup%）"));
        DialogResult = true;
    }

    private void LastSettings_Click(object sender, RoutedEventArgs e)
    {
        Selection = new LaunchPromptSelection(_lastRegions, L.T("前回の設定"));
        DialogResult = true;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        Selection = null;
        DialogResult = false;
    }
}
