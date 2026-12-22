using WindowsBackupHelper.Core.Robocopy;

namespace WindowsBackupHelper.Core.Tests.Robocopy;

public sealed class RobocopyDestructiveFlagsTests
{
    private static ResolvedRobocopyOptions Options() => new() { Retries = 1, WaitSeconds = 1 };

    [Fact]
    public void Find_PlainCopy_FindsNothing() =>
        Assert.Empty(RobocopyDestructiveFlags.Find(Options() with { CopySubdirectories = true, ExtraRawArguments = "/NFL /XD MIR" }));

    [Fact]
    public void Find_CoversEveryTickedOption() =>
        Assert.Equal(
            ["/MIR", "/PURGE", "/MOVE", "/MOV"],
            RobocopyDestructiveFlags.Find(Options() with { Mirror = true, Purge = true, Move = true, MoveFilesOnly = true }));

    [Fact]
    public void Find_SeesFlagsTypedAsExtraArguments() =>
        Assert.Equal(["/MIR"], RobocopyDestructiveFlags.Find(Options() with { ExtraRawArguments = "/NFL /mir" }));

    [Fact]
    public void DeletesAtDestination_IsAboutTheDestination_NotMoving()
    {
        Assert.True(RobocopyDestructiveFlags.DeletesAtDestination(Options() with { ExtraRawArguments = "/purge" }));
        Assert.False(RobocopyDestructiveFlags.DeletesAtDestination(Options() with { Move = true }));
    }
}
