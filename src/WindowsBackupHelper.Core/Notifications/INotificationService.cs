namespace WindowsBackupHelper.Core.Notifications;

/// <summary>Abstracts desktop notifications, so JobExecutionService only needs the seam.</summary>
public interface INotificationService
{
    void NotifyJobCompleted(string jobName, bool success, string summary);

    /// <summary>A run is paused until the user answers a question.</summary>
    void NotifyAnswerNeeded(string jobName, string question);
}

/// <summary>Default no-op implementation — used until a real notification UI is wired up.</summary>
public sealed class NoOpNotificationService : INotificationService
{
    public void NotifyJobCompleted(string jobName, bool success, string summary)
    {
    }

    public void NotifyAnswerNeeded(string jobName, string question)
    {
    }
}
