using System.Security.Cryptography;
using System.Text;
using DbDServerGuard.Core;

// 更新ファイルの署名に使う鍵の作成と、リリース時の署名。配布物には含めない。
// 秘密鍵はパスワードで暗号化して、リポジトリの外に保存する。
const int KeyDerivationIterations = 600_000;

try
{
    return args switch
    {
        ["new-key", var keyPath, var publicKeysPath] => CreateKey(keyPath, publicKeysPath),
        ["sign", var keyPath, var packagePath, var outputPath] => Sign(keyPath, packagePath, outputPath),
        _ => ShowUsage(),
    };
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or ArgumentException)
{
    Console.Error.WriteLine($"失敗しました: {ex.Message}");
    return 1;
}

static int ShowUsage()
{
    Console.Error.WriteLine("使い方:");
    Console.Error.WriteLine("  new-key <秘密鍵の保存先.pem> <update-public-keys.txt>");
    Console.Error.WriteLine("  sign <秘密鍵.pem> <配布 zip> <update.json の出力先>");
    return 2;
}

static int CreateKey(string keyPath, string publicKeysPath)
{
    if (IsInsideRepository(keyPath))
    {
        Console.Error.WriteLine("秘密鍵はリポジトリの外に保存してください。");
        return 1;
    }

    var password = ReadPassword("秘密鍵のパスワード（12 文字以上）: ");
    if (password.Length < 12)
    {
        Console.Error.WriteLine("パスワードは 12 文字以上にしてください。");
        return 1;
    }
    if (ReadPassword("もう一度入力: ") != password)
    {
        Console.Error.WriteLine("パスワードが一致しません。");
        return 1;
    }

    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var pem = key.ExportEncryptedPkcs8PrivateKeyPem(
        password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, KeyDerivationIterations));
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyPath))!);
    // 既存の鍵を上書きすると、その鍵で更新を受け取る人に二度と配れなくなるため、新規作成だけを許す
    using (var stream = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write))
    {
        stream.Write(Encoding.ASCII.GetBytes(pem));
    }
    File.AppendAllText(publicKeysPath, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) + "\n");

    Console.WriteLine($"秘密鍵: {Path.GetFullPath(keyPath)}（人に渡さず、別の場所にも控えを取ってください）");
    Console.WriteLine($"公開鍵を追加しました: {publicKeysPath}");
    return 0;
}

static int Sign(string keyPath, string packagePath, string outputPath)
{
    using var key = ECDsa.Create();
    key.ImportFromEncryptedPem(File.ReadAllText(keyPath), ReadPassword("秘密鍵のパスワード: "));

    using var package = File.OpenRead(packagePath);
    var manifest = new UpdateManifest(
        UpdateSignature.AppName,
        UpdateClient.CurrentVersion.ToString(),
        Convert.ToHexString(SHA256.HashData(package)),
        package.Length);
    var envelope = UpdateSignature.Sign(manifest, key);
    // 配布するアプリに埋め込んだ公開鍵で、実際に確かめられることを確認してから書き出す
    UpdateSignature.Verify(envelope, UpdateSignature.TrustedKeys);
    File.WriteAllText(outputPath, envelope);
    Console.WriteLine($"v{manifest.Version} に署名しました: {outputPath}");
    return 0;
}

static bool IsInsideRepository(string path)
{
    for (var dir = new FileInfo(Path.GetFullPath(path)).Directory; dir is not null; dir = dir.Parent)
    {
        if (Path.Exists(Path.Combine(dir.FullName, ".git")))
        {
            return true;
        }
    }
    return false;
}

static string ReadPassword(string prompt)
{
    // 自動テスト用。画面に入力できない環境でだけ使う
    if (Environment.GetEnvironmentVariable("DSG_TEST_SIGNING_PASSWORD") is { Length: > 0 } testPassword)
    {
        return testPassword;
    }
    Console.Write(prompt);
    if (Console.IsInputRedirected)
    {
        return Console.ReadLine() ?? string.Empty;
    }
    var password = new StringBuilder();
    while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
    {
        if (key.Key == ConsoleKey.Backspace)
        {
            password.Length = Math.Max(0, password.Length - 1);
        }
        else if (!char.IsControl(key.KeyChar))
        {
            password.Append(key.KeyChar);
        }
    }
    Console.WriteLine();
    return password.ToString();
}
