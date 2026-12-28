using System.IO;
using System.Windows;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>リージョン一覧、稼働状況・待ち時間の取得、regions.json の編集と再読み込み。</summary>
public partial class MainWindow
{
    private void RebuildRegionItems()
    {
        var selected = _settings.SelectedRegions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _regionItems.Clear();
        foreach (var region in _catalog.Regions)
        {
            var vm = new RegionItemViewModel(region)
            {
                IsSelected = selected.Contains(region.Code),
            };
            UpdateRegionOnlineVm(vm);
            _regionItems.Add(vm);
        }
    }

    private void UpdateRegionOnlineVm(RegionItemViewModel vm)
    {
        if (_regionOnlineStatus is null || !_regionOnlineStatus.OnlineByRegion.TryGetValue(vm.Code, out var online))
        {
            vm.OnlineBadge = "確認中";
            vm.OnlineColor = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        }
        else if (online)
        {
            vm.OnlineBadge = "● 稼働中";
            vm.OnlineColor = (System.Windows.Media.Brush)FindResource("SuccessBrush");
        }
        else
        {
            vm.OnlineBadge = "● 停止中";
            vm.OnlineColor = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
    }

    private async Task RefreshExternalDataAsync()
    {
        try
        {
            var statusTask = _dbqClient.FetchRegionStatusAsync();
            var tokyoQueueTask = _dbqClient.FetchQueueTimeAsync("ap-northeast-1");
            await Task.WhenAll(statusTask, tokyoQueueTask);

            _regionOnlineStatus = statusTask.Result;
            foreach (var item in _regionItems)
            {
                UpdateRegionOnlineVm(item);
            }

            if (_regionOnlineStatus?.UpdatedUnixSeconds is long ts)
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
                DbqUpdatedText.Text = $"稼働情報更新: {local:HH:mm}";
            }

            if (tokyoQueueTask.Result is QueueEstimate q)
            {
                TokyoQueueText.Text = $"キラー: {DeadByQueueClient.FormatSecondsJa(q.KillerSeconds)}  /  サバイバー: {DeadByQueueClient.FormatSecondsJa(q.SurvivorSeconds)}";
            }
            else
            {
                TokyoQueueText.Text = "キラー: 取得失敗  /  サバイバー: 取得失敗";
            }
        }
        catch
        {
            TokyoQueueText.Text = "Dead by Queue へ接続できませんでした";
        }
    }

    private async void RefreshQueue_Click(object sender, RoutedEventArgs e)
    {
        TokyoQueueText.Text = "更新中...";
        await RefreshExternalDataAsync();
    }

    private async void OpenRegionsJson_Click(object sender, RoutedEventArgs e)
    {
        var isInProgramFiles = _regionsJsonPath.StartsWith(
            ServiceIpcClient.ProgramFilesDirectory,
            StringComparison.OrdinalIgnoreCase);

        Func<string, Task>? elevatedSave = isInProgramFiles
            ? async jsonText =>
            {
                var tempPath = Path.Combine(_appDataDir, "pending-regions.json");
                try
                {
                    SafeFileIo.WriteAllTextAtomic(tempPath, jsonText);
                    await ServiceIpcClient.RunElevatedSaveRegionsAsync(tempPath);
                }
                finally
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
            : null;

        var editor = new RegionsJsonEditorWindow(_regionsJsonPath, elevatedSave) { Owner = this };
        if (editor.ShowDialog() == true && editor.SavedCatalog is not null)
        {
            _catalog = editor.SavedCatalog;
            RebuildRegionItems();
            await RefreshObservedStatusAsync();
            SetFooter($"regions.json を保存して再読み込みしました（{_catalog.Regions.Count}リージョン）。");
        }
    }

    private async void ReloadRegionsJson_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _catalog = RegionCatalog.LoadFromFile(_regionsJsonPath);
            RebuildRegionItems();
            await RefreshObservedStatusAsync();
            SetFooter($"regions.json を再読み込みしました（{_catalog.Regions.Count}リージョン）。");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"regions.json の読み込みに失敗しました:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
