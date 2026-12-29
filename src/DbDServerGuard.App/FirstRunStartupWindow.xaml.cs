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
            CardTitleText.Text = L.T("有効にするとできること");
            Bullet1Text.Text = L.T("・PC を起動すると、UAC の確認なしでタスクトレイに常駐します。");
            Bullet2Text.Text = L.T("・DbD を起動すると、「%primary%のみ」「%primary%＋%backup%」などの接続モードを選ぶ画面が出ます。");
            Bullet3Text.Text = L.T("・DbD を終了すると、ブロックは自動で解除されます。");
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
