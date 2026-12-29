using System.ComponentModel;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

public sealed class RegionItemViewModel : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _onlineBadge = L.T("確認中");
    private System.Windows.Media.Brush _onlineColor = System.Windows.Media.Brushes.Gray;

    public string Code { get; }
    public string DisplayTitle { get; }
    public string SubLabel { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public string OnlineBadge
    {
        get => _onlineBadge;
        set
        {
            if (_onlineBadge == value) return;
            _onlineBadge = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OnlineBadge)));
        }
    }

    public System.Windows.Media.Brush OnlineColor
    {
        get => _onlineColor;
        set
        {
            _onlineColor = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OnlineColor)));
        }
    }

    public RegionItemViewModel(RegionEntry entry)
    {
        Code = entry.Code;
        DisplayTitle = L.T(entry.NameJa);
        SubLabel = $"{L.T(entry.Group)} · {entry.Code}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
