using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Kernel.Tests.Documents;

/// <summary>The one list of classified audit fields, the kernel's with those its modules register (milestone 3 step 5, S5-7, C-18, D-66, D-90).</summary>
[Trait("Category", "Unit")]
public sealed class PersonalDataCatalogueTests
{
    private static readonly ModuleClassifiedFields Order = new("ProbeOrder", "PROBE_ORDER", ["incotermPlace"]);

    [Fact]
    public void C_18_S5_7_the_catalogue_holds_the_kernel_s_fields_and_the_modules()
    {
        PersonalDataCatalogue catalogue = new([Order]);

        Assert.True(catalogue.IsRegistered("ProbeOrder", "incotermPlace"));
        Assert.False(catalogue.IsRegistered("ProbeOrder", "incoterm"));
        Assert.False(catalogue.IsRegistered("NoSuchEntity", "incotermPlace"));
        Assert.Equal((true, false), (catalogue.IsClassifiedForDocumentType("PROBE_ORDER", "incotermPlace"), catalogue.IsClassifiedForDocumentType("OTHER", "incotermPlace")));
        Assert.Equal((true, false, false), (catalogue.BelongsToDocumentType("ProbeOrder", "PROBE_ORDER"), catalogue.BelongsToDocumentType("ProbeOrder", "OTHER"), catalogue.BelongsToDocumentType("Document", "PROBE_ORDER")));
        Assert.Equal(PersonalDataRegistry.Fields.Keys.Append("ProbeOrder").Order(StringComparer.Ordinal), catalogue.Fields.Keys.Order(StringComparer.Ordinal));
        Assert.False(PersonalDataCatalogue.KernelOnly.IsRegistered("ProbeOrder", "incotermPlace"));
    }

    [Fact]
    public void C_18_S5_7_an_entity_type_two_lists_declare_is_refused_when_the_catalogue_is_built()
    {
        foreach (ModuleClassifiedFields[] modules in new ModuleClassifiedFields[][] { [Order, Order with { Fields = ["note"] }], [Order with { EntityType = "Party" }] })
        {
            Assert.Contains("are declared twice", Assert.Throws<InvalidOperationException>(() => new PersonalDataCatalogue(modules)).Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Three snapshots of a name and six address fields; the address id and the country are not personal data (S5-7).</summary>
    [Fact]
    public void D_90_S5_7_the_classified_fields_of_a_document_are_those_of_its_three_snapshots_and_fit_the_value_row()
    {
        Assert.Equal(21, DocumentSnapshots.ClassifiedFields.Distinct(StringComparer.Ordinal).Count());
        Assert.All(DocumentSnapshots.ClassifiedFields, field => Assert.True(PersonalDataRegistry.IsRegistered("Document", field) && field.Length <= 64));
        Assert.DoesNotContain(DocumentSnapshots.ClassifiedFields, field => field.EndsWith(".addressId", StringComparison.Ordinal) || field.EndsWith(".countryCode", StringComparison.Ordinal));
    }
}
