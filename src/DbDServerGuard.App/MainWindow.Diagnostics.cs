using System.Text;
using System.Windows;
using DbDServerGuard.App.Services;

namespace DbDServerGuard.App;

/// <summary>セルフチェック診断と hosts の初期化。</summary>
public partial class MainWindow
{
    private async void ResetHosts_Click(object sender, RoutedEventArgs e)
    {
        var res = System.Windows.MessageBox.Show(
            "hosts ファイルを Windows の初期状態へリセットします。\n" +
            "（他のソフトが hosts に書き込んだ内容も消去されます。管理者承認が必要です）\n" +
            "実行してよろしいですか？",
            "hosts リセットの確認",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            var warning = await ServiceIpcClient.RunElevatedResetHostsAsync();
            await RefreshObservedStatusAsync();
            SetFooter("hosts ファイルを初期状態にリセットしました。");
            ShowAdminWarning(warning);
        }
        catch (OperationCanceledException)
        {
            SetFooter("hosts リセットがキャンセルされました。");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"リセットに失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RunDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (!_serviceConnected)
        {
            DiagnosticsOutputBox.Text = "[注意] バックグラウンド機能未接続\n     上部の「バックグラウンド機能をセットアップ」ボタンを押して初回セットアップを完了してください。";
            return;
        }

        DiagnosticsOutputBox.Text = "診断を実行しています...";
        try
        {
            var resp = await _ipcClient.RunDiagnosticsAsync();
            if (!resp.Ok || resp.Diagnostics is null)
            {
                throw new InvalidOperationException(resp.Error ?? "診断結果を取得できませんでした。");
            }

            var sb = new StringBuilder();
            foreach (var item in resp.Diagnostics)
            {
                sb.AppendLine($"{(item.Passed ? "[OK]" : "[注意]")} {item.Title}");
                sb.AppendLine($"     {item.Detail}");
            }
            DiagnosticsOutputBox.Text = sb.ToString().TrimEnd();
            SetFooter("セルフチェック診断が完了しました。");
        }
        catch (Exception ex)
        {
            DiagnosticsOutputBox.Text = $"診断中にエラーが発生しました: {ex.Message}";
        }
    }
}
