using System.IO;
using System.Text.Json;
using DbDServerGuard.App.Services;

namespace DbDServerGuard.Tests;

/// <summary>管理者権限で使うファイルとビルド用 SDK を、一般ユーザーが作れる場所から探さないことの回帰テスト。</summary>
internal static class TrustedPathTests
{
    public static void RunAll(Action<string, Action> test)
    {
        test("探索: サービス EXE はアプリの隣と Program Files だけから選ぶ", ServiceExecutableStaysInTrustedFolders);
        test("探索: サービスの regions.json は実行ファイルの隣だけを見る", ServiceRegionsStayBesideExecutable);
        test("ビルド: global.json がリポジトリの外の SDK を指さない", GlobalJsonHasNoSdkPaths);
    }

    private static void ServiceExecutableStaysInTrustedFolders()
    {
        var allowed = new[] { AppContext.BaseDirectory, ServiceIpcClient.ProgramFilesDirectory }
            .Select(Path.TrimEndingDirectorySeparator)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var preferLocal in new[] { true, false })
        {
            foreach (var path in ServiceIpcClient.GetServiceExecutableCandidates(preferLocal))
            {
                Check(allowed.Contains(Path.GetDirectoryName(Path.GetFullPath(path))!), $"想定外の場所を探している: {path}");
            }
        }
    }

    private static void ServiceRegionsStayBesideExecutable()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "regions.json");
        var hidden = beside + ".hidden";
        File.Move(beside, hidden);
        try
        {
            // ファイルがないときも、開発用フォルダなど別の場所へ切り替わらないこと
            Check(Service.ServiceRuntime.ResolveRegionsJsonPath() == beside, "別の場所の regions.json を選んだ");
        }
        finally
        {
            File.Move(hidden, beside);
        }
    }

    private static void GlobalJsonHasNoSdkPaths()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }
        Check(dir is not null, "global.json が見つからない");
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "global.json")));
        Check(!json.RootElement.GetProperty("sdk").TryGetProperty("paths", out _), "sdk.paths が残っている");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
