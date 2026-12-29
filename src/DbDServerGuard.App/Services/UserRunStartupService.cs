using System.IO;
using DbDServerGuard.Core;
using Microsoft.Win32;

namespace DbDServerGuard.App.Services;

/// <summary>
/// 通常権限の UI（DbDServerGuard.exe）を HKCU\...\Run へ登録・解除するサービス。
/// 昇格権限を使わないため UAC 不要かつ環境変数インジェクションによる権限昇格経路を作らない。
/// </summary>
public sealed class UserRunStartupService
{
    public const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "DbDServerGuard";

    public bool IsRegistered()
    {
        var registered = GetRegisteredExecutable();
        if (registered is null)
        {
            return false;
        }
        return string.Equals(registered, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(registered, ServiceIpcClient.InstalledUiExecutable, StringComparison.OrdinalIgnoreCase);
    }

    public string? GetRegisteredExecutable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            var raw = key?.GetValue(ValueName) as string;
            return ExtractExecutablePath(raw);
        }
        catch
        {
            return null;
        }
    }

    public void Enable(string? exePath = null)
    {
        var target = exePath
            ?? (File.Exists(ServiceIpcClient.InstalledUiExecutable)
                ? ServiceIpcClient.InstalledUiExecutable
                : Environment.ProcessPath);

        if (!LocalPathValidator.IsSafeLocalPath(target, requireExeExtension: true) || !File.Exists(target))
        {
            throw new InvalidOperationException(L.T("自動起動に登録する実行ファイルが見つかりません。"));
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true)
            ?? throw new InvalidOperationException(L.T("スタートアップ用レジストリキーを開けませんでした。"));
        key.SetValue(ValueName, BuildCommandLine(Path.GetFullPath(target!)), RegistryValueKind.String);
    }

    public void Disable()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    public static string BuildCommandLine(string executablePath) =>
        $"\"{executablePath}\" {StartupTaskXmlBuilder.MinimizedArgument}";

    public static string? ExtractExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            var close = trimmed.IndexOf('"', 1);
            return close > 1 ? trimmed[1..close] : null;
        }

        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }
}
