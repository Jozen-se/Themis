using Themis.Kernel.Contracts.Settings;

namespace Themis.Kernel.Tests.Settings;

/// <summary>
/// The keys of master_data.duplicate_check_fields (R-MD-01, D-73; milestone 2 step 8b, P8-7): each of the seven allowed
/// values gives its own keys, and a stored value outside the seven falls back to all three, so the check is never
/// switched off by a value the catalogue does not allow (RR-149).
/// </summary>
[Trait("Category", "Unit")]
public sealed class DuplicateCheckFieldsTests
{
    [Theory]
    [InlineData("organisation_number|vat_number|name", new[] { "name", "organisation_number", "vat_number" })]
    [InlineData("organisation_number|vat_number", new[] { "organisation_number", "vat_number" })]
    [InlineData("organisation_number|name", new[] { "name", "organisation_number" })]
    [InlineData("vat_number|name", new[] { "name", "vat_number" })]
    [InlineData("organisation_number", new[] { "organisation_number" })]
    [InlineData("vat_number", new[] { "vat_number" })]
    [InlineData("name", new[] { "name" })]
    public void R_MD_01_each_allowed_value_gives_its_own_keys(string value, string[] keys)
    {
        Assert.Equal(keys, DuplicateCheckFields.Parse(value).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("name|vat_number")]
    [InlineData("vat_number|organisation_number")]
    [InlineData("organisation_number|vat_number|name|")]
    [InlineData("ORGANISATION_NUMBER")]
    [InlineData(" name")]
    [InlineData("email")]
    [InlineData("none")]
    public void R_MD_01_a_stored_value_outside_the_seven_falls_back_to_all_three_keys(string? value)
    {
        Assert.DoesNotContain(value, DuplicateCheckFields.AllowedValues);
        Assert.Equal(["name", "organisation_number", "vat_number"], DuplicateCheckFields.Parse(value).Order(StringComparer.Ordinal));
    }
}
