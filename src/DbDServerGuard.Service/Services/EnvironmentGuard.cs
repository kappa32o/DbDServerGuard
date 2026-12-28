using System.Collections;
using System.Diagnostics;
using System.IO;

namespace DbDServerGuard.Service.Services;

/// <summary>
/// 昇格して自動起動するプロセスが、標準ユーザーの環境変数経由で
/// 任意コードを読み込まされる経路（スタートアップフック・プロファイラ・依存注入）を塞ぐ。
///
/// スタートアップフック自体はランタイム設定 StartupHookSupport=false で遮断するが、
/// プロファイラや追加依存の env は、危険な変数を取り除いたクリーンな環境で
/// 自分自身を再起動することで常駐プロセスから排除する（多層防御）。
///
/// 注意: プロファイラ DLL が一過性の親プロセスに Main 実行前へアタッチする経路は
/// 管理コードからは完全には防げない。根本対策は本ガードに加え、
/// クリーンな環境でプロセスを起動する運用（ADR-003 追補を参照）。
/// </summary>
public static class EnvironmentGuard
{
    /// <summary>サニタイズ済みで再起動した子プロセスであることを示すフラグ。</summary>
    public const string SanitizedFlag = "DBDSG_ENV_SANITIZED";

    /// <summary>ランタイムに任意コードを読み込ませ得る環境変数（完全一致）。</summary>
    private static readonly string[] DangerousNames =
    {
        "DOTNET_STARTUP_HOOKS",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "DOTNET_BUNDLE_EXTRACT_BASE_DIR",
        "CORECLR_ENABLE_PROFILING",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "CORECLR_PROFILER_PATH_32",
        "CORECLR_PROFILER_PATH_64",
        "COR_ENABLE_PROFILING",
        "COR_PROFILER",
        "COR_PROFILER_PATH",
    };

    /// <summary>接頭辞一致で危険とみなす環境変数（JIT/診断系）。</summary>
    private static readonly string[] DangerousPrefixes =
    {
        "COMPLUS_",
    };

    /// <summary>現在のプロセスに設定されている危険な環境変数名を列挙する。</summary>
    public static IReadOnlyList<string> FindDangerousVariables()
    {
        var found = new List<string>();

        foreach (var name in DangerousNames)
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
            {
                found.Add(name);
            }
        }

        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key)
            {
                continue;
            }

            foreach (var prefix in DangerousPrefixes)
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !found.Contains(key))
                {
                    found.Add(key);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// 危険な環境変数が設定されていれば、それらを取り除いた環境で自身を再起動し true を返す。
    /// </summary>
    public static bool TryRelaunchSanitized(IReadOnlyList<string> args) =>
        TryRelaunchSanitized(args, waitForExit: false, out _);

    /// <summary>
    /// 危険な環境変数が設定されていればクリーン環境で子プロセスを起動して終了を待ち、
    /// 子プロセスの終了コードをそのまま呼び出し側へ返す（管理操作の失敗を隠さない）。
    /// </summary>
    public static bool TryRelaunchSanitized(IReadOnlyList<string> args, out int childExitCode) =>
        TryRelaunchSanitized(args, waitForExit: true, out childExitCode);

    private static bool TryRelaunchSanitized(IReadOnlyList<string> args, bool waitForExit, out int childExitCode)
    {
        childExitCode = 0;
        if (string.Equals(Environment.GetEnvironmentVariable(SanitizedFlag), "1", StringComparison.Ordinal))
        {
            return false;
        }

        var dangerous = FindDangerousVariables();
        if (dangerous.Count == 0)
        {
            return false;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
            };

            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            // UseShellExecute=false のとき psi.Environment は現在の環境のコピー。危険分だけ除去する。
            foreach (var name in dangerous)
            {
                psi.Environment.Remove(name);
            }
            psi.Environment[SanitizedFlag] = "1";

            using var started = Process.Start(psi);
            if (started is null)
            {
                return false;
            }

            if (waitForExit)
            {
                started.WaitForExit();
                childExitCode = started.ExitCode;
            }
            return true;
        }
        catch
        {
            // 再起動に失敗した場合は呼び出し側で続行可否を判断させる。
            return false;
        }
    }
}
