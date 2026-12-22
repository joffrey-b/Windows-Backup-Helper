using System.Globalization;
using WindowsBackupHelper.Core.Execution;

namespace WindowsBackupHelper.Core.Tests.Execution;

public sealed class JobRunProgressTests
{
    private const long Gigabyte = 1024L * 1024 * 1024;

    private static readonly JobRunProgress Copying = new(2, 3, @"H:\Music", JobRunPhase.Copying);

    [Fact]
    public void DescribePair_NumbersThePairs_OnlyWhenThereAreSeveral()
    {
        Assert.Equal(@"Pair 2 of 3: H:\Music", Copying.DescribePair());
        Assert.Equal(@"H:\Music", (Copying with { PairNumber = 1, PairCount = 1 }).DescribePair());
    }

    [Fact]
    public void Describe_WithTotals_ShowsWhatIsLeft()
    {
        var progress = Copying with { FilesDone = 34, FilesTotal = 128, BytesDone = 12 * Gigabyte, BytesTotal = 58 * Gigabyte };

        Assert.Equal("34 of 128 file(s) copied\n46.0 GB left of 58.0 GB", progress.Describe(CultureInfo.InvariantCulture));
        Assert.Equal(12d / 58, progress.Fraction!.Value, precision: 6);
    }

    [Fact]
    public void Describe_WithoutTotals_FallsBackToAPlainCount()
    {
        var progress = Copying with { FilesDone = 5 };

        Assert.Equal("5 file(s) processed so far", progress.Describe(CultureInfo.InvariantCulture));
        Assert.Null(progress.Fraction);
    }

    [Fact]
    public void Describe_RetriedFiles_NeverRunPastTheTotal()
    {
        var progress = Copying with { FilesDone = 9, FilesTotal = 3, BytesDone = 900, BytesTotal = 300 };

        Assert.Equal("3 of 3 file(s) copied\n0 B left of 300 B", progress.Describe(CultureInfo.InvariantCulture));
        Assert.Equal(1, progress.Fraction);
    }
}
