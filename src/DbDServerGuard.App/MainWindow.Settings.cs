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
        _settings.CheckForUpdates = CheckForUpdatesCheckBox.IsChecked == true;
        if (!_settings.ShowLobbyOverlay)
        {
            _lobbyOverlay.HideIfNotPreview();
        }
        _settings.Save(_settingsPath);
        SetFooter(L.T("設定を保存しました。"));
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
                SetFooter(L.F("高Ping閾値を手動で {0}ms 以上へ変更しました（自動調整OFF）。", val));
            }
        }
        else
        {
            HighPingThresholdTextBox.Text = _settings.HighPingThresholdMs.ToString();
            SetFooter(L.T("高Ping閾値は 10〜300 の数値で入力してください。"));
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
            SetFooter(L.T("閾値の自動調整をOFFにしました（手動指定の値が維持されます）。"));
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
            PingCalibrationStatusText.Text = L.T("回線の計測: %primary%と%backup%の Ping を計測中...");
        }

        try
        {
            var result = await _pingCalibrator.CalibrateAsync(L.Regions, _settings.HighPingThresholdMs);
            _settings.MeasuredPrimaryPingMs = result.PrimaryMs;
            _settings.MeasuredBackupPingMs = result.BackupMs;

            if (result.PrimaryMs.HasValue)
            {
                _settings.HighPingThresholdMs = result.Decision.ThresholdMs;
                _settings.AutoPingThreshold = true;
                _settings.Save(_settingsPath);

                _isLoadingUi = true;
                HighPingThresholdTextBox.Text = _settings.HighPingThresholdMs.ToString();
                AutoPingThresholdCheckBox.IsChecked = true;
                _isLoadingUi = false;
            }

            PingCalibrationStatusText.Text = L.F("回線の計測: {0}", result.Decision.Summary);
            if (!silent)
            {
                SetFooter(L.F("回線の計測が終わりました（{0}）", result.Decision.Summary));
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                PingCalibrationStatusText.Text = L.F("回線の計測に失敗しました: {0}", ex.Message);
                SetFooter(L.F("回線を計測できませんでした: {0}", ex.Message));
            }
        }
    }

    private void UpdatePingCalibrationStatusLabel()
    {
        if (_settings.MeasuredPrimaryPingMs.HasValue)
        {
            var backupText = _settings.MeasuredBackupPingMs.HasValue
                ? $"{GamePing.FromMeasured(_settings.MeasuredBackupPingMs.Value)}ms"
                : L.T("未計測");
            var mode = _settings.AutoPingThreshold ? L.T("自動調整ON") : L.T("手動指定");
            PingCalibrationStatusText.Text =
                L.F("直近の実測: %primary% {0}ms / %backup% {1}（現在: {2}ms 以上・{3}）", GamePing.FromMeasured(_settings.MeasuredPrimaryPingMs.Value), backupText, _settings.HighPingThresholdMs, mode);
        }
        else
        {
            PingCalibrationStatusText.Text = _settings.AutoPingThreshold
                ? L.T("回線の計測: 起動時に%primary%と%backup%の Ping を測り、閾値を自動で調整します")
                : L.F("手動設定中（現在: {0}ms 以上）", _settings.HighPingThresholdMs);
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
            SetFooter(L.F("オーバーレイの表示位置を「{0}」に変更しました。", item.Content));
        }
    }

    private void TestLobbyOverlay_Click(object sender, RoutedEventArgs e)
    {
        HighPingThreshold_LostFocus(sender, e);
        _lobbyOverlay.ShowPreview(_settings.HighPingThresholdMs, _settings.OverlayPosition);
        SetFooter(L.T("ロビーオーバーレイを 5 秒間テスト表示しています。"));
    }

    /// <summary>画面の文言は起動時に決まるため、言語を変えたら確認のうえ再起動する。</summary>
    private async void LanguageComboBox_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || LanguageComboBox.SelectedItem is not LanguageInfo language || language == L.Current.Language)
        {
            return;
        }

        // 確認は、これから使う言語で読めるようにする
        MessageBoxResult answer;
        using (L.UseScope(new LocalizationContext(language, language.DefaultRegions)))
        {
            answer = System.Windows.MessageBox.Show(
                L.T("言語を変えるため、アプリを再起動しますか？\n\n優先する地域が初期設定のままなら、その言語の地域に切り替わります。適用中のサーバー優先設定（hosts）は変わりません。"),
                "DbDServerGuard",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
        }
        if (answer != MessageBoxResult.Yes)
        {
            _isLoadingUi = true;
            LanguageComboBox.SelectedItem = L.Current.Language;
            _isLoadingUi = false;
            return;
        }

        await SaveAndRestartAsync(() => _settings.ChangeLanguage(language));
    }

    /// <summary>優先する地域に関わる表示を、設定の有無と地域の組に合わせる。</summary>
    private void ApplyRegionPreferenceToUi()
    {
        if (!L.Regions.CanIdentifyBackupByPing)
        {
            WarnHighPingCheckBox.Content = L.T("推定Pingが閾値以上なら警告を出す（既定ON）");
        }
        if (!PresetRegions.IsAvailable)
        {
            PresetHeadingText.Text = L.T("優先するサーバーがまだ選ばれていません。");
            PresetPrimaryButton.Visibility = Visibility.Collapsed;
            PresetPrimaryBackupButton.Visibility = Visibility.Collapsed;
            PrimaryQueueBorder.Visibility = Visibility.Collapsed;
            ChooseRegionsButton.Visibility = Visibility.Visible;
        }
    }

    private async void ChooseRegions_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RegionSetupWindow(_catalog, L.Regions, restartsAfterSave: true) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Selection is RegionPreference regions && regions != L.Regions)
        {
            await SaveAndRestartAsync(() => _settings.ChangeRegions(regions));
        }
    }

    /// <summary>設定を変えて保存し、アプリを起動し直す。画面の文言は作成時に決まるため。</summary>
    private async Task SaveAndRestartAsync(Action change)
    {
        try
        {
            change();
            _settings.Save(_settingsPath);
            StartReplacementInstance(Environment.ProcessPath
                ?? throw new InvalidOperationException(L.T("実行中のアプリの場所を確認できませんでした。")));
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                L.F("アプリを再起動できませんでした。手動で起動し直してください:\n{0}", ex.Message),
                L.T("エラー"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }
        await ExplicitExitAsync(isRestart: true);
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
