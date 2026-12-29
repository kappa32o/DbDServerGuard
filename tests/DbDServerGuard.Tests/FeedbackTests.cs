using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using DbDServerGuard.App;
using DbDServerGuard.Core;

namespace DbDServerGuard.Tests;

/// <summary>要望の受付ページのアドレスと、送り先を選ぶ画面の検査。</summary>
internal static class FeedbackTests
{
    private static readonly Uri FormPage = new("https://example.com/form?v=1.1.0");
    private static readonly Uri GitHubPage = FeedbackLinks.GitHub(new Version(1, 1, 0, 0));

    public static void RunAll(Action<string, Action> test)
    {
        test("要望: 受付ページに渡すのは版番号だけ", OnlyVersionIsPassed);
        test("要望: フォームが未設定なら null、https 以外は拒否する", OnlyHttpsIsAccepted);
    }

    private static void OnlyVersionIsPassed()
    {
        Check(GitHubPage.AbsoluteUri == "https://github.com/kappa32o/DbDServerGuard/issues/new?template=request.yml&version=1.1.0", GitHubPage.AbsoluteUri);
        var form = FeedbackLinks.Form(new Version(1, 1, 0, 0));
        Check(form is { Host: "docs.google.com" } && form.Query == "?usp=pp_url&entry.600945466=1.1.0", $"フォームのアドレスが違う: {form}");
        Check(FeedbackLinks.Build("https://example.com/f?v={version}", new Version(2, 3, 4, 5))!.AbsoluteUri == "https://example.com/f?v=2.3.4", "版番号が入らない");
    }

    private static void OnlyHttpsIsAccepted()
    {
        Check(FeedbackLinks.Build("", null) is null, "未設定なのにアドレスができた");
        foreach (var bad in new[] { "http://example.com/", "file:///C:/Windows/System32/calc.exe", "calc.exe" })
        {
            var rejected = false;
            try { FeedbackLinks.Build(bad, null); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, $"https 以外を受け付けた: {bad}");
        }
    }

    /// <summary>画面のスタイルには App が要り、App は 1 プロセスに 1 つしか作れないため、多言語の画面の検査から呼ぶ。</summary>
    public static void CheckWindow()
    {
        var opened = new List<Uri>();
        var window = new FeedbackWindow(FormPage, GitHubPage, opened.Add);
        Check(Panel(window).Visibility == Visibility.Visible, "フォームがあるのに出ない");
        Click(window, 0);
        window = new FeedbackWindow(FormPage, GitHubPage, opened.Add);
        Click(window, 1);
        window = new FeedbackWindow(FormPage, GitHubPage, opened.Add);
        Click(window, 2);
        Check(opened.SequenceEqual(new[] { FormPage, GitHubPage, FeedbackLinks.List }), "ボタンと開くページが合わない");

        window = new FeedbackWindow(null, GitHubPage, opened.Add);
        Check(Panel(window).Visibility == Visibility.Collapsed, "フォームが未設定なのに出ている");
        window.Close();

        window = new FeedbackWindow(null, GitHubPage, _ => throw new Win32Exception(2));
        Click(window, 1);
        var error = (TextBox)window.FindName("ErrorText");
        Check(error.Visibility == Visibility.Visible && error.Text.Contains(GitHubPage.AbsoluteUri), "開けなかったときにアドレスが出ない");
        window.Close();

        // 通常権限では本当にブラウザーが開くため、管理者（GitHub の Windows など）で動かしたときだけ確かめる
        if (Environment.IsPrivilegedProcess)
        {
            window = new FeedbackWindow();
            Click(window, 1);
            Check(((TextBox)window.FindName("ErrorText")).Visibility == Visibility.Visible, "管理者権限のままブラウザーを開いた");
            window.Close();
        }
    }

    private static StackPanel Panel(FeedbackWindow window) => (StackPanel)window.FindName("FormPanel");

    private static void Click(FeedbackWindow window, int index) =>
        Buttons(window).ElementAt(index).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<Button> Buttons(DependencyObject element) =>
        LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>()
            .SelectMany(child => child is Button button ? new[] { button } : Buttons(child));

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
