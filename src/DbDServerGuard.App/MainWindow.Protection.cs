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
            var lastRegions = _catalog.SanitizeAllowed(_settings.SelectedRegions).ToList();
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
                SetFooter("DbD起動確認: 今回はブロックを有効化しませんでした。");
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
                "バックグラウンド機能に接続できていません。上部の「バックグラウンド機能をセットアップ」ボタンを押して初回セットアップを完了してください。",
                "バックグラウンド機能未接続",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return ApplyOutcome.Failed;
        }

        var selectedCodes = _regionItems.Where(r => r.IsSelected).Select(r => r.Code).ToList();
        var plan = BlockPlan.Create(selectedCodes, _catalog);

        if (plan is null)
        {
            System.Windows.MessageBox.Show("少なくとも1つのリージョンを選択してください。", "DbDServerGuard", MessageBoxButton.OK, MessageBoxImage.Warning);
            return ApplyOutcome.NoRegionSelected;
        }

        ApplyButton.IsEnabled = false;
        SetFooter("サーバー優先設定（hosts）を適用しています...");

        try
        {
            var resp = await _ipcClient.ApplyAsync(plan.AllowedRegions);
            if (!resp.Ok)
            {
                throw new InvalidOperationException(resp.Error ?? "サービスからの応答が不正でした。");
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

            SetFooter($"適用完了（許可: {string.Join(", ", plan.AllowedRegions.Select(_catalog.GetShortName))}）");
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
            System.Windows.MessageBox.Show($"適用中にエラーが発生しました:\n{ex.Message}", "適用エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            SetFooter($"適用エラー: {ex.Message}");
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
                throw new InvalidOperationException(resp.Error ?? "解除に失敗しました。");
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
                ? "通常モードへ戻し、DNSをフラッシュしました。"
                : $"通常モードへ戻しました（注意: {resp.Warning}）");
        }
        catch (Exception ex)
        {
            await RefreshObservedStatusAsync();
            System.Windows.MessageBox.Show($"解除中にエラーが発生しました:\n{ex.Message}", "解除エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PresetTokyoOnly_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(new[] { "ap-northeast-1" });

    private async void PresetTokyoSeoul_Click(object sender, RoutedEventArgs e) =>
        await ApplyPresetAsync(new[] { "ap-northeast-1", "ap-northeast-2" });

    private async void ApplySelected_Click(object sender, RoutedEventArgs e) =>
        await ApplySelectedAsync();

    private async void DisableAll_Click(object sender, RoutedEventArgs e) =>
        await DisableAllAsync();

    private async void TestLaunchPrompt_Click(object sender, RoutedEventArgs e)
    {
        await ShowLaunchPromptAsync();
    }
}
