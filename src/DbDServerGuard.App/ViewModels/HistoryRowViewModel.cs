namespace DbDServerGuard.App;

public sealed class HistoryRowViewModel
{
    public string StartedText { get; set; } = string.Empty;
    public string DurationText { get; set; } = string.Empty;
    public string PingText { get; set; } = "—";
    public string RegionText { get; set; } = string.Empty;
    public string ServerIp { get; set; } = string.Empty;
    public string CheckText { get; set; } = string.Empty;
}
