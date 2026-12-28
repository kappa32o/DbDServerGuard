using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// 実行ファイルの置き場所が、管理者以外に書き換えられない状態かを検査する。
/// 書き換え可能な exe を最上位権限で自動起動すると、UAC なしで管理者権限を奪われるため。
/// </summary>
public static class ProtectedLocationChecker
{
    private const int GenericAll = 0x10000000;
    private const int GenericWrite = 0x40000000;

    /// <summary>対象そのものを置き換え・乗っ取りできる権限。</summary>
    private const int ReplaceRights =
        (int)(FileSystemRights.Delete |
              FileSystemRights.DeleteSubdirectoriesAndFiles |
              FileSystemRights.ChangePermissions |
              FileSystemRights.TakeOwnership) | GenericAll;

    /// <summary>上記に加え、内容の変更やファイル追加ができる権限。</summary>
    private const int ModifyRights =
        ReplaceRights | (int)(FileSystemRights.WriteData | FileSystemRights.AppendData) | GenericWrite;

    private static readonly HashSet<string> TrustedSids = new(StringComparer.Ordinal)
    {
        "S-1-5-18", // SYSTEM
        "S-1-5-32-544", // Administrators
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", // TrustedInstaller
        "S-1-3-0", // CREATOR OWNER（所有者は別途検査する）
        "S-1-3-4", // OWNER RIGHTS（同上）
    };

    /// <summary>問題があれば理由を、安全なら null を返す。確認できない場合も問題ありとして扱う。</summary>
    public static string? FindWeakness(string executablePath)
    {
        try
        {
            var exe = new FileInfo(Path.GetFullPath(executablePath));
            if (exe.FullName.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return $"ネットワーク上の場所です: {exe.FullName}";
            }
            if (!exe.Exists || exe.Directory is not { } appDirectory)
            {
                return $"実行ファイルが見つかりません: {exe.FullName}";
            }

            return InspectAppDirectory(appDirectory) ?? InspectAncestors(appDirectory);
        }
        catch (Exception ex)
        {
            return $"アクセス権を確認できませんでした: {ex.Message}";
        }
    }

    /// <summary>ディレクトリとその親階層が管理者以外に書き換えられない状態かを検査する。</summary>
    public static string? FindDirectoryWeakness(string directoryPath)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(directoryPath));
            if (dir.FullName.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return $"ネットワーク上の場所です: {dir.FullName}";
            }
            if (!dir.Exists)
            {
                return $"フォルダが見つかりません: {dir.FullName}";
            }

            return InspectAppDirectory(dir) ?? InspectAncestors(dir);
        }
        catch (Exception ex)
        {
            return $"アクセス権を確認できませんでした: {ex.Message}";
        }
    }

    /// <summary>作成前の配置先について、親階層の安全性と既存リパースポイントの有無を検査する。</summary>
    public static string? FindTargetAncestorsWeakness(string targetDirectoryPath)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(targetDirectoryPath));
            if (dir.FullName.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return $"ネットワーク上の場所です: {dir.FullName}";
            }
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return $"リンクが含まれています: {dir.FullName}";
            }
            return InspectAncestors(dir);
        }
        catch (Exception ex)
        {
            return $"アクセス権を確認できませんでした: {ex.Message}";
        }
    }

    private static string? InspectAppDirectory(DirectoryInfo appDirectory)
    {
        var weakness = Inspect(appDirectory, ModifyRights);
        if (weakness is not null)
        {
            return weakness;
        }

        // DLL や regions.json の差し替えも防ぐため、フォルダ内のすべてを検査する
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        };
        return appDirectory.EnumerateFileSystemInfos("*", options)
            .Select(item => Inspect(item, ModifyRights))
            .FirstOrDefault(result => result is not null);
    }

    private static string? InspectAncestors(DirectoryInfo appDirectory)
    {
        for (var dir = appDirectory.Parent; dir is not null; dir = dir.Parent)
        {
            var weakness = Inspect(dir, ReplaceRights);
            if (weakness is not null)
            {
                return weakness;
            }
        }
        return null;
    }

    private static string? Inspect(FileSystemInfo item, int dangerousRights)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return $"リンクが含まれています: {item.FullName}";
        }

        FileSystemSecurity security = item is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);

        var owner = security.GetOwner(typeof(SecurityIdentifier))?.Value;
        if (owner is null || !TrustedSids.Contains(owner))
        {
            return $"管理者以外が所有しています: {item.FullName}";
        }

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var isWritable = rules.Cast<FileSystemAccessRule>().Any(rule =>
            rule.AccessControlType == AccessControlType.Allow &&
            (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
            ((int)rule.FileSystemRights & dangerousRights) != 0 &&
            !TrustedSids.Contains(rule.IdentityReference.Value));

        return isWritable ? $"管理者以外が書き換えられます: {item.FullName}" : null;
    }
}
