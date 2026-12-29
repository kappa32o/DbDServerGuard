using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using DbDServerGuard.Core;
using DbDServerGuard.Service.Services;

namespace DbDServerGuard.Tests;

/// <summary>更新の確認、署名の検証、ダウンロード、入れ替えと復元。</summary>
internal static class UpdateTests
{
    private static readonly Version Current = new(1, 1, 0);
    private static readonly string[] RequiredFiles = { "DbDServerGuard.exe", "DbDServerGuard.Service.exe", "regions.json" };

    public static void RunAll(Action<string, Action> test)
    {
        test("更新: 正しい署名だけを受け入れ、改ざん・別の鍵・鍵なし・壊れた形式を拒否する", VerifiesSignature);
        test("更新: 版番号・ハッシュ・サイズ・アプリ名が不正な内容には署名も検証もしない", RejectsInvalidManifest);
        test("更新: 新しい版だけを知らせ、同じ版・古い版・未公開では知らせない", ChecksVersions);
        test("更新: 署名どおりの zip だけを保存し、違うものは残さない", DownloadsOnlyMatchingPackage);
        test("更新: 受信が止まったら打ち切る", StalledDownloadIsAborted);
        test("更新: 管理者側でも検証し、ダウンロード後の差し替えと古い版を拒否する", StagingVerifiesAgain);
        test("更新: zip に想定外のファイルやフォルダがあれば拒否する", StagingRejectsUnexpectedEntries);
        test("入れ替え: 失敗したら前の版へ戻し、成功したら退避ファイルを残さない", SwapRollsBack);
        test("入れ替え: 途中のコピーに失敗したら、入れ替え済みのファイルも戻す", PartialCopyRollsBack);
        test("入れ替え: 前回消せなかった退避ファイルだけを片付ける", LeftoversAreRemoved);
    }

    private static void VerifiesSignature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var envelope = UpdateSignature.Sign(Manifest("1.2.0", new byte[] { 1 }), key);
        Check(UpdateSignature.Verify(envelope, Keys(other, key)).Version == "1.2.0", "2 つ目の鍵で検証できない");
        Throws<InvalidDataException>(() => UpdateSignature.Verify(envelope, Keys(other)));
        Throws<InvalidDataException>(() => UpdateSignature.Verify(envelope, Array.Empty<string>()));

        var forged = UpdateSignature.Sign(Manifest("9.9.9", new byte[] { 1 }), other);
        var signature = envelope[envelope.IndexOf("\"Signature\"", StringComparison.Ordinal)..];
        var mixed = forged[..forged.IndexOf("\"Signature\"", StringComparison.Ordinal)] + signature;
        Throws<InvalidDataException>(() => UpdateSignature.Verify(mixed, Keys(key)));

        foreach (var broken in new[] { "", "null", "{}", "[]", "{\"Payload\":\"?\",\"Signature\":\"?\"}", "{\"Payload\":\"\",\"Signature\":\"\"}" })
        {
            Throws<InvalidDataException>(() => UpdateSignature.Verify(broken, Keys(key)));
        }
    }

    private static void RejectsInvalidManifest()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var valid = Manifest("1.2.0", new byte[] { 1 });
        foreach (var bad in new[]
        {
            valid with { Version = "1.2" }, valid with { Version = "1.2.0/../x" }, valid with { Version = "1.2.0\n" }, valid with { Version = "" },
            valid with { App = "Other" }, valid with { Sha256 = "00" }, valid with { Size = 0 }, valid with { Size = UpdateSignature.MaxPackageBytes + 1 },
        })
        {
            Throws<InvalidDataException>(() => UpdateSignature.Sign(bad, key));
        }
    }

    private static void ChecksVersions()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (version, expected) in new[]
        {
            ("1.1.1", UpdateCheckStatus.Available), ("1.10.0", UpdateCheckStatus.Available),
            ("1.1.0", UpdateCheckStatus.UpToDate), ("1.0.9", UpdateCheckStatus.UpToDate),
        })
        {
            var envelope = UpdateSignature.Sign(Manifest(version, new byte[] { 1 }), key);
            using var http = new HttpClient(new FakeHandler(_ => Ok(new StringContent(envelope))));
            var result = Run(() => new UpdateClient(http, Keys(key)).CheckAsync(Current));
            Check(result.Status == expected && result.Update is null == (expected != UpdateCheckStatus.Available), $"{version}: {result.Status}");
        }

        using var missing = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Check(Run(() => new UpdateClient(missing, Keys(key)).CheckAsync(Current)).Status == UpdateCheckStatus.NotPublished, "未公開を判別できない");
        using var failing = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        Throws<HttpRequestException>(() => Run(() => new UpdateClient(failing, Keys(key)).CheckAsync(Current)));
    }

    private static void DownloadsOnlyMatchingPackage() => WithTempDirectory(dir =>
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var package = RandomNumberGenerator.GetBytes(300_000);
        var update = Update(Manifest("1.2.0", package), key);
        var target = Path.Combine(dir, "updates");

        var requested = "";
        using (var http = new HttpClient(new FakeHandler(r => { requested = r.RequestUri!.ToString(); return Ok(new ByteArrayContent(package)); })))
        {
            Run(() => new UpdateClient(http, Keys(key)).DownloadAsync(update, target));
        }
        Check(requested.EndsWith("/releases/download/v1.2.0/DbDServerGuard-win-x64.zip", StringComparison.Ordinal), requested);
        Check(File.ReadAllBytes(Path.Combine(target, UpdateClient.PackageFileName)).SequenceEqual(package), "内容が違う");

        var tampered = (byte[])package.Clone();
        tampered[^1] ^= 1;
        foreach (var bad in new[] { tampered, package[..^1], package.Append((byte)0).ToArray(), Array.Empty<byte>() })
        {
            using var http = new HttpClient(new FakeHandler(_ => Ok(new ByteArrayContent(bad))));
            Throws<InvalidDataException>(() => Run(() => new UpdateClient(http, Keys(key)).DownloadAsync(update, target)));
            Check(!Directory.Exists(target), "検証に失敗したファイルが残っている");
        }
    });

    private static void StalledDownloadIsAborted() => WithTempDirectory(dir =>
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var http = new HttpClient(new FakeHandler(_ => Ok(new StreamContent(new StalledStream()))));
        var client = new UpdateClient(http, Keys(key), TimeSpan.FromMilliseconds(200));
        Throws<TimeoutException>(() => Run(() => client.DownloadAsync(Update(Manifest("1.2.0", new byte[10]), key), Path.Combine(dir, "updates"))));
    });

    private static void StagingVerifiesAgain() => WithTempDirectory(dir =>
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var package = Zip(RequiredFiles);
        var source = WritePackage(dir, package, Manifest("1.2.0", package), key);

        var files = UpdateInstaller.Stage(source, Path.Combine(dir, "ok"), Keys(key), Current);
        Check(Directory.GetFiles(files).Select(Path.GetFileName).ToHashSet().SetEquals(RequiredFiles), "展開した内容が違う");

        CheckExitCode(ServiceExitCodes.DowngradeBlocked, () => UpdateInstaller.Stage(source, Path.Combine(dir, "same"), Keys(key), new Version(1, 2, 0)));
        CheckExitCode(ServiceExitCodes.UpdateVerificationFailed, () => UpdateInstaller.Stage(source, Path.Combine(dir, "nokey"), Array.Empty<string>(), Current));

        // 画面が確認したあとに、同じサイズの別の zip へ差し替えられた場合
        var swapped = (byte[])package.Clone();
        swapped[package.Length / 2] ^= 1;
        File.WriteAllBytes(Path.Combine(source, UpdateClient.PackageFileName), swapped);
        var staging = Path.Combine(dir, "swapped");
        CheckExitCode(ServiceExitCodes.UpdateVerificationFailed, () => UpdateInstaller.Stage(source, staging, Keys(key), Current));
        Check(Directory.GetFiles(Path.Combine(staging, "files")).Length == 0, "検証前に展開されている");

        File.Delete(Path.Combine(source, UpdateClient.PackageFileName));
        CheckExitCode(ServiceExitCodes.UpdateVerificationFailed, () => UpdateInstaller.Stage(source, Path.Combine(dir, "gone"), Keys(key), Current));
    });

    private static void StagingRejectsUnexpectedEntries() => WithTempDirectory(dir =>
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var index = 0;
        foreach (var name in new[] { "../regions.json", "sub/regions.json", "version.dll" })
        {
            var root = Directory.CreateDirectory(Path.Combine(dir, $"case{index++}")).FullName;
            var package = Zip(RequiredFiles.Append(name));
            var source = WritePackage(root, package, Manifest("1.2.0", package), key);
            CheckExitCode(ServiceExitCodes.UpdateVerificationFailed, () => UpdateInstaller.Stage(source, Path.Combine(root, "staging"), Keys(key), Current));
        }
    });

    private static void SwapRollsBack() => WithTempDirectory(dir =>
    {
        var (source, target) = PrepareSwap(dir);
        var swap = ServiceInstaller.ReplaceAppFiles(source, target);
        Check(swap.ReplacedExisting && RequiredFiles.All(n => Read(target, n) == "new"), "入れ替わっていない");
        swap.Rollback();
        Check(RequiredFiles.All(n => Read(target, n) == "old"), "前の版へ戻っていない");
        Check(Directory.GetFiles(target).Length == RequiredFiles.Length, "退避ファイルが残っている");

        ServiceInstaller.CopyAppFiles(source, target);
        Check(RequiredFiles.All(n => Read(target, n) == "new") && Directory.GetFiles(target).Length == RequiredFiles.Length, "成功後の状態が違う");
    });

    private static void PartialCopyRollsBack() => WithTempDirectory(dir =>
    {
        var (source, target) = PrepareSwap(dir);
        var last = Directory.EnumerateFiles(source).Last();
        using (new FileStream(last, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Throws<IOException>(() => ServiceInstaller.ReplaceAppFiles(source, target));
        }
        Check(RequiredFiles.All(n => Read(target, n) == "old") && Directory.GetFiles(target).Length == RequiredFiles.Length, "前の版へ戻っていない");
    });

    private static void LeftoversAreRemoved() => WithTempDirectory(dir =>
    {
        File.WriteAllText(Path.Combine(dir, "DbDServerGuard.exe.old-0123ABCD"), "");
        File.WriteAllText(Path.Combine(dir, "memo.txt.old-1"), "");
        AppFileSwap.DeleteLeftovers(dir);
        Check(Directory.GetFiles(dir).Select(Path.GetFileName).SequenceEqual(new[] { "memo.txt.old-1" }), "片付ける対象が違う");
    });

    private static (string Source, string Target) PrepareSwap(string dir)
    {
        var source = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(dir, "target")).FullName;
        foreach (var name in RequiredFiles)
        {
            File.WriteAllText(Path.Combine(source, name), "new");
            File.WriteAllText(Path.Combine(target, name), "old");
        }
        return (source, target);
    }

    private static string WritePackage(string dir, byte[] package, UpdateManifest manifest, ECDsa key)
    {
        var source = Directory.CreateDirectory(Path.Combine(dir, "download")).FullName;
        File.WriteAllBytes(Path.Combine(source, UpdateClient.PackageFileName), package);
        File.WriteAllText(Path.Combine(source, UpdateClient.ManifestFileName), UpdateSignature.Sign(manifest, key));
        return source;
    }

    private static byte[] Zip(IEnumerable<string> names)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create))
        {
            foreach (var name in names)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name);
            }
        }
        return buffer.ToArray();
    }

    private static UpdateManifest Manifest(string version, byte[] package) =>
        new(UpdateSignature.AppName, version, Convert.ToHexString(SHA256.HashData(package)), package.Length);

    private static AvailableUpdate Update(UpdateManifest manifest, ECDsa key) => new(manifest, UpdateSignature.Sign(manifest, key));

    private static IReadOnlyList<string> Keys(params ECDsa[] keys) =>
        keys.Select(k => Convert.ToBase64String(k.ExportSubjectPublicKeyInfo())).ToList();

    private static string Read(string dir, string name) => File.ReadAllText(Path.Combine(dir, name));

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static T Run<T>(Func<Task<T>> action) => Task.Run(action).GetAwaiter().GetResult();

    private static void Run(Func<Task> action) => Task.Run(action).GetAwaiter().GetResult();

    private static void CheckExitCode(int expected, Action action)
    {
        try
        {
            action();
        }
        catch (ServiceAdminException ex)
        {
            Check(ex.ExitCode == expected, $"終了コードが違う: {ex.ExitCode}（期待: {expected}）{ex.Message}");
            return;
        }
        throw new Exception("拒否されなかった");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new Exception($"{typeof(T).Name} にならなかった");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static void WithTempDirectory(Action<string> body)
    {
        var dir = Directory.CreateTempSubdirectory("dsg-update-test-").FullName;
        try
        {
            body(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    /// <summary>接続したまま何も送らないサーバー。</summary>
    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
