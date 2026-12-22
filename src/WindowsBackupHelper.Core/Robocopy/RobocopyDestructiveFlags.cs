namespace WindowsBackupHelper.Core.Robocopy;

/// <summary>
/// Finds the flags that make a run delete files, wherever they were set: the option checkboxes or
/// the free-text extra arguments, which reach Robocopy just the same.
/// </summary>
public static class RobocopyDestructiveFlags
{
    private static readonly string[] All = ["/MIR", "/PURGE", "/MOVE", "/MOV"];

    public static IReadOnlyList<string> Find(ResolvedRobocopyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var rawTokens = RobocopyArgumentBuilder.TokenizeRawArguments(options.ExtraRawArguments ?? "");
        return All
            .Where(flag => IsTicked(options, flag) || rawTokens.Contains(flag, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>True when the run deletes files at the destination that the source doesn't have.</summary>
    public static bool DeletesAtDestination(ResolvedRobocopyOptions options) =>
        Find(options).Any(flag => flag is "/MIR" or "/PURGE");

    private static bool IsTicked(ResolvedRobocopyOptions options, string flag) => flag switch
    {
        "/MIR" => options.Mirror,
        "/PURGE" => options.Purge,
        "/MOVE" => options.Move,
        "/MOV" => options.MoveFilesOnly,
        _ => false,
    };
}
