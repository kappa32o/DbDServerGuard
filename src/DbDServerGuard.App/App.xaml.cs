using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

public partial class App : System.Windows.Application
{
    public const string WaitForExitArgument = "--wait-for-exit";

    private const string SingleInstanceMutexName = @"Local\DbDServerGuard_SingleInstance";
    private const int WaitForExitMilliseconds = 15_000;

    /// <summary>
    /// UI は通常権限で動作するため、ユーザー専用の %LOCALAPPDATA% に UI 設定・履歴・GeoIP キャッシュを保存する。
    /// LocalSystem サービスはこのフォルダに一切触れない（信頼境界を完全分離）。
    /// </summary>
    public static string AppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DbDServerGuard");

    public static string SettingsPath { get; } = Path.Combine(AppDataDirectory, "settings.json");

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 画面や通知を作る前に言語を決める
        var settings = AppSettings.Load(SettingsPath);
        if (settings.Language is null)
        {
            settings.ChangeLanguage(Languages.Detect(CultureInfo.CurrentUICulture));
        }
        L.SetDefault(settings.CreateLocalization());

        WaitForPreviousInstance(e.Args);

        if (!TryAcquireSingleInstance())
        {
            System.Windows.MessageBox.Show(
                L.T("DbDServerGuard はすでに起動しています。タスクトレイを確認してください。"),
                "DbDServerGuard",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var startMinimized = e.Args.Any(a => string.Equals(a, Core.StartupTaskXmlBuilder.MinimizedArgument, StringComparison.OrdinalIgnoreCase));
        var window = new MainWindow(settings, startMinimized);
        MainWindow = window;
        if (!startMinimized)
        {
            window.Show();
        }
    }

    public static int? ParsePreviousProcessId(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], WaitForExitArgument, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
            {
                return processId;
            }
        }
        return null;
    }

    private static void WaitForPreviousInstance(IReadOnlyList<string> args)
    {
        if (ParsePreviousProcessId(args) is not int processId || processId == Environment.ProcessId)
        {
            return;
        }

        try
        {
            using var previous = Process.GetProcessById(processId);
            if (!string.Equals(previous.ProcessName, "DbDServerGuard", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            previous.WaitForExit(WaitForExitMilliseconds);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // すでに終了している、またはアクセス権限がない
        }
    }

    private bool TryAcquireSingleInstance()
    {
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, out var createdNew);
            if (createdNew)
            {
                _ownsMutex = true;
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 他プロセスがアクセス拒否 ACL 付きで同名 Mutex を占有している場合
        }

        return !IsAnotherAppInstanceRunning();
    }

    private static bool IsAnotherAppInstanceRunning()
    {
        var currentId = Environment.ProcessId;
        var currentSession = Process.GetCurrentProcess().SessionId;
        try
        {
            var procs = Process.GetProcessesByName("DbDServerGuard");
            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.Id != currentId && p.SessionId == currentSession)
                        {
                            return true;
                        }
                    }
                    catch
                    {
                        // 終了済みやアクセス不可プロセスはスキップ
                    }
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        catch
        {
            // プロセス列挙失敗時は起動を妨げない
        }
        return false;
    }

    public void ApplyTheme(bool dark)
    {
        var uri = new Uri(dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = uri });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsMutex)
        {
            try
            {
                _singleInstanceMutex?.ReleaseMutex();
            }
            catch
            {
                // 無視
            }
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
