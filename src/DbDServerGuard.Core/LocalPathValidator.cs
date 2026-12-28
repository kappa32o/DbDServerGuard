namespace DbDServerGuard.Core;

/// <summary>
/// ローカルドライブの安全な絶対パス検証。
/// UI と LocalSystem サービスの双方で共有する。
/// </summary>
public static class LocalPathValidator
{
    /// <summary>
    /// ローカルドライブ上の安全な絶対パスかを検証する。
    /// UNC パス（\\server\share）やデバイスパス経由の SMB/NTLM 認証漏洩、相対パス、リパースポイントを拒否する。
    /// </summary>
    public static bool IsSafeLocalPath(string? path, bool requireExeExtension = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (trimmed.Any(char.IsControl))
        {
            return false;
        }
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }
        if (trimmed.Length < 3 ||
            !char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch
        {
            return false;
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }
        if (requireExeExtension && !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (SafeFileIo.IsReparsePoint(full))
        {
            return false;
        }

        return true;
    }
}
