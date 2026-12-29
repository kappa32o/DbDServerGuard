using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>ネットワーク状態のダッシュボードと仕組み図。</summary>
public partial class MainWindow
{
    private void UpdateNetworkDashboard(
        string? connectionPhaseLabel = null,
        string? connectionRegionLabel = null,
        int? estimatedPingMs = null,
        bool isOutsideAllowed = false,
        bool isHighPing = false,
        bool isUnknownRegion = false)
    {
        var snap = NetworkDashboardBuilder.Build(
            _serviceConnected,
            _snifferRunning,
            _snifferBackend,
            _gameWatcher.IsGameRunning,
            _lastStatus,
            _catalog,
            connectionPhaseLabel,
            connectionRegionLabel,
            estimatedPingMs,
            isOutsideAllowed,
            isHighPing,
            isUnknownRegion);

        ApplyDashboardNode(NwNodeGameBorder, NwNodeGameDot, NwNodeGameText, snap.GameNode);
        ApplyDashboardNode(NwNodeHostsBorder, NwNodeHostsDot, NwNodeHostsText, snap.HostsNode);
        ApplyDashboardNode(NwNodeServerBorder, NwNodeServerDot, NwNodeServerText, snap.ServerNode);

        NwArrow1.Foreground = GetToneBrush(snap.Arrow1Tone);
        NwArrow2.Foreground = GetToneBrush(snap.Arrow2Tone);

        NwServiceBadgeText.Text = snap.ServiceBadgeText;
        NwServiceBadgeText.Foreground = GetToneBrush(snap.ServiceBadgeTone);
        NwServiceBadgeBorder.Background = GetToneBgBrush(snap.ServiceBadgeTone);
    }

    private void ApplyDashboardNode(
        System.Windows.Controls.Border border,
        System.Windows.Shapes.Ellipse dot,
        System.Windows.Controls.TextBlock subtitle,
        DashboardNodeState state)
    {
        var fg = GetToneBrush(state.Tone);
        border.Background = GetToneBgBrush(state.Tone);
        border.BorderBrush = state.Tone == DashboardTone.Muted
            ? (System.Windows.Media.Brush)FindResource("BorderBrushSubtle")
            : fg;
        dot.Fill = fg;
        subtitle.Text = state.Subtitle;
        subtitle.Foreground = fg;
    }

    private System.Windows.Media.Brush GetToneBrush(DashboardTone tone) => tone switch
    {
        DashboardTone.Success => (System.Windows.Media.Brush)FindResource("SuccessBrush"),
        DashboardTone.Warning => (System.Windows.Media.Brush)FindResource("WarningBrush"),
        DashboardTone.Danger => (System.Windows.Media.Brush)FindResource("DangerBrush"),
        _ => (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
    };

    private System.Windows.Media.Brush GetToneBgBrush(DashboardTone tone) => tone switch
    {
        DashboardTone.Success => (System.Windows.Media.Brush)FindResource("SuccessBgBrush"),
        DashboardTone.Warning => (System.Windows.Media.Brush)FindResource("WarningBgBrush"),
        DashboardTone.Danger => (System.Windows.Media.Brush)FindResource("DangerBgBrush"),
        _ => (System.Windows.Media.Brush)FindResource("MutedBadgeBgBrush"),
    };

    private void ShowHowItWorks_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new HowItWorksWindow { Owner = this };
        dlg.ShowDialog();
    }

    private void ShowFeedback_Click(object sender, RoutedEventArgs e) =>
        new FeedbackWindow { Owner = this }.ShowDialog();
}
