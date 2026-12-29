using System.Text;
using System.Windows;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>セルフチェック診断と hosts の初期化。</summary>
public partial class MainWindow
{
    private async void ResetHosts_Click(object sender, RoutedEventArgs e)
    {
        var res = System.Windows.MessageBox.Show(
            L.T("hosts ファイルを Windows の初期状態へリセットします。\n（他のソフトが hosts に書き込んだ内容も消去されます。管理者承認が必要です）\n実行してよろしいですか？"),
            L.T("hosts リセットの確認"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            var warning = await ServiceIpcClient.RunElevatedResetHostsAsync();
            await RefreshObservedStatusAsync();
            SetFooter(L.T("hosts ファイルを初期状態にリセットしました。"));
            ShowAdminWarning(warning);
        }
        catch (OperationCanceledException)
        {
            SetFooter(L.T("hosts リセットがキャンセルされました。"));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(L.F("リセットに失敗しました:\n{0}", ex.Message), L.T("エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RunDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (!_serviceConnected)
        {
            DiagnosticsOutputBox.Text = L.T("[注意] バックグラウンド機能未接続\n     上部の「バックグラウンド機能をセットアップ」ボタンを押して初回セットアップを完了してください。");
            return;
        }

        DiagnosticsOutputBox.Text = L.T("診断を実行しています...");
        try
        {
            var resp = await _ipcClient.RunDiagnosticsAsync();
            if (!resp.Ok || resp.Diagnostics is null)
            {
                throw new InvalidOperationException(resp.Error ?? L.T("診断結果を取得できませんでした。"));
            }

            var sb = new StringBuilder();
            foreach (var item in resp.Diagnostics)
            {
                sb.AppendLine($"{(item.Passed ? "[OK]" : L.T("[注意]"))} {item.Title}");
                sb.AppendLine($"     {item.Detail}");
            }
            DiagnosticsOutputBox.Text = sb.ToString().TrimEnd();
            SetFooter(L.T("セルフチェック診断が完了しました。"));
        }
        catch (Exception ex)
        {
            DiagnosticsOutputBox.Text = L.F("診断中にエラーが発生しました: {0}", ex.Message);
        }
    }
}
