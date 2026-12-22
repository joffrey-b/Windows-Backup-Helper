namespace WindowsBackupHelper.Core.Models;

/// <summary>The wording shown to people for a run's outcome.</summary>
public static class RunOutcomeText
{
    /// <param name="outcome">Null for a run that never recorded an ending: still in progress, or
    /// cut short by the app or PC going down.</param>
    public static string Describe(RunOutcome? outcome) => outcome switch
    {
        RunOutcome.Success => "Success",
        RunOutcome.SuccessWithMismatches => "Success, but check the differences found",
        RunOutcome.PartialFailure => "Partly failed",
        RunOutcome.Failed => "Failed",
        RunOutcome.Cancelled => "Cancelled",
        _ => "Not finished",
    };
}
