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
        foreach (var region in _catalog.Regions.OrderBy(r => L.Regions.IsPrimary(r.Code) ? 0 : 1))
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
            vm.OnlineBadge = L.T("確認中");
            vm.OnlineColor = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        }
        else if (online)
        {
            vm.OnlineBadge = L.T("● 稼働中");
            vm.OnlineColor = (System.Windows.Media.Brush)FindResource("SuccessBrush");
        }
        else
        {
            vm.OnlineBadge = L.T("● 停止中");
            vm.OnlineColor = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
    }

    private async Task RefreshExternalDataAsync()
    {
        try
        {
            var statusTask = _dbqClient.FetchRegionStatusAsync();
            var primaryQueueTask = L.Regions.Primary is string primary
                ? _dbqClient.FetchQueueTimeAsync(primary)
                : Task.FromResult<QueueEstimate?>(null);
            await Task.WhenAll(statusTask, primaryQueueTask);

            _regionOnlineStatus = statusTask.Result;
            foreach (var item in _regionItems)
            {
                UpdateRegionOnlineVm(item);
            }

            if (_regionOnlineStatus?.UpdatedUnixSeconds is long ts)
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
                DbqUpdatedText.Text = L.F("稼働情報更新: {0:HH:mm}", local);
            }

            if (primaryQueueTask.Result is QueueEstimate q)
            {
                PrimaryQueueText.Text = L.F("キラー: {0}  /  サバイバー: {1}", DeadByQueueClient.FormatSecondsJa(q.KillerSeconds), DeadByQueueClient.FormatSecondsJa(q.SurvivorSeconds));
            }
            else
            {
                PrimaryQueueText.Text = L.T("キラー: 取得失敗  /  サバイバー: 取得失敗");
            }
        }
        catch
        {
            PrimaryQueueText.Text = L.T("Dead by Queue へ接続できませんでした");
        }
    }

    private async void RefreshQueue_Click(object sender, RoutedEventArgs e)
    {
        PrimaryQueueText.Text = L.T("更新中...");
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
            SetFooter(L.F("regions.json を保存して再読み込みしました（{0}リージョン）。", _catalog.Regions.Count));
        }
    }

    private async void ReloadRegionsJson_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _catalog = RegionCatalog.LoadFromFile(_regionsJsonPath);
            RebuildRegionItems();
            await RefreshObservedStatusAsync();
            SetFooter(L.F("regions.json を再読み込みしました（{0}リージョン）。", _catalog.Regions.Count));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(L.F("regions.json の読み込みに失敗しました:\n{0}", ex.Message), L.T("エラー"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
