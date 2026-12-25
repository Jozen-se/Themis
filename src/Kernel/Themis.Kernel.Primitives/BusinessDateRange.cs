namespace Themis.Kernel.Primitives;

/// <summary>
/// The dates a command may carry or compute (D-77): 1900-01-01 to 2999-12-31. The first and the last calendar day lie
/// outside, which PostgreSQL would store as -infinity and infinity, and so does every date from which a computed one could
/// pass the end of the calendar.
/// </summary>
public static class BusinessDateRange
{
    public const string OutOfRangeCode = "date_out_of_range";

    public static BusinessDate First { get; } = new(new DateOnly(1900, 1, 1));

    public static BusinessDate Last { get; } = new(new DateOnly(2999, 12, 31));

    /// <summary>One error, naming the field, for each date given outside the range; an absent date is another check's matter.</summary>
    public static IEnumerable<Error> Check(params (string Field, BusinessDate? Date)[] dates)
    {
        ArgumentNullException.ThrowIfNull(dates);
        foreach ((string field, BusinessDate? date) in dates)
        {
            if (date is { } given && (given < First || given > Last))
            {
                yield return Error.Validation(OutOfRangeCode, $"A date lies from {First} to {Last}; {field} is {given}.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = field });
            }
        }
    }
}
