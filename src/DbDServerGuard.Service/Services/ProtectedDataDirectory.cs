using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// 管理者権限プロセスが安全に読み書きできるデータ保存先（%ProgramData%\DbDServerGuard）を用意・検証し、
/// 必要に応じて旧保存先（%LOCALAPPDATA%\DbDServerGuard）から設定と履歴を安全に移行する。
/// </summary>
public static class ProtectedDataDirectory
{
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DbDServerGuard");

    private static readonly HashSet<string> TrustedOwnerSids = new(StringComparer.Ordinal)
    {
        "S-1-5-18", // SYSTEM
        "S-1-5-32-544", // Administrators
        "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", // TrustedInstaller
    };

    /// <summary>
    /// 管理者・SYSTEM のみ書き込み可能なデータディレクトリを初期化してパスを返す。
    /// 既存フォルダの所有者が管理者・SYSTEM 以外なら中身を信用せず退避して作り直す。
    /// 親や対象にリパースポイントが含まれる場合は安全のため例外を投げる。
    /// </summary>
    public static string EnsureProtectedDirectory(string? targetPath = null)
    {
        var dirPath = Path.GetFullPath(targetPath ?? DefaultPath);
        SafeFileIo.EnsureNoReparsePoint(dirPath);

        if (Directory.Exists(dirPath))
        {
            QuarantineIfUntrustedOwner(dirPath);
        }

        if (!Directory.Exists(dirPath))
        {
            Directory.CreateDirectory(dirPath);
        }

        SafeFileIo.EnsureNoReparsePoint(dirPath);
        HardenDirectoryAcl(dirPath);

        var weakness = ProtectedLocationChecker.FindDirectoryWeakness(dirPath);
        if (weakness is not null)
        {
            throw new InvalidOperationException($"データ保存先のセキュリティ確保に失敗しました: {weakness}");
        }

        return dirPath;
    }

    /// <summary>
    /// 既存ディレクトリの所有者が SYSTEM / Administrators / TrustedInstaller 以外であれば
    /// 事前に置かれた偽キャッシュ等を信用しないよう別名へ退避し、true を返す。
    /// </summary>
    public static bool QuarantineIfUntrustedOwner(string dirPath)
    {
        var dirInfo = new DirectoryInfo(dirPath);
        if (!dirInfo.Exists)
        {
            return false;
        }
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"リパースポイントを含むフォルダは使用できません: {dirPath}");
        }

        var sec = dirInfo.GetAccessControl(AccessControlSections.Owner);
        var owner = sec.GetOwner(typeof(SecurityIdentifier))?.Value;
        if (owner is not null && TrustedOwnerSids.Contains(owner))
        {
            return false;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(dirInfo.FullName);
        var quarantinePath = $"{trimmed}.untrusted-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        Directory.Move(trimmed, quarantinePath);
        return true;
    }

    /// <summary>
    /// 指定ディレクトリおよび配下を Administrators 所有・Administrators / SYSTEM のみフルコントロールへ固定する。
    /// </summary>
    public static void HardenDirectoryAcl(string directoryPath, bool allowUsersRead = false)
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        var dirInfo = new DirectoryInfo(directoryPath);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"リパースポイントには ACL を適用できません: {directoryPath}");
        }

        var security = new DirectorySecurity();
        security.SetOwner(admins);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            system,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            admins,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        if (allowUsersRead)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                users,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        dirInfo.SetAccessControl(security);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        };

        foreach (var item in dirInfo.EnumerateFileSystemInfos("*", options))
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"配下にリパースポイントが含まれています: {item.FullName}");
            }

            if (item is DirectoryInfo subDir)
            {
                var subSec = subDir.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                subSec.SetOwner(admins);
                subSec.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                foreach (FileSystemAccessRule rule in subSec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
                {
                    subSec.RemoveAccessRule(rule);
                }
                subDir.SetAccessControl(subSec);
            }
            else if (item is FileInfo file)
            {
                var fileSec = file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                fileSec.SetOwner(admins);
                fileSec.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                foreach (FileSystemAccessRule rule in fileSec.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
                {
                    fileSec.RemoveAccessRule(rule);
                }
                file.SetAccessControl(fileSec);
            }
        }
    }
}
