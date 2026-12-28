using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>設定の変更、回線速度の自動計測、オーバーレイ位置、テーマ。</summary>
public partial class MainWindow
{
    private void SettingsOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settings.PromptOnGameLaunch = PromptOnGameLaunchCheckBox.IsChecked == true;
        _settings.AutoDisableOnGameExit = AutoDisableGameExitCheckBox.IsChecked == true;
        _settings.AutoDisableOnAppExit = AutoDisableAppExitCheckBox.IsChecked == true;
        _settings.WarnOnForeignLobby = WarnForeignLobbyCheckBox.IsChecked == true;
        _settings.WarnSoundEnabled = WarnSoundCheckBox.IsChecked == true;
        _settings.WarnOnUnknownRegion = WarnUnknownRegionCheckBox.IsChecked == true;
        _settings.WarnOnHighPing = WarnHighPingCheckBox.IsChecked == true;
        _settings.ShowLobbyOverlay = ShowLobbyOverlayCheckBox.IsChecked == true;
        if (!_settings.ShowLobbyOverlay)
        {
            _lobbyOverlay.HideIfNotPreview();
        }
        _settings.Save(_settingsPath);
        SetFooter("設定を保存しました。");
    }

    private void HighPingThreshold_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (int.TryParse(HighPingThresholdTextBox.Text.Trim(), out var val) && val is >= 10 and <= 300)
        {
            if (val != _settings.HighPingThresholdMs)
            {
                _settings.HighPingThresholdMs = val;
                _settings.AutoPingThreshold = false;
                _isLoadingUi = true;
                AutoPingThresholdCheckBox.IsChecked = false;
                _isLoadingUi = false;
                _settings.Save(_settingsPath);
                UpdatePingCalibrationStatusLabel();
                SetFooter($"高Ping閾値を手動で {val}ms 以上へ変更しました（自動調整OFF）。");
            }
        }
        else
        {
            HighPingThresholdTextBox.Text = _settings.HighPingThresholdMs.ToString();
            SetFooter("高Ping閾値は 10〜300 の数値で入力してください。");
        }
    }

    private async void AutoPingThresholdCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settings.AutoPingThreshold = AutoPingThresholdCheckBox.IsChecked == true;
        _settings.Save(_settingsPath);
        UpdatePingCalibrationStatusLabel();

        if (_settings.AutoPingThreshold)
        {
            await CalibratePingThresholdAsync(silent: false);
        }
        else
        {
            SetFooter("閾値の自動調整をOFFにしました（手動指定の値が維持されます）。");
        }
    }

    private async void CalibratePingNow_Click(object sender, RoutedEventArgs e)
    {
        await CalibratePingThresholdAsync(silent: false);
    }

    private async Task CalibratePingThresholdAsync(bool silent)
    {
        if (!silent)
        {
            PingCalibrationStatusText.Text = "回線自動計測: 東京・ソウルサーバーへ計測中...";
        }

        try
        {
            var result = await _pingCalibrator.CalibrateAsync(_settings.HighPingThresholdMs);
            _settings.MeasuredTokyoPingMs = result.TokyoMs;
            _settings.MeasuredSeoulPingMs = result.SeoulMs;

            if (result.TokyoMs.HasValue)
            {
                _settings.HighPingThresholdMs = result.Decision.ThresholdMs;
                _settings.AutoPingThreshold = true;
                _settings.Save(_settingsPath);

                _isLoadingUi = true;
                HighPingThresholdTextBox.Text = _settings.HighPingThresholdMs.ToString();
                AutoPingThresholdCheckBox.IsChecked = true;
                _isLoadingUi = false;
            }

            PingCalibrationStatusText.Text = $"回線自動計測: {result.Decision.Summary}";
            if (!silent)
            {
                SetFooter($"回線キャリブレーション完了（{result.Decision.Summary}）");
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                PingCalibrationStatusText.Text = $"回線自動計測に失敗: {ex.Message}";
                SetFooter($"回線キャリブレーション失敗: {ex.Message}");
            }
        }
    }

    private void UpdatePingCalibrationStatusLabel()
    {
        if (_settings.MeasuredTokyoPingMs.HasValue)
        {
            var seoulText = _settings.MeasuredSeoulPingMs.HasValue
                ? $"{GamePing.FromMeasured(_settings.MeasuredSeoulPingMs.Value)}ms"
                : "未計測";
            var mode = _settings.AutoPingThreshold ? "自動調整ON" : "手動指定";
            PingCalibrationStatusText.Text =
                $"直近の実測: 東京 {GamePing.FromMeasured(_settings.MeasuredTokyoPingMs.Value)}ms / ソウル {seoulText}（現在: {_settings.HighPingThresholdMs}ms 以上・{mode}）";
        }
        else
        {
            PingCalibrationStatusText.Text = _settings.AutoPingThreshold
                ? "回線自動計測: 起動時に東京・ソウルを実測して閾値を自動調整します"
                : $"手動設定中（現在: {_settings.HighPingThresholdMs}ms 以上）";
        }
    }

    private void SelectOverlayPositionCombo(string pos)
    {
        foreach (var obj in OverlayPositionComboBox.Items)
        {
            if (obj is System.Windows.Controls.ComboBoxItem item &&
                string.Equals(item.Tag as string, pos, StringComparison.OrdinalIgnoreCase))
            {
                OverlayPositionComboBox.SelectedItem = item;
                return;
            }
        }
        OverlayPositionComboBox.SelectedIndex = 0;
    }

    private void OverlayPositionComboBox_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (OverlayPositionComboBox.SelectedItem is System.Windows.Controls.ComboBoxItem item &&
            item.Tag is string tag)
        {
            _settings.OverlayPosition = tag;
            _settings.Save(_settingsPath);
            SetFooter($"オーバーレイの表示位置を「{item.Content}」に変更しました。");
        }
    }

    private void TestLobbyOverlay_Click(object sender, RoutedEventArgs e)
    {
        HighPingThreshold_LostFocus(sender, e);
        _lobbyOverlay.ShowPreview(_settings.HighPingThresholdMs, _settings.OverlayPosition);
        SetFooter("ロビーオーバーレイを 5 秒間テスト表示しています。");
    }

    private async void ThemeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _settings.DarkTheme = DarkThemeCheckBox.IsChecked == true;
        _settings.Save(_settingsPath);
        ((App)System.Windows.Application.Current).ApplyTheme(_settings.DarkTheme);
        await RefreshObservedStatusAsync();
        foreach (var item in _regionItems)
        {
            UpdateRegionOnlineVm(item);
        }
    }
}
