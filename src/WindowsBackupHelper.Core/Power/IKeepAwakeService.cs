namespace WindowsBackupHelper.Core.Power;

/// <summary>Stops Windows from going to sleep by itself while a long run is in progress.</summary>
public interface IKeepAwakeService
{
    /// <returns>Dispose to let the PC sleep normally again.</returns>
    IDisposable Begin(string reason);
}
