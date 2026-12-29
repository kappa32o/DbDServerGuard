using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

public partial class FirstRunStartupWindow : Window
{
    public bool EnableAutoStart => EnableAutoStartCheckBox.IsChecked == true;

    public FirstRunStartupWindow(bool needsServiceSetup = false)
    {
        InitializeComponent();

        if (!needsServiceSetup)
        {
            Title = L.T("初回設定 - Windows 起動時の自動常駐");
            HeadingText.Text = L.T("Windows 起動時に自動でトレイ常駐しますか？");
            CardTitleText.Text = L.T("有効にすると便利になること");
            Bullet1Text.Text = L.T("・PC を起動すると UAC 確認なしでタスクトレイに静かに待機します。");
            Bullet2Text.Text = L.T("・DbD を起動した瞬間に「%primary%のみ」「%primary%＋%backup%」などの接続モード確認画面が自動で出ます。");
            Bullet3Text.Text = L.T("・DbD を終了すると自動でブロック設定が元に戻ります。");
            EnableAutoStartCheckBox.Visibility = Visibility.Collapsed;
            EnableAutoStartCheckBox.IsChecked = true;
            SkipButton.Content = L.T("今はしない");
            PrimaryButton.Content = L.T("有効にする（おすすめ）");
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
