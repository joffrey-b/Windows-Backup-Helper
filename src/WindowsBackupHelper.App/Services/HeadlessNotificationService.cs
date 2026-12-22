using System.Windows.Forms;
using WindowsBackupHelper.Core.Notifications;

namespace WindowsBackupHelper.App.Services;

/// <summary>
/// Desktop notifications for scheduled runs, which have no window or message loop of their own:
/// without this, a scheduled backup could fail every night without anyone noticing. Does nothing
/// when the task runs in the background without a desktop ("whether logged on or not").
/// </summary>
public sealed class HeadlessNotificationService : INotificationService
{
    private static readonly TimeSpan DisplayTime = TimeSpan.FromSeconds(8);

    public void NotifyJobCompleted(string jobName, bool success, string summary)
    {
        if (!Environment.UserInteractive)
        {
            return;
        }

        // A tray icon needs its own thread with a message loop, and the notification goes away
        // with the icon, so the process has to stay around for as long as it should be readable.
        var thread = new Thread(() => Show(jobName, success, summary));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    public void NotifyAnswerNeeded(string jobName, string question)
    {
        // Nobody is there to answer; the run is stopped and reported as failed instead.
    }

    private static void Show(string jobName, bool success, string summary)
    {
        try
        {
            using var icon = new NotifyIcon
            {
                Icon = Environment.ProcessPath is { } path ? System.Drawing.Icon.ExtractAssociatedIcon(path) : System.Drawing.SystemIcons.Application,
                Text = "Windows Backup Helper",
                Visible = true,
            };
            NotificationText.Show(icon, jobName, success, summary);

            using var timer = new System.Windows.Forms.Timer { Interval = (int)DisplayTime.TotalMilliseconds };
            timer.Tick += (_, _) => System.Windows.Forms.Application.ExitThread();
            timer.Start();
            System.Windows.Forms.Application.Run();
        }
        catch (Exception ex)
        {
            // The backup itself is done and recorded; failing to announce it must not change that.
            Console.Error.WriteLine($"Couldn't show a notification: {ex.Message}");
        }
    }
}
