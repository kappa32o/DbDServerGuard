using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// Windowsの hosts ファイルを権限・属性を壊さず安全に読み書きし、DNSキャッシュをフラッシュする。
/// </summary>
public sealed class WindowsHostsService
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Latin1 = Encoding.Latin1;

    private const int MaxBackups = 20;
    private const int MaxHostsFileBytes = 16 * 1024 * 1024;

    private readonly string _backupDirectory;

    public string HostsPath { get; }

    public WindowsHostsService(string backupDirectory, string? customPath = null)
    {
        _backupDirectory = backupDirectory;
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            HostsPath = customPath;
        }
        else
        {
            HostsPath = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
        }
    }

    public sealed record DecodedHosts(string Text, bool IsLatin1);

    public DecodedHosts Read()
    {
        if (!File.Exists(HostsPath))
        {
            return new DecodedHosts(string.Empty, IsLatin1: false);
        }

        SafeFileIo.EnsureNoReparsePoint(HostsPath);
        var info = new FileInfo(HostsPath);
        if (info.Length > MaxHostsFileBytes)
        {
            throw new InvalidDataException(L.F("hosts ファイルが想定サイズ上限（{0} バイト）を超えています。", MaxHostsFileBytes));
        }

        var bytes = File.ReadAllBytes(HostsPath);
        try
        {
            return new DecodedHosts(StrictUtf8.GetString(bytes), IsLatin1: false);
        }
        catch (DecoderFallbackException)
        {
            return new DecodedHosts(Latin1.GetString(bytes), IsLatin1: true);
        }
    }

    /// <summary>
    /// 管理ブロックを適用（blockInner != null）または解除（blockInner == null）する。
    /// ファイルが他プロセスにロックされている場合は短時間リトライする。
    /// </summary>
    public bool SetBlock(string? blockInner, RegionCatalog catalog)
    {
        var managed = catalog.GetManagedHosts();
        return RetryWhileInUse(() =>
        {
            var current = Read();
            var updated = HostsBlockEngine.WriteBlock(current.Text, blockInner, managed, "\r\n");
            if (updated == current.Text)
            {
                return false;
            }

            var bytes = current.IsLatin1
                ? Latin1.GetBytes(updated)
                : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(updated);
            BackUpCurrentFile();
            WriteInPlace(HostsPath, bytes);
            return true;
        });
    }

    /// <summary>
    /// 書き換え前の hosts を保存する。同じ内容が保存済みなら何もしない。
    /// 保存に失敗した場合は例外を投げ、呼び出し元の書き換えを中止させる。
    /// </summary>
    private void BackUpCurrentFile()
    {
        if (!File.Exists(HostsPath))
        {
            return;
        }

        SafeFileIo.EnsureNoReparsePoint(HostsPath);
        var bytes = File.ReadAllBytes(HostsPath);
        var hash = Convert.ToHexString(SHA256.HashData(bytes))[..12];
        SafeFileIo.EnsureNoReparsePoint(_backupDirectory);
        Directory.CreateDirectory(_backupDirectory);
        SafeFileIo.EnsureNoReparsePoint(_backupDirectory);
        if (Directory.EnumerateFiles(_backupDirectory, $"hosts-*-{hash}.bak").Any())
        {
            return;
        }

        var name = $"hosts-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{hash}.bak";
        SafeFileIo.WriteAllBytesAtomic(Path.Combine(_backupDirectory, name), bytes);
        DeleteOldBackups();
    }

    private void DeleteOldBackups()
    {
        SafeFileIo.EnsureNoReparsePoint(_backupDirectory);
        var expired = Directory.EnumerateFiles(_backupDirectory, "hosts-*.bak")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .Skip(MaxBackups)
            .ToList();
        foreach (var path in expired)
        {
            try
            {
                if (!SafeFileIo.IsReparsePoint(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 古いバックアップが残るだけなので、hosts の書き換えは続ける
            }
        }
    }

    /// <summary>
    /// hostsファイルをWindowsの初期状態へ戻す。
    /// </summary>
    public void ResetToDefault()
    {
        var bytes = new UTF8Encoding(false).GetBytes(HostsBlockEngine.DefaultWindowsHosts());
        RetryWhileInUse(() =>
        {
            BackUpCurrentFile();
            WriteInPlace(HostsPath, bytes);
            return true;
        });
    }

    /// <summary>
    /// ファイルを削除・置換せずその場で上書きすることで、NTFS権限や隠し・システム属性を保持する。
    /// </summary>
    public static void WriteInPlace(string path, byte[] bytes)
    {
        SafeFileIo.EnsureNoReparsePoint(path);
        var existed = File.Exists(path);
        var originalAttrs = existed ? File.GetAttributes(path) : FileAttributes.Normal;
        var wasReadOnly = (originalAttrs & FileAttributes.ReadOnly) != 0;

        if (wasReadOnly)
        {
            File.SetAttributes(path, originalAttrs & ~FileAttributes.ReadOnly);
        }

        try
        {
            using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            fs.Position = 0;
            fs.Write(bytes, 0, bytes.Length);
            fs.SetLength(bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        finally
        {
            if (wasReadOnly)
            {
                try
                {
                    File.SetAttributes(path, originalAttrs);
                }
                catch
                {
                    // 読み取り専用属性の復元に失敗しても書き込み自体は完了しているため握りつぶす
                }
            }
        }
    }

    /// <summary>
    /// WindowsのDNSリゾルバキャッシュを即時フラッシュする。
    /// </summary>
    public void FlushDnsCache()
    {
        try
        {
            _ = DnsFlushResolverCache();
        }
        catch
        {
            // API呼び出し失敗時は無視（hosts反映自体は継続）
        }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint DnsFlushResolverCache();

    private static T RetryWhileInUse<T>(Func<T> action)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                return action();
            }
            catch (IOException ex) when (IsSharingOrLockViolation(ex))
            {
                Thread.Sleep(200);
            }
        }
        return action();
    }

    private static bool IsSharingOrLockViolation(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33)
        return code is 32 or 33;
    }
}
