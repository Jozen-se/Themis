using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>
/// The payload of every PARTY event (milestone 2 step 8a; D-66, D-73, P8-5): an explicit record, never the row object, so
/// no event carries a classified field or a reason. Schema version 1 (no event has left the installation, D-66).
/// </summary>
internal sealed record PartyEventPayload(Guid Id, string PartyNumber, PartyType PartyType, CountryCode CountryCode, MasterDataStatus Status, long Version)
{
    public static PartyEventPayload From(PartyRow party) => new(party.Id, party.PartyNumber, party.PartyType, party.CountryCode, party.Status, party.Version);
}

/// <summary>
/// The payload of every COMPANY event (milestone 2 step 8a; D-66, D-73, P8-5): the company's fields without legalName,
/// organisationNumber and vatNumber, as an explicit record, never the row object. Schema version 1.
/// </summary>
internal sealed record CompanyEventPayload(
    Guid Id,
    Code Code,
    Guid PartyId,
    CountryCode CountryCode,
    CurrencyCode BaseCurrency,
    string TimeZone,
    int FiscalYearStartMonth,
    Guid ChartOfAccountsId,
    RoundingMode RoundingMode,
    TaxRoundingLevel TaxRoundingLevel,
    CompanyStatus Status,
    long Version)
{
    public static CompanyEventPayload From(CompanyInfo company) => new(
        company.Id,
        company.Code,
        company.PartyId,
        company.CountryCode,
        company.BaseCurrency,
        company.TimeZone,
        company.FiscalYearStartMonth,
        company.ChartOfAccountsId,
        company.RoundingMode,
        company.TaxRoundingLevel,
        company.Status,
        company.Version);
}
