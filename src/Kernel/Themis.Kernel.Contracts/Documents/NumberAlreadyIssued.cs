namespace Themis.Kernel.Contracts.Documents;

/// <summary>
/// The rejection of a number that a series would give a second time after its prefix or padding changed (R-DOC-01, D-77): the
/// unique index on the number refuses it (RR-45), the command's work is rolled back and the counter with it (R-DOC-07), so the
/// same answer comes until the format changes again. Shared by the capabilities that number their records.
/// </summary>
public static class NumberAlreadyIssued
{
    public const string RuleId = "R-DOC-01";
    public const string Code = "number_already_issued";

    public static string Message(string what) =>
        $"The number series gives a {what} number that was already issued, which happens after a change of its format. Change the prefix or the padding of the series so that its next number is a new one.";
}
