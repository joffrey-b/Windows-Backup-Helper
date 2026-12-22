using WindowsBackupHelper.Core.Power;

namespace WindowsBackupHelper.Core.Tests.Execution;

public sealed class FakeKeepAwakeService : IKeepAwakeService
{
    public int Started { get; private set; }

    public int Active { get; private set; }

    public IDisposable Begin(string reason)
    {
        Started++;
        Active++;
        return new Request(this);
    }

    private sealed class Request(FakeKeepAwakeService owner) : IDisposable
    {
        public void Dispose() => owner.Active--;
    }
}
