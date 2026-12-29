using System.ComponentModel;
using System.Drawing;
using System.Windows;
using DbDServerGuard.Core;
using WinForms = System.Windows.Forms;

namespace DbDServerGuard.App;

/// <summary>タスクトレイの表示と、トレイへの格納・完全終了。</summary>
public partial class MainWindow
{
    private void InitTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        _trayStatusMenuItem = new WinForms.ToolStripMenuItem(L.T("状態: 確認中")) { Enabled = false };
        menu.Items.Add(_trayStatusMenuItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(L.T("ウィンドウを開く"), null, (_, _) => RestoreFromTray());
        if (PresetRegions.IsAvailable)
        {
            menu.Items.Add(L.T("%primary%のみ（適用）"), null, async (_, _) => await ApplyPresetAsync(PresetRegions.PrimaryOnly));
            menu.Items.Add(L.T("%primary%＋%backup%（適用）"), null, async (_, _) => await ApplyPresetAsync(PresetRegions.PrimaryAndBackup));
        }
        menu.Items.Add(L.T("すべて解除"), null, async (_, _) => await DisableAllAsync());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(L.T("完全終了"), null, (_, _) => _ = ExplicitExitAsync());

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "DbDServerGuard",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void UpdateTrayStatus(string badgeText)
    {
        if (_trayStatusMenuItem is not null)
        {
            _trayStatusMenuItem.Text = L.F("状態: {0}", badgeText);
        }
        if (_trayIcon is not null)
        {
            var tip = $"DbDServerGuard - {badgeText}";
            _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        }
    }

    private void ShowTrayBalloon(string title, string text, WinForms.ToolTipIcon icon)
    {
        try
        {
            _trayIcon?.ShowBalloonTip(4000, title, text, icon);
        }
        catch
        {
            // 無視
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async Task ExplicitExitAsync(bool isRestart = false)
    {
        if (_isExplicitExit)
        {
            return;
        }
        _isExplicitExit = true;
        _tickTimer.Stop();
        _dbqTimer.Stop();

        foreach (var conn in _matchTracker.FinishAll())
        {
            if (conn.IsMatch)
            {
                RecordFinishedMatch(conn);
            }
        }

        if (!isRestart && _settings.AutoDisableOnAppExit && _serviceConnected && _lastStatus.Health != ProtectionHealth.Disabled)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var resp = await _ipcClient.DisableAllAsync(cts.Token);
                if (!resp.Ok)
                {
                    System.Windows.MessageBox.Show(
                        L.F("終了時の自動解除でエラーが発生しました（一部の設定が残っている可能性があります）:\n{0}", resp.Error),
                        L.T("終了時の自動解除エラー"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(
                    L.F("終了時の自動解除でエラーが発生しました（一部の設定が残っている可能性があります）:\n{0}", ex.Message),
                    L.T("終了時の自動解除エラー"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        try { _lobbyOverlay.Close(); } catch { }
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _httpClient.Dispose();

        Close();
        System.Windows.Application.Current.Shutdown();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                ShowTrayBalloon(L.T("タスクトレイで待機中"), L.T("右クリックから状態確認・解除・完全終了ができます。"), WinForms.ToolTipIcon.Info);
            }
        }
    }

    private async void ExplicitExitButton_Click(object sender, RoutedEventArgs e) =>
        await ExplicitExitAsync();
}
