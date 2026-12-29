using System.Net;
using System.Security.Cryptography;

namespace DbDServerGuard.Core;

/// <summary>署名を確認済みの、今の版より新しい更新。</summary>
public sealed record AvailableUpdate(UpdateManifest Manifest, string EnvelopeJson);

public enum UpdateCheckStatus
{
    UpToDate,
    Available,

    /// <summary>GitHub に公開済みのリリースがない（リポジトリが非公開の場合も同じ応答になる）。</summary>
    NotPublished,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, AvailableUpdate? Update = null);

/// <summary>GitHub Releases から更新情報と配布 zip を取得する。</summary>
public sealed class UpdateClient(HttpClient httpClient, IReadOnlyList<string> trustedKeys)
{
    public const string ReleasesUrl = "https://github.com/kappa32o/DbDServerGuard/releases";
    public const string ManifestFileName = "update.json";
    public const string PackageFileName = "DbDServerGuard-win-x64.zip";

    /// <summary>画面とサービス EXE は同じ版番号で配布するため、サービスの版から取り出す。</summary>
    public static Version CurrentVersion { get; } =
        UpdateSignature.ParseVersion(IpcConstants.ServiceVersion.Split('-')[0]);

    private static readonly TimeSpan OverallTimeout = TimeSpan.FromMinutes(60);
    private readonly TimeSpan _stallTimeout = TimeSpan.FromSeconds(30);

    internal UpdateClient(HttpClient httpClient, IReadOnlyList<string> trustedKeys, TimeSpan stallTimeout)
        : this(httpClient, trustedKeys) => _stallTimeout = stallTimeout;

    public async Task<UpdateCheckResult> CheckAsync(Version currentVersion, CancellationToken cancellationToken = default)
    {
        string envelope;
        try
        {
            envelope = await BoundedHttp.GetStringAsync(
                httpClient, $"{ReleasesUrl}/latest/download/{ManifestFileName}", UpdateSignature.MaxEnvelopeBytes, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateCheckResult(UpdateCheckStatus.NotPublished);
        }

        var manifest = UpdateSignature.Verify(envelope, trustedKeys);
        return manifest.ParsedVersion > currentVersion
            ? new UpdateCheckResult(UpdateCheckStatus.Available, new AvailableUpdate(manifest, envelope))
            : new UpdateCheckResult(UpdateCheckStatus.UpToDate);
    }

    /// <summary>
    /// 配布 zip と更新情報を directory に保存する。サイズかハッシュが合わなければ消して例外にする。
    /// 保存先は利用者が書き換えられるため、入れ替えの直前にサービス EXE がもう一度検証する。
    /// </summary>
    public async Task DownloadAsync(
        AvailableUpdate update,
        string directory,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        DeleteDownloads(directory);
        Directory.CreateDirectory(directory);
        try
        {
            await DownloadPackageAsync(update.Manifest, Path.Combine(directory, PackageFileName), progress, cancellationToken);
            SafeFileIo.WriteAllTextAtomic(Path.Combine(directory, ManifestFileName), update.EnvelopeJson);
        }
        catch
        {
            DeleteDownloads(directory);
            throw;
        }
    }

    public static void DeleteDownloads(string directory)
    {
        SafeFileIo.EnsureNoReparsePoint(directory);
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private async Task DownloadPackageAsync(
        UpdateManifest manifest, string path, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(OverallTimeout);
        try
        {
            using var response = await httpClient.GetAsync(
                $"{ReleasesUrl}/download/v{manifest.Version}/{PackageFileName}", HttpCompletionOption.ResponseHeadersRead, overall.Token);
            response.EnsureSuccessStatusCode();

            await using var source = await response.Content.ReadAsStreamAsync(overall.Token);
            await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long total = 0;
            while (true)
            {
                // 大きなファイルは時間がかかるため、全体の時間ではなく、受信が止まった時間で打ち切る
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
                stall.CancelAfter(_stallTimeout);
                var read = await source.ReadAsync(buffer, stall.Token);
                if (read == 0)
                {
                    break;
                }
                total += read;
                if (total > manifest.Size)
                {
                    break;
                }
                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), overall.Token);
                progress?.Report((int)(total * 100 / manifest.Size));
            }
            if (total != manifest.Size || Convert.ToHexString(hash.GetHashAndReset()) != manifest.Sha256)
            {
                throw new InvalidDataException(L.T("ダウンロードしたファイルが、署名された内容と一致しません。"));
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(L.T("ダウンロードが途中で止まったため中止しました。"), ex);
        }
    }
}
