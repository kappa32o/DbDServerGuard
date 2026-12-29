using System.Windows;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

/// <summary>サーバー優先設定（hosts）の適用・解除と、DbD 起動時の確認画面。</summary>
public partial class MainWindow
{
    private async Task<ApplyOutcome> ApplyPresetAsync(IEnumerable<string> regionCodes)
    {
        var set = regionCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _regionItems)
        {
            item.IsSelected = set.Contains(item.Code);
        }
        return await ApplySelectedAsync();
    }

    private async Task ShowLaunchPromptAsync()
    {
        if (_launchPromptOpen) return;
        _launchPromptOpen = true;
        try
        {
            var lastRegions = L.Regions.Sort(_catalog.SanitizeAllowed(_settings.SelectedRegions)).ToList();
            if (!PresetRegions.IsAvailable && lastRegions.Count == 0)
            {
                SetFooter(L.T("優先するサーバーがまだ選ばれていません。"));
                return;
            }
            var lastDisplay = string.Join(" / ", lastRegions.Select(_catalog.GetShortName));

            var dialog = new LaunchPromptWindow(
                lastRegions,
                lastDisplay,
                _settings.AutoDisableOnGameExit);

            if (IsVisible)
            {
                dialog.Owner = this;
            }

            var accepted = dialog.ShowDialog() == true;
            if (accepted && dialog.Selection is LaunchPromptSelection sel)
            {
                var outcome = await ApplyPresetAsync(sel.RegionCodes);
                var notification = ApplyNotification.For(outcome, sel.Label);
                ShowTrayBalloon(
                    notification.Title,
                    notification.Body,
                    notification.IsWarning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
            }
            else
            {
                SetFooter(L.T("DbD起動確認: 今回はブロックを有効化しませんでした。"));
            }
        }
        finally
        {
            _launchPromptOpen = false;
        }
    }

    private async Task<ApplyOutcome> ApplySelectedAsync()
    {
        if (!_serviceConnected)
        {
            System.Windows.MessageBox.Show(
                L.T("バックグラウンド機能に接続できていません。上部の「バックグラウンド機能をセットアップ」ボタンを押して初回セットアップを完了してください。"),
                L.T("バックグラウンド機能未接続"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return ApplyOutcome.Failed;
        }

        var selectedCodes = _regionItems.Where(r => r.IsSelected).Select(r => r.Code).ToList();
        var plan = BlockPlan.Create(selectedCodes, _catalog);

        if (plan is null)
        {
            System.Windows.MessageBox.Show(L.T("少なくとも1つのリージョンを選択してください。"), "DbDServerGuard", MessageBoxButton.OK, MessageBoxImage.Warning);
            return ApplyOutcome.NoRegionSelected;
        }

        ApplyButton.IsEnabled = false;
        SetFooter(L.T("サーバー優先設定（hosts）を適用しています..."));

        try
        {
            var resp = await _ipcClient.ApplyAsync(plan.AllowedRegions);
            if (!resp.Ok)
            {
                throw new InvalidOperationException(resp.Error ?? L.T("サービスからの応答が不正でした。"));
            }

            _settings.SelectedRegions = plan.AllowedRegions.ToList();
            _settings.Save(_settingsPath);

            if (resp.Status is not null)
            {
                ApplyServiceStatusDto(resp.Status);
            }
            else
            {
                await RefreshObservedStatusAsync();
            }

            SetFooter(L.F("適用完了（許可: {0}）", string.Join(", ", L.Regions.Sort(plan.AllowedRegions).Select(_catalog.GetShortName))));
            return ApplyOutcome.Applied;
        }
        catch (OperationCanceledException)
        {
            await RefreshObservedStatusAsync();
            return ApplyOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            await RefreshObservedStatusAsync();
            System.Windows.MessageBox.Show(L.F("適用中にエラーが発生しました:\n{0}", ex.Message), L.T("適用エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
            SetFooter(L.F("適用エラー: {0}", ex.Message));
            return ApplyOutcome.Failed;
        }
        finally
        {
            ApplyButton.IsEnabled = true;
        }
    }

    private async Task DisableAllAsync()
    {
        try
        {
            var resp = await _ipcClient.DisableAllAsync();
            if (!resp.Ok)
            {
                await RefreshObservedStatusAsync();
                throw new InvalidOperationException(resp.Error ?? L.T("解除に失敗しました。"));
            }
            _serviceConnected = true;
            UpdateServiceVersionState(resp.ServiceVersion);
            UpdateServiceAvailabilityUi();
            if (resp.Status is not null)
            {
                ApplyServiceStatusDto(resp.Status);
            }
            else
            {
                await RefreshObservedStatusAsync();
            }
            SetFooter(string.IsNullOrWhiteSpace(resp.Warning)
                ? L.T("通常モードへ戻し、DNSをフラッシュしました。")
                : L.F("通常モードへ戻しました（注意: {0}）", resp.Warning));
        }
        catch (Exception ex)
        {
            await RefreshObservedStatusAsync();
            System.Windows.MessageBox.Show(L.F("解除中にエラーが発生しました:\n{0}", ex.Message), L.T("解除エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PresetPrimary_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(PresetRegions.PrimaryOnly);

    private async void PresetPrimaryBackup_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(PresetRegions.PrimaryAndBackup);

    private async void ApplySelected_Click(object sender, RoutedEventArgs e) =>
        await ApplySelectedAsync();

    private async void DisableAll_Click(object sender, RoutedEventArgs e) =>
        await DisableAllAsync();

    private async void TestLaunchPrompt_Click(object sender, RoutedEventArgs e)
    {
        await ShowLaunchPromptAsync();
    }
}
