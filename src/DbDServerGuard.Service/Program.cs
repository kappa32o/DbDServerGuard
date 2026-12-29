using DbDServerGuard.Core;
using DbDServerGuard.Service;
using DbDServerGuard.Service.Services;

// 管理者昇格で呼ばれる CLI 操作（--install 等）の多層防御として、危険な環境変数を排除して再起動する。
// Windows サービス（--service）は LocalSystem で起動するためユーザー環境変数は引き継がれない。
var isServiceMode = args.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase));
if (!isServiceMode && EnvironmentGuard.TryRelaunchSanitized(args, out var childExitCode))
{
    return childExitCode;
}

if (isServiceMode)
{
    ServiceRuntime? activeRuntime = null;
    var host = new WindowsServiceHost(
        IpcConstants.ServiceName,
        async ct =>
        {
            using var runtime = new ServiceRuntime();
            activeRuntime = runtime;
            try
            {
                await runtime.RunAsync(ct);
            }
            finally
            {
                activeRuntime = null;
            }
        },
        onPowerResume: () => activeRuntime?.NotifyPowerResumed());
    return host.Run();
}

if (args.Length == 0 || args.Any(a => string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine("DbDServerGuard.Service をコンソールモードで起動します（Ctrl+C で終了）...");
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    using var runtime = new ServiceRuntime();
    await runtime.RunAsync(cts.Token);
    return 0;
}

try
{
    var cmd = args[0].ToLowerInvariant();
    switch (cmd)
    {
        case "--install":
        {
            var sourceDir = GetArgValue(args, "--source");
            return ReportSuccess("サービスの配置と登録が完了しました。", ServiceInstaller.Install(sourceDir));
        }

        case "--install-update":
        {
            // 入れ替えは新しい版のサービス EXE が行うため、その終了コードをそのまま返す
            return UpdateInstaller.Run(args.Length < 2 ? null : args[1]);
        }

        case "--uninstall":
        {
            return ReportSuccess("サービスの停止と削除が完了しました。", ServiceInstaller.Uninstall());
        }

        case "--reset-hosts":
        {
            return ReportSuccess("hosts ファイルを初期状態にリセットしました。", ServiceInstaller.ResetHosts());
        }

        case "--save-regions":
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("保存元 JSON パスが指定されていません。");
                return 2;
            }
            ServiceInstaller.SaveRegions(args[1]);
            Console.WriteLine("regions.json を保存しました。");
            return 0;
        }

        default:
            Console.Error.WriteLine($"不明な引数です: {args[0]}");
            return ServiceExitCodes.InvalidArguments;
    }
}
catch (ServiceAdminException ex)
{
    Console.Error.WriteLine(ex.Message);
    return ex.ExitCode;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return ServiceExitCodes.GeneralError;
}

// 警告があれば標準エラーに書き、成功（警告あり）の終了コードで画面へ伝える
static int ReportSuccess(string message, string? warning)
{
    Console.WriteLine(message);
    if (warning is null)
    {
        return ServiceExitCodes.Success;
    }
    Console.Error.WriteLine(warning);
    return ServiceExitCodes.SucceededWithFirewallWarning;
}

static string? GetArgValue(string[] arguments, string flag)
{
    for (var i = 0; i < arguments.Length - 1; i++)
    {
        if (string.Equals(arguments[i], flag, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[i + 1];
        }
    }
    return null;
}
