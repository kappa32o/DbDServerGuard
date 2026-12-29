using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DbDServerGuard.Core;

/// <summary>署名で保護する、更新 1 回分の内容。</summary>
public sealed record UpdateManifest(string App, string Version, string Sha256, long Size)
{
    public Version ParsedVersion => UpdateSignature.ParseVersion(Version);
}

/// <summary>
/// 更新情報（update.json）の署名と検証。
/// 画面（通常権限）と、管理者権限で入れ替えるサービス EXE の両方が同じ検証を使う。
/// </summary>
public static partial class UpdateSignature
{
    public const string AppName = "DbDServerGuard";
    public const int MaxEnvelopeBytes = 16 * 1024;
    public const long MaxPackageBytes = 400L * 1024 * 1024;
    private const string KeyResourceName = "update-public-keys.txt";

    /// <summary>署名したバイト列をそのまま運ぶ。JSON を組み立て直すと、検証した内容と読む内容がずれうるため。</summary>
    private sealed record Envelope(string Payload, string Signature);

    /// <summary>このアプリに埋め込まれた公開鍵。空なら更新機能は無効。</summary>
    public static IReadOnlyList<string> TrustedKeys { get; } = LoadTrustedKeys();

    public static bool IsConfigured => TrustedKeys.Count > 0;

    public static string Sign(UpdateManifest manifest, ECDsa privateKey)
    {
        Validate(manifest);
        var payload = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var signature = privateKey.SignData(payload, HashAlgorithmName.SHA256);
        return JsonSerializer.Serialize(new Envelope(Convert.ToBase64String(payload), Convert.ToBase64String(signature)));
    }

    /// <summary>署名が信頼できる鍵のものであることを確かめてから、中身を読む。1 つでも合わなければ例外にする。</summary>
    public static UpdateManifest Verify(string envelopeJson, IReadOnlyList<string> trustedKeys)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(envelopeJson);
            if (envelope?.Payload is null || envelope.Signature is null)
            {
                throw new InvalidDataException(L.T("更新情報の形式が正しくありません。"));
            }
            var payload = Convert.FromBase64String(envelope.Payload);
            var signature = Convert.FromBase64String(envelope.Signature);
            if (!trustedKeys.Any(key => IsSignedBy(key, payload, signature)))
            {
                throw new InvalidDataException(L.T("更新情報の電子署名を確認できませんでした。"));
            }
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(payload)
                ?? throw new InvalidDataException(L.T("更新情報の形式が正しくありません。"));
            Validate(manifest);
            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new InvalidDataException(L.T("更新情報の形式が正しくありません。"), ex);
        }
    }

    public static Version ParseVersion(string? text) =>
        text is not null && VersionPattern().IsMatch(text)
            ? Version.Parse(text)
            : throw new InvalidDataException(L.T("更新情報の形式が正しくありません。"));

    private static bool IsSignedBy(string publicKey, byte[] payload, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        return key.VerifyData(payload, signature, HashAlgorithmName.SHA256);
    }

    private static void Validate(UpdateManifest manifest)
    {
        _ = ParseVersion(manifest.Version);
        if (manifest.App != AppName ||
            manifest.Sha256 is null || !Sha256Pattern().IsMatch(manifest.Sha256) ||
            manifest.Size is <= 0 or > MaxPackageBytes)
        {
            throw new InvalidDataException(L.T("更新情報の形式が正しくありません。"));
        }
    }

    private static IReadOnlyList<string> LoadTrustedKeys()
    {
        using var stream = typeof(UpdateSignature).Assembly.GetManifestResourceStream(KeyResourceName)
            ?? throw new InvalidOperationException($"Missing resource: {KeyResourceName}");
        using var reader = new StreamReader(stream);
        return ParseKeys(reader.ReadToEnd());
    }

    public static IReadOnlyList<string> ParseKeys(string text) =>
        text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .ToList();

    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,3})(\.(0|[1-9][0-9]{0,3})){2}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[0-9A-F]{64}\z")]
    private static partial Regex Sha256Pattern();
}
