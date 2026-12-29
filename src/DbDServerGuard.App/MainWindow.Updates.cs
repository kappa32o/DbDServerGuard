using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

/// <summary>
/// 新しい版の確認、ダウンロード、入れ替え。
/// 確認だけを自動で行い、ダウンロードと入れ替えは利用者がボタンを押したときに限る。
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(24);

    private readonly string _updateDirectory = Path.Combine(App.AppDataDirectory, "updates");
    private UpdateClient? _updateClient;
    private AvailableUpdate? _availableUpdate;
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
    private bool _updateBusy;

    private void InitUpdateUi()
    {
        AppVersionText.Text = $"DbDServerGuard v{UpdateClient.CurrentVersion}";
        CheckForUpdatesCheckBox.IsChecked = _settings.CheckForUpdates;
        if (!UpdateSignature.IsConfigured)
        {
            UpdateSettingsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        _updateClient = new UpdateClient(_httpClient, UpdateSignature.TrustedKeys);
    }

    /// <summary>起動時と、その後 24 時間ごとの自動確認。</summary>
    private async Task CheckForUpdatesIfDueAsync()
    {
        if (_settings.CheckForUpdates && DateTime.UtcNow - _lastUpdateCheckUtc >= UpdateCheckInterval)
        {
            await CheckForUpdatesAsync(manual: false);
        }
    }

    private async void CheckForUpdatesNow_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(manual: true);

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateClient is null || _updateBusy || _isExplicitExit)
        {
            return;
        }

        _updateBusy = true;
        _lastUpdateCheckUtc = DateTime.UtcNow;
        if (manual)
        {
            SetFooter(L.T("アップデートを確認しています..."));
        }
        try
        {
            var result = await _updateClient.CheckAsync(UpdateClient.CurrentVersion);
            if (result.Update is not null)
            {
                ShowUpdateBanner(result.Update);
            }
            else if (manual)
            {
                SetFooter(result.Status == UpdateCheckStatus.UpToDate
                    ? L.T("最新バージョンです。")
                    : L.T("公開されている更新はまだありません。"));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException or IOException)
        {
            // 確認できなくてもアプリは使えるため続行し、理由だけ残す。次は 24 時間後か手動で確認する
            if (!_isExplicitExit)
            {
                SetFooter(L.F("更新を確認できませんでした: {0}", ex.Message));
            }
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private void ShowUpdateBanner(AvailableUpdate update)
    {
        var isNew = _availableUpdate?.Manifest.Version != update.Manifest.Version;
        _availableUpdate = update;
        UpdateBannerText.Text = L.F("v{0} が公開されています（使用中: v{1}）。", update.Manifest.Version, UpdateClient.CurrentVersion);
        UpdateBanner.Visibility = Visibility.Visible;
        if (isNew && !IsVisible)
        {
            ShowTrayBalloon(L.T("新しいバージョンがあります"), L.T("ウィンドウを開くと更新できます。"), WinForms.ToolTipIcon.Info);
        }
    }

    private void DismissUpdate_Click(object sender, RoutedEventArgs e) =>
        UpdateBanner.Visibility = Visibility.Collapsed;

    private void ShowReleaseNotes_Click(object sender, RoutedEventArgs e) => OpenReleasesPage();

    private void OpenReleasesPage()
    {
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(UpdateClient.ReleasesUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            SetFooter(L.F("ブラウザーを開けませんでした: {0}", UpdateClient.ReleasesUrl));
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateClient is null || _availableUpdate is not { } update || _updateBusy || !CanInstallUpdate())
        {
            return;
        }

        _updateBusy = true;
        InstallUpdateButton.IsEnabled = false;
        try
        {
            var progress = new Progress<int>(percent =>
            {
                if (_updateBusy)
                {
                    UpdateBannerText.Text = L.F("v{0} をダウンロードしています... {1}%", update.Manifest.Version, percent);
                }
            });
            await _updateClient.DownloadAsync(update, _updateDirectory, progress);

            // ダウンロード中に DbD を起動した場合は、監視を止めないよう入れ替えない
            if (!CanInstallUpdate())
            {
                ShowUpdateBanner(update);
                return;
            }
            SetFooter(L.T("更新しています（管理者承認ダイアログを確認してください）..."));
            var warning = await RunUpdateInstallerAsync();
            if (_isExplicitExit)
            {
                return;
            }
            ShowAdminWarning(warning);
            StartReplacementInstance(ServiceIpcClient.InstalledUiExecutable);
            await ExplicitExitAsync(isRestart: true);
        }
        catch (OperationCanceledException)
        {
            if (!_isExplicitExit)
            {
                ShowUpdateBanner(update);
                SetFooter(L.T("更新をキャンセルしました。今のバージョンをそのまま使えます。"));
            }
        }
        catch (Exception ex)
        {
            if (!_isExplicitExit)
            {
                ShowUpdateBanner(update);
                SetFooter(L.F("更新に失敗しました: {0}", ex.Message));
                System.Windows.MessageBox.Show(L.F("更新に失敗しました: {0}", ex.Message), L.T("エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
                await RefreshObservedStatusAsync();
            }
        }
        finally
        {
            _updateBusy = false;
            InstallUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 入れ替えの間は監視を止める。サービスの停止を異常と表示しないためと、
    /// 自分の EXE が入れ替わったあとに、余計な処理を動かさないため。
    /// </summary>
    private async Task<string?> RunUpdateInstallerAsync()
    {
        _tickTimer.Stop();
        _dbqTimer.Stop();
        try
        {
            return await ServiceIpcClient.RunElevatedUpdateAsync(_updateDirectory);
        }
        catch
        {
            if (!_isExplicitExit)
            {
                _tickTimer.Start();
                _dbqTimer.Start();
            }
            throw;
        }
    }

    private bool CanInstallUpdate()
    {
        if (_gameWatcher.IsGameRunning)
        {
            System.Windows.MessageBox.Show(
                L.T("DbD の起動中は更新できません。DbD を終了してから、もう一度押してください。"),
                "DbDServerGuard", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (!_serviceConnected || _serviceVersionComparison != ServiceVersionComparison.Match ||
            !File.Exists(ServiceIpcClient.InstalledServiceExecutable))
        {
            var open = System.Windows.MessageBox.Show(
                L.T("アプリから更新するには、今のバージョンのバックグラウンド機能が動いている必要があります。\n先に「設定・診断」タブの「バックグラウンド機能をセットアップ／更新」を行うか、GitHub から新しいバージョンをダウンロードしてください。\n\nダウンロードページを開きますか？"),
                "DbDServerGuard", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (open == MessageBoxResult.Yes)
            {
                OpenReleasesPage();
            }
            return false;
        }

        return !IsRegionsJsonEdited() || System.Windows.MessageBox.Show(
            L.T("編集した regions.json は、更新すると初期状態に戻ります。残したい場合は、先にバックアップを取ってください。\n\n更新を続けますか？"),
            "DbDServerGuard", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private static bool IsRegionsJsonEdited()
    {
        var (installed, error) = RegionCatalog.LoadOrBuiltIn(ServiceIpcClient.InstalledRegionsPath);
        return error is not null || JsonSerializer.Serialize(installed) != JsonSerializer.Serialize(RegionCatalog.LoadBuiltIn());
    }

    /// <summary>更新後の最初の起動で、使い終わったダウンロードを消す。</summary>
    private void DeleteFinishedDownloads()
    {
        try
        {
            UpdateClient.DeleteDownloads(_updateDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 残っても次のダウンロードの前に消すため、続行する
            SetFooter(L.F("使い終わった更新ファイルを削除できませんでした: {0}", ex.Message));
        }
    }
}
