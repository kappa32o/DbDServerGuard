using System.Windows;
using DbDServerGuard.App.Services;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>各リージョンの Ping を測り、優先と予備のリージョンを選ぶ画面。</summary>
public partial class RegionSetupWindow : Window
{
    private sealed record Choice(string Code, string Label);

    private readonly RegionCatalog _catalog;
    private readonly CancellationTokenSource _closed = new();
    private IReadOnlyDictionary<string, int?> _measured = new Dictionary<string, int?>();
    private bool _isUpdating;
    private bool _userSelected;

    public RegionPreference? Selection { get; private set; }

    public RegionSetupWindow(RegionCatalog catalog, RegionPreference current, bool restartsAfterSave)
    {
        InitializeComponent();
        _catalog = catalog;
        RestartHintText.Visibility = restartsAfterSave ? Visibility.Visible : Visibility.Collapsed;
        ShowChoices(current.Primary, current.Backup);

        // 選択済みの人が開いたときは、計測しても選択を勝手に変えない
        Loaded += async (_, _) => await MeasureAsync(selectNearest: current.Primary is null);
        Closed += (_, _) => _closed.Cancel();
    }

    private void ShowChoices(string? primary, string? backup)
    {
        var choices = _catalog.Regions
            .OrderBy(r => _measured.GetValueOrDefault(r.Code) ?? int.MaxValue)
            .Select(r => new Choice(r.Code, _measured.GetValueOrDefault(r.Code) is int ms
                ? $"{_catalog.GetShortName(r.Code)}  -  {GamePing.FromMeasured(ms)} ms"
                : _catalog.GetShortName(r.Code)))
            .ToList();

        _isUpdating = true;
        PrimaryComboBox.ItemsSource = choices;
        BackupComboBox.ItemsSource = choices;
        PrimaryComboBox.SelectedValue = primary;
        BackupComboBox.SelectedValue = backup;
        _isUpdating = false;
        UpdateSaveButton();
    }

    private async void Measure_Click(object sender, RoutedEventArgs e)
    {
        _userSelected = false;
        await MeasureAsync(selectNearest: true);
    }

    private async Task MeasureAsync(bool selectNearest)
    {
        MeasureButton.IsEnabled = false;
        StatusText.Text = L.T("各サーバーの Ping を測っています...");
        try
        {
            _measured = await RegionPingCalibratorService.MeasureAllAsync(_catalog, _closed.Token);
            var nearest = NearestRegionSelector.Select(_measured);

            // 計測中に利用者が自分で選んだら、その選択を優先する
            var useNearest = selectNearest && !_userSelected && nearest is not null;
            ShowChoices(
                useNearest ? nearest!.Primary.Code : PrimaryComboBox.SelectedValue as string,
                useNearest ? nearest!.Backup?.Code : BackupComboBox.SelectedValue as string);
            StatusText.Text = Describe(nearest);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // 計測中に画面を閉じただけなので、知らせることはない
        }
        catch (Exception ex)
        {
            StatusText.Text = L.F("Ping を測れませんでした。一覧から選んでください。（{0}）", ex.Message);
        }
        finally
        {
            MeasureButton.IsEnabled = true;
        }
    }

    private string Describe(NearestRegions? nearest)
    {
        if (nearest is null)
        {
            return L.T("どのサーバーの Ping も測れませんでした。一覧から選んでください。");
        }
        var name = _catalog.GetShortName(nearest.Primary.Code);
        var ping = GamePing.FromMeasured(nearest.Primary.MeasuredMs);
        return nearest.Unmeasured.Count == 0
            ? L.F("一番近いサーバーは {0}（{1} ms）です。", name, ping)
            : L.F("測れた中で一番近いサーバーは {0}（{1} ms）です。測れなかったサーバー: {2}", name, ping,
                string.Join(", ", nearest.Unmeasured.Select(_catalog.GetShortName)));
    }

    private void Selection_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isUpdating) return;
        _userSelected = true;
        UpdateSaveButton();
    }

    private void UpdateSaveButton() =>
        SaveButton.IsEnabled = PrimaryComboBox.SelectedValue is string primary &&
                               BackupComboBox.SelectedValue is string backup &&
                               primary != backup;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Selection = new RegionPreference((string)PrimaryComboBox.SelectedValue, (string)BackupComboBox.SelectedValue);
        DialogResult = true;
    }
}
