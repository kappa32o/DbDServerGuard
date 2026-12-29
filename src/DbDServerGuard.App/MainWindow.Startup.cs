using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>
/// 通常権限でのログオン自動起動（HKCU\Run）と、LocalSystem バックグラウンド機能のセットアップ・更新・削除。
/// 初回起動時はサービス導入・自動常駐・Program Files 版への切替を 1 画面（実質 2 クリック）で完結させる。
/// </summary>
public partial class MainWindow
{
    private static string StartupDialogTitle => L.T("自動起動・バックグラウンド機能");

    private async Task HandleFirstRunPromptAsync()
    {
        if (_isExplicitExit || _settings.StartupPromptShown)
        {
            return;
        }

        // 1. サービス未接続なら、初回セットアップ（配置＋サービス登録＋自動常駐）を 1 画面で案内する
        if (!_serviceConnected)
        {
            var dlg = new FirstRunStartupWindow(needsServiceSetup: true);
            if (IsLoaded) dlg.Owner = this;
            if (dlg.ShowDialog() != true)
            {
                MarkStartupPromptShown();
                SetFooter(L.T("セットアップは後回しにしました（上部のボタンからいつでも実行できます）。"));
                return;
            }

            var installed = await RunServiceSetupAsync(enableAutoStartAfterInstall: dlg.EnableAutoStart);
            if (installed)
            {
                MarkStartupPromptShown();
            }
            return;
        }

        // 2. サービスはすでに導入済みで、初回常駐確認だけ未表示の場合
        if (_startupService.GetRegisteredExecutable() is not null)
        {
            MarkStartupPromptShown();
            return;
        }

        var startupDlg = new FirstRunStartupWindow(needsServiceSetup: false);
        if (IsLoaded) startupDlg.Owner = this;
        if (startupDlg.ShowDialog() != true)
        {
            MarkStartupPromptShown();
            SetFooter(L.T("自動常駐はオフのまま開始しました（後から「設定・診断」タブで有効化できます）。"));
            return;
        }

        if (RunStartupAction(EnableStartup))
        {
            MarkStartupPromptShown();
        }
    }

    private void MarkStartupPromptShown()
    {
        _settings.StartupPromptShown = true;
        _settings.Save(_settingsPath);
    }

    private void StartupOnLogonCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        RunStartupAction(StartupOnLogonCheckBox.IsChecked == true ? EnableStartup : DisableStartup);
    }

    private bool RunStartupAction(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, StartupDialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _isLoadingUi = true;
            StartupOnLogonCheckBox.IsChecked = _startupService.IsRegistered();
            _isLoadingUi = false;
        }
    }

    private void DisableStartup()
    {
        _startupService.Disable();
        SetFooter(L.T("Windows起動時の自動トレイ常駐（通常権限）を解除しました。"));
    }

    private void EnableStartup()
    {
        _startupService.Enable();
        SetFooter(L.T("Windows起動時の自動トレイ常駐を登録しました（次回ログオン時から UAC なしで自動起動）。"));
    }

    private async void SetupService_Click(object sender, RoutedEventArgs e)
    {
        // UAC 自体が明示的な確認になるため、事前の二重確認ダイアログは挟まない
        await RunServiceSetupAsync(enableAutoStartAfterInstall: null);
    }

    /// <summary>
    /// バックグラウンド機能の配置・登録・起動を実行する。
    /// 配置元から起動していた場合は確認ポップアップを挟まず自動で Program Files 版へ切り替える。
    /// </summary>
    private async Task<bool> RunServiceSetupAsync(bool? enableAutoStartAfterInstall)
    {
        SetupServiceButton.IsEnabled = false;
        SetFooter(L.T("バックグラウンド機能をセットアップしています（管理者承認ダイアログを確認してください）..."));
        try
        {
            var warning = await ServiceIpcClient.RunElevatedInstallAsync(AppContext.BaseDirectory);
            _serviceConnected = true;
            UpdateServiceAvailabilityUi();
            await RefreshObservedStatusAsync();
            SetFooter(L.T("バックグラウンド機能のセットアップと起動が完了しました。"));
            ShowAdminWarning(warning);

            if (enableAutoStartAfterInstall == true)
            {
                try
                {
                    _startupService.Enable(ServiceIpcClient.InstalledUiExecutable);
                    _isLoadingUi = true;
                    StartupOnLogonCheckBox.IsChecked = _startupService.IsRegistered();
                    _isLoadingUi = false;
                }
                catch
                {
                    // 自動起動登録のみ失敗してもサービス導入自体は完了しているため継続
                }
            }
            else if (_startupService.GetRegisteredExecutable() is not null &&
                     File.Exists(ServiceIpcClient.InstalledUiExecutable))
            {
                try { _startupService.Enable(ServiceIpcClient.InstalledUiExecutable); } catch { }
            }

            var currentExe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(currentExe) &&
                !string.Equals(Path.GetFullPath(currentExe), ServiceIpcClient.InstalledUiExecutable, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(ServiceIpcClient.InstalledUiExecutable))
            {
                MarkStartupPromptShown();
                StartReplacementInstance(ServiceIpcClient.InstalledUiExecutable);

                _ = Dispatcher.InvokeAsync(() => ExplicitExitAsync());
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            SetFooter(L.T("バックグラウンド機能のセットアップがキャンセルされました。"));
            return false;
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(L.F("セットアップに失敗しました:\n{0}", ex.Message), StartupDialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            SetFooter(L.F("セットアップ失敗: {0}", ex.Message));
            return false;
        }
        finally
        {
            SetupServiceButton.IsEnabled = true;
        }
    }

    /// <summary>このアプリの終了を待ってから立ち上がる、次のアプリを起動する。</summary>
    private static void StartReplacementInstance(string executable)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
        };
        psi.ArgumentList.Add(App.WaitForExitArgument);
        psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var launched = Process.Start(psi);
    }

    /// <summary>管理操作は成功したが確認できなかった点があるとき、見落とさないようダイアログで伝える。</summary>
    private static void ShowAdminWarning(string? warning)
    {
        if (warning is not null)
        {
            System.Windows.MessageBox.Show(warning, StartupDialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void UninstallService_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            L.T("サーバー優先設定（hosts）を通常モードへ戻し、\nバックグラウンド機能（DbDServerGuardService）と自動起動登録を削除します。\n\n実行しますか？（管理者承認が必要です）"),
            StartupDialogTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        SetFooter(L.T("バックグラウンド機能をアンインストールしています..."));
        try
        {
            var warning = await ServiceIpcClient.RunElevatedUninstallAsync();
            try { _startupService.Disable(); } catch { }

            _isLoadingUi = true;
            StartupOnLogonCheckBox.IsChecked = false;
            _isLoadingUi = false;

            _serviceConnected = false;
            _serviceVersionComparison = ServiceVersionComparison.Match;
            _connectedServiceVersion = null;
            UpdateServiceAvailabilityUi();
            SetFooter(L.T("バックグラウンド機能と自動起動登録を削除しました（hosts も通常モードへ戻しました）。"));
            ShowAdminWarning(warning);
        }
        catch (OperationCanceledException)
        {
            SetFooter(L.T("アンインストールがキャンセルされました。"));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(L.F("サービスの削除に失敗しました:\n{0}", ex.Message), StartupDialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            SetFooter(L.F("サービス削除失敗: {0}", ex.Message));
        }
    }
}
