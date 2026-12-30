using Themis.Kernel.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Organisation;

/// <summary>
/// The check of a time zone name (D-87, R-TIME-01) gives one answer for one input, whatever the process looked up before. .NET keeps
/// the zones it has found, and finds them again in any letter case. Every test therefore sets the state itself and does not rely on
/// another test: "known" looks the official spelling up first, the state in which the check accepted another case before D-87, and
/// "new process" clears what .NET keeps. Another test running at the same time can only change one state into the other.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TimeZoneNameTests
{
    [Theory]
    [InlineData("Europe/Helsinki", "europe/helsinki")]
    [InlineData("Europe/Helsinki", "EUROPE/HELSINKI")]
    [InlineData("Etc/GMT+12", "etc/gmt+12")]
    [InlineData("UTC", "utc")]
    public void D_87_a_name_in_another_letter_case_is_refused_in_a_new_process_and_when_the_official_spelling_is_known(string official, string typed)
    {
        TimeZoneInfo.ClearCachedData();
        Error inNewProcess = Assert.Single(Check(typed));
        Assert.Equal(official, TimeZoneInfo.FindSystemTimeZoneById(official).Id);
        Error whenKnown = Assert.Single(Check(typed));

        Assert.Equal("time_zone_invalid", inNewProcess.Code);
        Assert.Equal((inNewProcess.Code, inNewProcess.Message), (whenKnown.Code, whenKnown.Message));
        Assert.Equal($"'{typed}' is not an IANA time zone name in its official spelling, such as Europe/Stockholm.", whenKnown.Message);
    }

    [Theory]
    [InlineData("Europe/Helsinki")]
    [InlineData(" Europe/Helsinki ")]
    [InlineData("Etc/GMT+12")]
    [InlineData("UTC")]
    public void D_87_R_TIME_01_the_official_spelling_is_accepted_in_a_new_process_and_when_it_is_known(string typed)
    {
        TimeZoneInfo.ClearCachedData();
        Assert.Empty(Check(typed));
        Assert.Empty(Check(typed));
    }

    private static List<Error> Check(string name) => [.. OrganisationValidation.TimeZone(name, "time_zone", required: true)];
}
