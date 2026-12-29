using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using DbDServerGuard.Core;

namespace DbDServerGuard.App;

/// <summary>要望の送り先を選ぶ画面。送信はせず、受付ページをブラウザーで開く。</summary>
public partial class FeedbackWindow : Window
{
    private readonly Uri? _form;
    private readonly Uri _gitHub;
    private readonly Action<Uri> _open;

    public FeedbackWindow()
        : this(FeedbackLinks.Form(AppVersion), FeedbackLinks.GitHub(AppVersion), OpenInBrowser)
    {
    }

    public FeedbackWindow(Uri? form, Uri gitHub, Action<Uri> open)
    {
        InitializeComponent();
        _form = form;
        _gitHub = gitHub;
        _open = open;
        FormPanel.Visibility = form is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Version? AppVersion => typeof(FeedbackWindow).Assembly.GetName().Version;

    private void OpenForm_Click(object sender, RoutedEventArgs e)
    {
        if (_form is not null)
        {
            Open(_form);
        }
    }

    private void OpenGitHub_Click(object sender, RoutedEventArgs e) => Open(_gitHub);

    private void OpenList_Click(object sender, RoutedEventArgs e) => Open(FeedbackLinks.List);

    private void Open(Uri page)
    {
        try
        {
            _open(page);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ErrorText.Text = L.F("ブラウザーを開けませんでした。次のアドレスをコピーして開いてください:\n{0}", page.AbsoluteUri);
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        Close();
    }

    private static void OpenInBrowser(Uri page)
    {
        // 管理者として起動したときは、ブラウザーまで管理者権限で動かさないよう、アドレスの表示に切り替える
        if (Environment.IsPrivilegedProcess)
        {
            throw new InvalidOperationException("Not opening a browser from an elevated process.");
        }
        using var browser = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
    }
}
