using System.Windows;

namespace WindowsBackupHelper.App.Views;

public partial class RunJobsWindow : Window
{
    public RunJobsWindow() => InitializeComponent();

    public bool IsDryRun { get; private set; }

    private void Run_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void DryRun_Click(object sender, RoutedEventArgs e)
    {
        IsDryRun = true;
        DialogResult = true;
    }
}
