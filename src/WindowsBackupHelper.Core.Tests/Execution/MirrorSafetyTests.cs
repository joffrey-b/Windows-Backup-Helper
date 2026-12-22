using WindowsBackupHelper.Core.Execution;
using WindowsBackupHelper.Core.Models;

namespace WindowsBackupHelper.Core.Tests.Execution;

public sealed class MirrorSafetyTests
{
    private static readonly AppSettings Settings = new() { DefaultRobocopyOptionSetId = "x" };

    private static MirrorSafetyReason? Evaluate(MirrorPreview preview, int destinationFiles = 0, AppSettings? settings = null) =>
        MirrorSafety.Evaluate(preview, settings ?? Settings, limit => Math.Min(limit, destinationFiles), out _);

    [Fact]
    public void NothingToDelete_IsFine_EvenWithAnEmptySource() =>
        Assert.Null(Evaluate(new MirrorPreview(SourceFiles: 0, FilesToCopy: 0, FilesToDelete: 0, PreviousSourceFiles: 500)));

    [Fact]
    public void EmptySource_IsReported_HoweverSmallTheBackup() =>
        Assert.Equal(MirrorSafetyReason.SourceIsEmpty, Evaluate(new MirrorPreview(0, 0, 2, null), destinationFiles: 2));

    [Fact]
    public void SourceHoldingOnlyExcludedFiles_CountsAsNothingRemaining() =>
        // Robocopy includes excluded files in its total, so this source doesn't look empty.
        Assert.Equal(MirrorSafetyReason.NothingWouldRemain, Evaluate(new MirrorPreview(200, 0, 2, null), destinationFiles: 2));

    [Fact]
    public void RotatedDiskWithManyOldFiles_IsFine_WhileTheSourceItselfIsStable() =>
        // Real figures from a disk that hadn't been plugged in for weeks.
        Assert.Null(Evaluate(new MirrorPreview(SourceFiles: 415, FilesToCopy: 128, FilesToDelete: 523, PreviousSourceFiles: 415), destinationFiles: 810));

    [Fact]
    public void SourceThatLostAQuarterOfItsFiles_IsReported() =>
        Assert.Equal(MirrorSafetyReason.SourceShrank, Evaluate(new MirrorPreview(750, 0, 250, 1000), destinationFiles: 1000));

    [Fact]
    public void SourceThatLostALittle_IsFine() =>
        Assert.Null(Evaluate(new MirrorPreview(760, 0, 240, 1000), destinationFiles: 1000));

    [Fact]
    public void AFewDeletionsInASmallFolder_AreFine_WhateverThePercentage() =>
        // Six old VM dumps replaced by six new ones.
        Assert.Null(Evaluate(new MirrorPreview(SourceFiles: 6, FilesToCopy: 6, FilesToDelete: 6, PreviousSourceFiles: 12), destinationFiles: 6));

    [Fact]
    public void DestinationFullOfSomethingElse_IsReported() =>
        Assert.Equal(MirrorSafetyReason.MostOfBackupDeleted, Evaluate(new MirrorPreview(5000, 5000, 1000, null), destinationFiles: 1000));

    [Fact]
    public void ManyFilesBeingOverwritten_AreNotMistakenForDeletions() =>
        // Retagging a whole library: nearly everything is copied again, and a few files are gone.
        Assert.Null(Evaluate(new MirrorPreview(50_000, 49_900, 500, 50_500), destinationFiles: 50_500));

    [Fact]
    public void Destination_IsOnlyCountedAsFarAsItMatters()
    {
        var limits = new List<int>();

        var reason = MirrorSafety.Evaluate(
            new MirrorPreview(100_000, 50, 30, 100_000), Settings,
            limit =>
            {
                limits.Add(limit);
                return limit;
            },
            out _);

        Assert.Null(reason);
        Assert.Equal([41], limits); // 30 is 75% of 40, so a 41st file settles it
    }

    [Fact]
    public void Destination_IsNotCountedAtAll_ForAFewDeletionsInANormalRun() =>
        Assert.Null(MirrorSafety.Evaluate(
            new MirrorPreview(1000, 5, 3, 1000), Settings, _ => throw new InvalidOperationException("must not be called"), out _));

    [Fact]
    public void SwitchedOff_NeverReports() =>
        Assert.Null(Evaluate(
            new MirrorPreview(0, 0, 900, 1000), destinationFiles: 900,
            settings: new AppSettings { DefaultRobocopyOptionSetId = "x", MirrorSafetyEnabled = false }));
}
