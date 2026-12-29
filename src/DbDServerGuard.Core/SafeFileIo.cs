using System.Security.Cryptography;
using System.Text;

namespace DbDServerGuard.Core;

/// <summary>
/// シンボリックリンク・ジャンクション経由のファイル改ざんやサイズ超過を防ぐ安全なファイル I/O ヘルパー。
/// </summary>
public static class SafeFileIo
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>対象パスまたは存在する親ディレクトリがリパースポイント（シンボリックリンク等）であれば例外を投げる。</summary>
    public static void EnsureNoReparsePoint(string path, bool checkParent = true)
    {
        var fullPath = Path.GetFullPath(path);
        if (checkParent)
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && IsReparsePoint(dir))
            {
                throw new IOException(L.F("リパースポイント（リンク）を含むフォルダへの操作は拒否されました: {0}", dir));
            }
        }

        if (IsReparsePoint(fullPath))
        {
            throw new IOException(L.F("リパースポイント（リンク）への操作は拒否されました: {0}", fullPath));
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return false;
            }
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 予測困難な一時ファイルを CreateNew で生成してから原子的置換を行う。
    /// 既存のシンボリックリンク上書き（TOCTOU）を防ぐ。
    /// </summary>
    public static void WriteAllTextAtomic(string path, string content, Encoding? encoding = null)
    {
        var bytes = (encoding ?? Utf8NoBom).GetBytes(content);
        WriteAllBytesAtomic(path, bytes);
    }

    public static void WriteAllBytesAtomic(string path, byte[] bytes)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            if (IsReparsePoint(dir))
            {
                throw new IOException(L.F("リパースポイント（リンク）を含むフォルダへの書き込みは拒否されました: {0}", dir));
            }
            Directory.CreateDirectory(dir);
            if (IsReparsePoint(dir))
            {
                throw new IOException(L.F("リパースポイント（リンク）を含むフォルダへの書き込みは拒否されました: {0}", dir));
            }
        }

        if (IsReparsePoint(fullPath))
        {
            throw new IOException(L.F("リパースポイント（リンク）への上書きは拒否されました: {0}", fullPath));
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        var tmpPath = $"{fullPath}.{token}.tmp";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (IsReparsePoint(fullPath))
            {
                throw new IOException(L.F("リパースポイント（リンク）への上書きは拒否されました: {0}", fullPath));
            }

            File.Move(tmpPath, fullPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    /// <summary>リパースポイントを拒否し、最大バイト数上限付きでテキストファイルを読み込む。</summary>
    public static string ReadAllTextBounded(string path, int maxBytes)
    {
        EnsureNoReparsePoint(path);
        var info = new FileInfo(path);
        if (info.Length > maxBytes)
        {
            throw new InvalidDataException(L.F("ファイルサイズが上限（{0} バイト）を超えています: {1}", maxBytes, path));
        }
        return File.ReadAllText(path);
    }
}
