using System.Windows;

namespace DbDServerGuard.App;

public partial class HowItWorksWindow : Window
{
    public HowItWorksWindow()
    {
        InitializeComponent();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
