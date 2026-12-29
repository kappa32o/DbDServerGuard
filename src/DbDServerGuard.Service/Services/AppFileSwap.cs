using System.IO;
using System.Security.Cryptography;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// 配置済みファイルの入れ替え。Windows では起動中の EXE を上書きできないが、名前は変えられるため、
/// 前の版を退避名へ変えてから新しい版を置く。失敗したときは退避したファイルを元の名前へ戻す。
/// </summary>
internal sealed class AppFileSwap
{
    private const string BackupMarker = ".old-";

    private readonly string _suffix = BackupMarker + Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
    private readonly List<(string Destination, string? Backup)> _replaced = new();

    public bool ReplacedExisting => _replaced.Any(r => r.Backup is not null);

    public void Replace(string source, string destination)
    {
        string? backup = null;
        if (File.Exists(destination))
        {
            backup = destination + _suffix;
            File.Move(destination, backup);
        }
        // コピーが途中で失敗しても戻せるよう、先に記録する
        _replaced.Add((destination, backup));
        File.Copy(source, destination, overwrite: false);
    }

    public void Rollback()
    {
        var failures = new List<Exception>();
        foreach (var (destination, backup) in Enumerable.Reverse(_replaced))
        {
            try
            {
                if (File.Exists(destination))
                {
                    // 新しい版がまだ動いていても元の名前を空けられるよう、消さずに名前を変える
                    File.Move(destination, $"{destination}{_suffix}-new");
                }
                if (backup is not null)
                {
                    File.Move(backup, destination);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 残りのファイルも戻してから、まとめて失敗を伝える
                failures.Add(ex);
            }
        }
        DeleteBackups("-new");
        if (failures.Count > 0)
        {
            throw new AggregateException("前の版のファイルを戻せませんでした。", failures);
        }
    }

    public void Commit() => DeleteBackups(string.Empty);

    private void DeleteBackups(string extra)
    {
        foreach (var (destination, _) in _replaced)
        {
            TryDelete(destination + _suffix + extra);
        }
    }

    /// <summary>前回の入れ替えで、起動中だったために消せなかったファイルを片付ける。</summary>
    public static void DeleteLeftovers(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*" + BackupMarker + "*").ToList())
        {
            var name = Path.GetFileName(path);
            if (ServiceInstaller.IsAppFile(name[..name.LastIndexOf(BackupMarker, StringComparison.Ordinal)]))
            {
                TryDelete(path);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 起動中の画面が使っている。動作には影響せず、次の入れ替えのときに消す
            Console.WriteLine($"前の版のファイルは次回の更新時に削除します: {Path.GetFileName(path)}");
        }
    }
}
