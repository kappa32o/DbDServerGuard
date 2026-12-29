using System.IO;
using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>
/// regions.json をアプリ内で安全に閲覧・検証・保存する内蔵ダイアログ。
/// Program Files 配下への保存は呼び出し元から渡される都度 UAC 保存処理経由で行う。
/// </summary>
public partial class RegionsJsonEditorWindow : Window
{
    private const int MaxRegionsFileBytes = 512 * 1024;

    private readonly string _regionsJsonPath;
    private readonly Func<string, Task>? _elevatedSaveAsync;

    public RegionCatalog? SavedCatalog { get; private set; }

    public RegionsJsonEditorWindow(string regionsJsonPath, Func<string, Task>? elevatedSaveAsync = null)
    {
        InitializeComponent();
        _regionsJsonPath = regionsJsonPath;
        _elevatedSaveAsync = elevatedSaveAsync;
        PathText.Text = L.F("対象ファイル: {0}", _regionsJsonPath);
        LoadCurrentContent();
    }

    private void LoadCurrentContent()
    {
        try
        {
            if (File.Exists(_regionsJsonPath))
            {
                JsonEditorBox.Text = SafeFileIo.ReadAllTextBounded(_regionsJsonPath, MaxRegionsFileBytes);
                ValidationStatusText.Text = L.T("ファイルを読み込みました。");
            }
            else
            {
                JsonEditorBox.Text = string.Empty;
                ValidationStatusText.Text = L.T("ファイルがまだ存在しません。保存すると新規作成されます。");
            }
        }
        catch (Exception ex)
        {
            JsonEditorBox.IsReadOnly = true;
            ValidationStatusText.Text = L.F("読み込みエラー: {0}", ex.Message);
        }
    }

    private void Validate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var parsed = RegionCatalog.Parse(JsonEditorBox.Text);
            ValidationStatusText.Text = L.F("検証 OK（選択可能 {0} リージョン / 常時ブロック {1} リージョン）", parsed.Regions.Count, parsed.AlwaysBlocked.Count);
        }
        catch (Exception ex)
        {
            ValidationStatusText.Text = L.F("検証エラー: {0}", ex.Message);
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var parsed = RegionCatalog.Parse(JsonEditorBox.Text);
            if (_elevatedSaveAsync is not null)
            {
                await _elevatedSaveAsync(JsonEditorBox.Text);
            }
            else
            {
                SafeFileIo.WriteAllTextAtomic(_regionsJsonPath, JsonEditorBox.Text);
            }
            SavedCatalog = parsed;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            ValidationStatusText.Text = L.T("管理者権限の承認がキャンセルされたため、保存を中止しました。");
        }
        catch (Exception ex)
        {
            ValidationStatusText.Text = L.F("保存できませんでした: {0}", ex.Message);
            System.Windows.MessageBox.Show(
                L.F("内容に問題があるか、保存に失敗しました:\n{0}", ex.Message),
                L.T("regions.json の保存エラー"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
