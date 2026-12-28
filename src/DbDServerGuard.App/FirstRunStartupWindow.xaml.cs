using System.Windows;

namespace DbDServerGuard.App;

public partial class FirstRunStartupWindow : Window
{
    public bool EnableAutoStart => EnableAutoStartCheckBox.IsChecked == true;

    public FirstRunStartupWindow(bool needsServiceSetup = false)
    {
        InitializeComponent();

        if (!needsServiceSetup)
        {
            Title = "初回設定 - Windows 起動時の自動常駐";
            HeadingText.Text = "Windows 起動時に自動でトレイ常駐しますか？";
            CardTitleText.Text = "有効にすると便利になること";
            Bullet1Text.Text = "・PC を起動すると UAC 確認なしでタスクトレイに静かに待機します。";
            Bullet2Text.Text = "・DbD を起動した瞬間に「東京のみ」「東京＋ソウル」などの接続モード確認画面が自動で出ます。";
            Bullet3Text.Text = "・DbD を終了すると自動でブロック設定が元に戻ります。";
            EnableAutoStartCheckBox.Visibility = Visibility.Collapsed;
            EnableAutoStartCheckBox.IsChecked = true;
            SkipButton.Content = "今はしない";
            PrimaryButton.Content = "有効にする（おすすめ）";
        }
    }

    private void Enable_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
