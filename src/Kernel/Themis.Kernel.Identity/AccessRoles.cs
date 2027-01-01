using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>A master data domain with the role that owns it (P-09, D-78).</summary>
internal sealed record DomainOwner(string Domain, SystemRoleDefinition Role);

/// <summary>
/// The roles Themis brings along (milestone 2 step 13; D-78, P13-2, P13-4; Specification, Role and MasterDataDomain): the one
/// shipped system role, which Themis.Migrator seeds with the catalogue, and the five domain owner roles, which
/// INSTALLATION.BOOTSTRAP creates as ordinary roles the administrator may change afterwards.
/// </summary>
internal static class AccessRoles
{
    /// <summary>Every USER, ROLE, ROLE_ASSIGNMENT, SOD_CONFLICT and MASTER_DATA_DOMAIN command and read, AUDIT.READ and INVARIANT_RUN.READ (D-80, P14-8); not AUDIT.READ_PERSONAL_DATA, which is given on purpose (P13-4).</summary>
    public static SystemRoleDefinition AccessAdministrator { get; } = new(Code.From(SystemRoles.AccessAdministrator), "Access administrator",
    [
        PermissionCatalog.UserCreate,
        PermissionCatalog.UserUpdate,
        PermissionCatalog.UserDisable,
        PermissionCatalog.UserEnable,
        PermissionCatalog.UserAnonymise,
        PermissionCatalog.UserRead,
        PermissionCatalog.RoleCreate,
        PermissionCatalog.RoleUpdate,
        PermissionCatalog.RoleSetPermissions,
        PermissionCatalog.RoleRead,
        PermissionCatalog.RoleAssignmentAssign,
        PermissionCatalog.RoleAssignmentEnd,
        PermissionCatalog.RoleAssignmentRead,
        PermissionCatalog.SodConflictCreate,
        PermissionCatalog.SodConflictRead,
        PermissionCatalog.MasterDataDomainSetOwner,
        PermissionCatalog.MasterDataDomainRead,
        PermissionCatalog.AuditRead,
        PermissionCatalog.InvariantRunRead,
    ]);

    /// <summary>
    /// The five domains with their owner roles. PARTY_OWNER holds no ANONYMISE (party, address, contact) and not PARTY.OVERRIDE_DUPLICATE: all are
    /// Sensitive and are given on purpose. Fiscal years, periods and settings belong to no master data domain, so no owner role
    /// holds their commands.
    /// </summary>
    public static IReadOnlyList<DomainOwner> Owners { get; } =
    [
        new("ORGANISATION", new(Code.From("ORGANISATION_OWNER"), "Organisation owner",
        [
            PermissionCatalog.CompanyCreate,
            PermissionCatalog.CompanyUpdate,
            PermissionCatalog.CompanyDeactivate,
            PermissionCatalog.CompanyReactivate,
            PermissionCatalog.CompanyRead,
            PermissionCatalog.SiteCreate,
            PermissionCatalog.SiteUpdate,
            PermissionCatalog.SiteRead,
            PermissionCatalog.WarehouseCreate,
            PermissionCatalog.WarehouseUpdate,
            PermissionCatalog.WarehouseBlock,
            PermissionCatalog.WarehouseUnblock,
            PermissionCatalog.WarehouseDeactivate,
            PermissionCatalog.WarehouseReactivate,
            PermissionCatalog.WarehouseRead,
            PermissionCatalog.NumberSeriesCreate,
            PermissionCatalog.NumberSeriesUpdate,
            PermissionCatalog.NumberSeriesRead,
            PermissionCatalog.InstallationNumberSeriesUpdate,
            PermissionCatalog.InstallationNumberSeriesRead,
        ])),
        new("CHART_OF_ACCOUNTS", new(Code.From("CHART_OWNER"), "Chart of accounts owner",
        [
            PermissionCatalog.ChartOfAccountsCreate,
            PermissionCatalog.ChartOfAccountsUpdate,
            PermissionCatalog.ChartOfAccountsRead,
            PermissionCatalog.AccountCreate,
            PermissionCatalog.AccountUpdate,
            PermissionCatalog.AccountBlock,
            PermissionCatalog.AccountUnblock,
            PermissionCatalog.AccountDeactivate,
            PermissionCatalog.AccountReactivate,
            PermissionCatalog.AccountRead,
            // Milestone 3 step 2 (D-86, P32-7).
            PermissionCatalog.ExchangeRateCreate,
            PermissionCatalog.ExchangeRateUpdate,
            PermissionCatalog.ExchangeRateRead,
        ])),
        new("PARTY", new(Code.From("PARTY_OWNER"), "Party owner",
        [
            PermissionCatalog.PartyCreate,
            PermissionCatalog.PartyUpdate,
            PermissionCatalog.PartyBlock,
            PermissionCatalog.PartyUnblock,
            PermissionCatalog.PartyDeactivate,
            PermissionCatalog.PartyReactivate,
            PermissionCatalog.PartyRead,
            // Milestone 3 step 3 (D-88): the address and contact commands without the two ANONYMISE.
            PermissionCatalog.AddressCreate,
            PermissionCatalog.AddressUpdate,
            PermissionCatalog.AddressRead,
            PermissionCatalog.ContactCreate,
            PermissionCatalog.ContactUpdate,
            PermissionCatalog.ContactDeactivate,
            PermissionCatalog.ContactReactivate,
            PermissionCatalog.ContactRead,
            PermissionCatalog.PartyRoleCreate,
            PermissionCatalog.PartyRoleUpdate,
            PermissionCatalog.PartyRoleBlock,
            PermissionCatalog.PartyRoleUnblock,
            PermissionCatalog.PartyRoleDeactivate,
            PermissionCatalog.PartyRoleReactivate,
            PermissionCatalog.PartyRoleRead,
            // Milestone 3 step 2 (D-86, P32-7).
            PermissionCatalog.PaymentTermsCreate,
            PermissionCatalog.PaymentTermsUpdate,
            PermissionCatalog.PaymentTermsRead,
        ])),
        new("ITEM", new(Code.From("ITEM_OWNER"), "Item owner",
        [
            PermissionCatalog.ItemCreate,
            PermissionCatalog.ItemUpdate,
            PermissionCatalog.ItemRead,
            PermissionCatalog.ItemCompanyCreate,
            PermissionCatalog.ItemCompanyUpdate,
            PermissionCatalog.ItemCompanyBlock,
            PermissionCatalog.ItemCompanyUnblock,
            PermissionCatalog.ItemCompanyDeactivate,
            PermissionCatalog.ItemCompanyReactivate,
            PermissionCatalog.ItemCompanyRead,
            PermissionCatalog.LotCreate,
            PermissionCatalog.LotUpdate,
            PermissionCatalog.LotBlock,
            PermissionCatalog.LotRelease,
            PermissionCatalog.LotRead,
            // Milestone 3 step 4 (D-89): the certificates of lots.
            PermissionCatalog.AttachmentCreate,
            PermissionCatalog.AttachmentRead,
            PermissionCatalog.AttachmentContentRead,
            // Milestone 3 step 2 (D-86, P32-16).
            PermissionCatalog.ItemUnitCreate,
            PermissionCatalog.ItemUnitUpdate,
            PermissionCatalog.ItemUnitRead,
        ])),
        new("POSTING_PROFILE", new(Code.From("POSTING_PROFILE_OWNER"), "Posting profile owner",
        [
            PermissionCatalog.ItemPostingGroupCreate,
            PermissionCatalog.ItemPostingGroupUpdate,
            PermissionCatalog.ItemPostingGroupRead,
            PermissionCatalog.PostingProfileRuleCreate,
            PermissionCatalog.PostingProfileRuleUpdate,
            PermissionCatalog.PostingProfileRuleEnd,
            PermissionCatalog.PostingProfileRuleRead,
        ])),
    ];
}
