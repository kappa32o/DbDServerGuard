using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using DbDServerGuard.Core;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// 都度 UAC で呼ばれる更新処理。Program Files に配置済みの EXE が実行する。
/// ダウンロード先は一般ユーザーが書き換えられるため、管理者だけが書ける場所へ写したものを検証し、
/// 検証したファイルだけを使って新しい版のセットアップを起動する。
/// </summary>
public static class UpdateInstaller
{
    private const string StagingDirectoryName = "update-staging";
    private const string FilesDirectoryName = "files";

    public static int Run(string? packageDirectory)
    {
        if (!LocalPathValidator.IsSafeLocalPath(packageDirectory))
        {
            throw new ServiceAdminException(ServiceExitCodes.InvalidArguments, "更新ファイルの場所が不正です。");
        }

        var staging = Path.Combine(ProtectedDataDirectory.EnsureProtectedDirectory(), StagingDirectoryName);
        DeleteStaging(staging);
        try
        {
            var files = Stage(packageDirectory!, staging, UpdateSignature.TrustedKeys, UpdateClient.CurrentVersion);
            return RunInstaller(files);
        }
        finally
        {
            try
            {
                DeleteStaging(staging);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 管理者だけが書ける場所で、次の更新の最初に消すため、更新の結果は変えない
                Console.Error.WriteLine($"更新の作業フォルダを削除できませんでした: {ex.Message}");
            }
        }
    }

    /// <summary>検証済みのファイルだけを staging に展開し、そのフォルダを返す。</summary>
    internal static string Stage(string packageDirectory, string staging, IReadOnlyList<string> trustedKeys, Version currentVersion)
    {
        try
        {
            var envelope = SafeFileIo.ReadAllTextBounded(
                Path.Combine(packageDirectory, UpdateClient.ManifestFileName), UpdateSignature.MaxEnvelopeBytes);
            var manifest = UpdateSignature.Verify(envelope, trustedKeys);
            if (manifest.ParsedVersion <= currentVersion)
            {
                throw new ServiceAdminException(
                    ServiceExitCodes.DowngradeBlocked,
                    $"更新の版（{manifest.Version}）が、インストール済みの版（{currentVersion}）より新しくありません。");
            }

            var files = Path.Combine(staging, FilesDirectoryName);
            Directory.CreateDirectory(files);
            using var package = CopyAndVerify(Path.Combine(packageDirectory, UpdateClient.PackageFileName), Path.Combine(staging, "package.zip"), manifest);
            Extract(package, files);
            return files;
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ServiceAdminException(ServiceExitCodes.UpdateVerificationFailed, $"更新ファイルを確認できませんでした: {ex.Message}", ex);
        }
    }

    private static FileStream CopyAndVerify(string sourcePath, string stagedPath, UpdateManifest manifest)
    {
        SafeFileIo.EnsureNoReparsePoint(sourcePath);
        using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (source.Length != manifest.Size)
            {
                throw new InvalidDataException("サイズが署名された内容と一致しません。");
            }
            using var destination = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            source.CopyTo(destination);
        }

        // 検証後に差し替えられないよう、写したほうを検証し、開いたまま展開に使う
        var staged = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(staged)) != manifest.Sha256)
            {
                throw new InvalidDataException("SHA-256 が署名された内容と一致しません。");
            }
            staged.Position = 0;
            return staged;
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    private static void Extract(Stream package, string directory)
    {
        using var zip = new ZipArchive(package, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            // フォルダ付きの名前（..\ を含む）と、配布物にない名前は受け付けない
            if (entry.FullName != entry.Name || !ServiceInstaller.IsAppFile(entry.Name))
            {
                throw new InvalidDataException($"想定外のファイルが含まれています: {entry.FullName}");
            }
            entry.ExtractToFile(Path.Combine(directory, entry.Name), overwrite: false);
        }
    }

    private static int RunInstaller(string filesDirectory)
    {
        var installer = Path.Combine(filesDirectory, ServiceInstaller.ServiceExeName);
        if (!File.Exists(installer))
        {
            throw new ServiceAdminException(ServiceExitCodes.MissingRequiredFiles, $"配置に必要なファイルがありません: {ServiceInstaller.ServiceExeName}");
        }

        var psi = new ProcessStartInfo(installer) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
        psi.ArgumentList.Add("--install");
        psi.ArgumentList.Add("--source");
        psi.ArgumentList.Add(filesDirectory);
        using var process = Process.Start(psi)
            ?? throw new ServiceAdminException(ServiceExitCodes.GeneralError, "新しい版のセットアップを起動できませんでした。");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static void DeleteStaging(string staging)
    {
        SafeFileIo.EnsureNoReparsePoint(staging);
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }
    }
}
