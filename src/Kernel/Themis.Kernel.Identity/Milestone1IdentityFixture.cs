using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// The identity fixture of milestone 1 step 4 (approved step brief): two test users mapped to the subjects of the
/// Keycloak realm in docker/keycloak/themis-realm.json. The clerk holds roles giving ITEM.CREATE and
/// INVENTORY_ADJUSTMENT.CREATE, UPDATE, POST and DISCARD; the preparer prepares adjustments only, without POST and
/// without ITEM.CREATE (step 5 brief, acceptance 6: the preparer without ITEM.CREATE gets 403); both are assigned
/// to company SE01 without site restriction. Both also hold the TYPE.READ permissions of the milestone's resource
/// types (D-47). Since milestone 2 step 2a a third user, the settings administrator, holds SETTINGS_ADMINISTRATOR,
/// so the clerk's permissions are again exactly those milestone 1 proves (RR-101), and since milestone 2 step 3 a fourth,
/// the organisation administrator, holds ORGANISATION_ADMINISTRATOR; neither is in the Keycloak realm, because no
/// Keycloak test needs them. Every value is test data; the identifiers are fixed so that seeding is idempotent and
/// tests can name the rows.
/// </summary>
internal static class Milestone1IdentityFixture
{
    public static Guid ClerkId { get; } = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static Guid PreparerId { get; } = Guid.Parse("22222222-2222-4222-8222-222222222222");
    public static Guid SettingsAdministratorId { get; } = Guid.Parse("33333333-3333-4333-8333-333333333333");
    public static Guid OrganisationAdministratorId { get; } = Guid.Parse("44444444-4444-4444-8444-444444444444");
    public static Guid PreparerRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000301");
    public static Guid PosterRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000302");
    public static Guid ItemMaintainerRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000303");
    public static Guid SettingsAdministratorRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000304");
    public static Guid OrganisationAdministratorRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000305");
    public static Guid JournalPreparerRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000306");
    public static Guid JournalPosterRoleId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000307");
    public static Guid ClerkPreparerAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000401");
    public static Guid ClerkPosterAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000402");
    public static Guid PreparerAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000403");
    public static Guid ClerkItemMaintainerAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000404");
    public static Guid SettingsAdministratorAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000406");
    public static Guid OrganisationAdministratorAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000407");
    public static Guid ClerkJournalPreparerAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000408");
    public static Guid ClerkJournalPosterAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000409");
    public static Guid PreparerJournalPreparerAssignmentId { get; } = Guid.Parse("00000000-0000-7000-8000-000000000410");

    /// <summary>The Keycloak user ids of the realm export, which the provider issues as the <c>sub</c> claim.</summary>
    public const string ClerkSubject = "cccccccc-1111-4111-8111-cccccccccccc";
    public const string PreparerSubject = "dddddddd-2222-4222-8222-dddddddddddd";

    /// <summary>The settings administrator's subject; test tokens only, not in the Keycloak realm (RR-101).</summary>
    public const string SettingsAdministratorSubject = "eeeeeeee-3333-4333-8333-eeeeeeeeeeee";

    /// <summary>The organisation administrator's subject (milestone 2 step 3); test tokens only, not in the Keycloak realm.</summary>
    public const string OrganisationAdministratorSubject = "ffffffff-4444-4444-8444-ffffffffffff";

    public const string ClerkUsername = "clerk";
    public const string PreparerUsername = "preparer";

    /// <summary>Development passwords of the realm export; never used outside the local stack and the tests.</summary>
    public const string ClerkPassword = "clerk";
    public const string PreparerPassword = "preparer";

    /// <summary>Prepares adjustments: everything but posting, and no item maintenance.</summary>
    public const string PreparerRoleCode = "INVENTORY_PREPARER";

    /// <summary>Maintains items: ITEM.CREATE with its read, held by the clerk only (step 5 brief, acceptance 6).</summary>
    public const string ItemMaintainerRoleCode = "ITEM_MAINTAINER";

    /// <summary>Posts and, since milestone 2 step 9, reverses adjustments: the Sensitive permissions alone, so the two roles never collide (R-SEC-02).</summary>
    public const string PosterRoleCode = "INVENTORY_POSTER";

    /// <summary>Administers settings (milestone 2 step 2): SETTING.SET, SETTING.CLEAR and SETTING.READ, held by the settings administrator only (RR-101).</summary>
    public const string SettingsAdministratorRoleCode = "SETTINGS_ADMINISTRATOR";

    /// <summary>
    /// Administers the organisation (milestone 2 step 3): the chart of accounts header, company, site and warehouse
    /// commands with their reads, since step 4 the account commands with ACCOUNT.READ and, since step 5, the item posting group and posting profile rule commands with their reads, held by the organisation administrator only, so the clerk's permissions stay those
    /// milestone 1 proves. Its company-wide assignment in SE01 satisfies the installation-scope commands (RR-52).
    /// </summary>
    public const string OrganisationAdministratorRoleCode = "ORGANISATION_ADMINISTRATOR";

    /// <summary>Prepares manual journals (milestone 2 step 11, P11-2): drafts and read, held in SE01 by the holders of the inventory preparer role.</summary>
    public const string JournalPreparerRoleCode = "JOURNAL_PREPARER";

    /// <summary>
    /// Posts and reverses manual journals (P11-2), held in SE01 by the holder of the inventory poster role, who holds no account
    /// command and no FISCAL_PERIOD.REOPEN (R-SEC-02). The clerk holds both journal roles and can create and post alone, a stated
    /// limit until step 13 (R-SEC-03, P11-11).
    /// </summary>
    public const string JournalPosterRoleCode = "JOURNAL_POSTER";

    /// <summary>Assignments start with the fixture's fiscal year and never end.</summary>
    public static BusinessDate ValidFrom { get; } = BusinessDate.Parse("2026-01-01");

    /// <summary>The ids of the five owner roles and the five master data domains (D-78, P13-2), in the order of <see cref="AccessRoles.Owners"/>.</summary>
    public static Guid OwnerRoleId(int index) => Guid.Parse($"00000000-0000-7000-8000-00000000031{index}");

    public static Guid DomainId(int index) => Guid.Parse($"00000000-0000-7000-8000-00000000050{index}");

    /// <summary>Builds the fixture for the company the organisation fixture seeds (step 3).</summary>
    public static IdentityFixtureDefinition For(Guid companyId) => new(
        [
            new UserDefinition(ClerkId, ClerkSubject, "Clerk Carlsson", "clerk@themis.local", IsServiceAccount: false, UserStatus.Active),
            new UserDefinition(PreparerId, PreparerSubject, "Preparer Persson", "preparer@themis.local", IsServiceAccount: false, UserStatus.Active),
            new UserDefinition(SettingsAdministratorId, SettingsAdministratorSubject, "Settings Svensson", "settings@themis.local", IsServiceAccount: false, UserStatus.Active),
            new UserDefinition(OrganisationAdministratorId, OrganisationAdministratorSubject, "Organisation Olsson", "organisation@themis.local", IsServiceAccount: false, UserStatus.Active),
        ],
        [
            new RoleDefinition(PreparerRoleId, Code.From(PreparerRoleCode), "Inventory preparer",
            [
                PermissionCatalog.CompanyRead,
                PermissionCatalog.ItemRead,
                PermissionCatalog.InventoryAdjustmentCreate,
                PermissionCatalog.InventoryAdjustmentUpdate,
                PermissionCatalog.InventoryAdjustmentDiscard,
                PermissionCatalog.InventoryAdjustmentRead,
                // Milestone 2 step 10 (P10-2): the drafts and read of the stock status change, as the adjustment's.
                PermissionCatalog.StockStatusChangeCreate,
                PermissionCatalog.StockStatusChangeUpdate,
                PermissionCatalog.StockStatusChangeDiscard,
                PermissionCatalog.StockStatusChangeRead,
            ]),
            new RoleDefinition(PosterRoleId, Code.From(PosterRoleCode), "Inventory poster",
            [
                PermissionCatalog.InventoryAdjustmentPost,
                // Milestone 2 step 9 (P9-9): who posts an adjustment may reverse one.
                PermissionCatalog.InventoryAdjustmentReverse,
                PermissionCatalog.StockStatusChangePost,
                PermissionCatalog.StockStatusChangeReverse,
            ]),
            new RoleDefinition(ItemMaintainerRoleId, Code.From(ItemMaintainerRoleCode), "Item maintainer",
            [
                PermissionCatalog.ItemCreate,
                PermissionCatalog.ItemRead,
            ]),
            new RoleDefinition(SettingsAdministratorRoleId, Code.From(SettingsAdministratorRoleCode), "Settings administrator",
            [
                PermissionCatalog.SettingSet,
                PermissionCatalog.SettingClear,
                PermissionCatalog.SettingRead,
            ]),
            new RoleDefinition(OrganisationAdministratorRoleId, Code.From(OrganisationAdministratorRoleCode), "Organisation administrator",
            [
                PermissionCatalog.CompanyCreate,
                PermissionCatalog.CompanyUpdate,
                PermissionCatalog.CompanyRead,
                PermissionCatalog.ChartOfAccountsCreate,
                PermissionCatalog.ChartOfAccountsUpdate,
                PermissionCatalog.ChartOfAccountsRead,
                PermissionCatalog.SiteCreate,
                PermissionCatalog.SiteUpdate,
                PermissionCatalog.SiteRead,
                PermissionCatalog.WarehouseCreate,
                PermissionCatalog.WarehouseUpdate,
                PermissionCatalog.WarehouseRead,
                // Milestone 2 step 4 (D-69): the account commands and ACCOUNT.READ. The role holds no MANUAL_JOURNAL.POST (R-SEC-02, D-70).
                PermissionCatalog.AccountCreate,
                PermissionCatalog.AccountUpdate,
                PermissionCatalog.AccountBlock,
                PermissionCatalog.AccountUnblock,
                PermissionCatalog.AccountDeactivate,
                PermissionCatalog.AccountReactivate,
                PermissionCatalog.AccountRead,
                // Milestone 2 step 5 (D-71): the item posting group and posting profile rule commands with their reads. The role
                // holds no INVENTORY_ADJUSTMENT.POST, so the P5-12 pairs hold (R-SEC-02).
                PermissionCatalog.ItemPostingGroupCreate,
                PermissionCatalog.ItemPostingGroupUpdate,
                PermissionCatalog.ItemPostingGroupRead,
                PermissionCatalog.PostingProfileRuleCreate,
                PermissionCatalog.PostingProfileRuleUpdate,
                PermissionCatalog.PostingProfileRuleEnd,
                PermissionCatalog.PostingProfileRuleRead,
                // Milestone 2 step 6: the fiscal year, period and number series commands with their reads. FISCAL_PERIOD.POST_SOFT_CLOSED
                // is held by no fixture role; the tests assign it where they need it (P6-8).
                PermissionCatalog.FiscalYearCreate,
                PermissionCatalog.FiscalYearRead,
                PermissionCatalog.FiscalPeriodSoftClose,
                PermissionCatalog.FiscalPeriodReopen,
                PermissionCatalog.FiscalPeriodClose,
                PermissionCatalog.NumberSeriesCreate,
                PermissionCatalog.NumberSeriesUpdate,
                PermissionCatalog.NumberSeriesRead,
                PermissionCatalog.InstallationNumberSeriesUpdate,
                PermissionCatalog.InstallationNumberSeriesRead,
                // Milestone 2 step 7a (P7-10): the warehouse, company and ITEM_COMPANY lifecycle commands and ITEM_COMPANY.READ.
                PermissionCatalog.WarehouseBlock,
                PermissionCatalog.WarehouseUnblock,
                PermissionCatalog.WarehouseDeactivate,
                PermissionCatalog.WarehouseReactivate,
                PermissionCatalog.CompanyDeactivate,
                PermissionCatalog.CompanyReactivate,
                PermissionCatalog.ItemCompanyBlock,
                PermissionCatalog.ItemCompanyUnblock,
                PermissionCatalog.ItemCompanyDeactivate,
                PermissionCatalog.ItemCompanyReactivate,
                PermissionCatalog.ItemCompanyRead,
                // Milestone 2 step 7b (P7-10): ITEM.UPDATE, ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE.
                PermissionCatalog.ItemUpdate,
                PermissionCatalog.ItemCompanyCreate,
                PermissionCatalog.ItemCompanyUpdate,
                // Milestone 2 step 8b (P8-12): the eight PARTY permissions. PARTY.OVERRIDE_DUPLICATE is held by no fixture role; the
                // tests assign it where they need it (P8-14, as FISCAL_PERIOD.POST_SOFT_CLOSED).
                PermissionCatalog.PartyCreate,
                PermissionCatalog.PartyUpdate,
                PermissionCatalog.PartyBlock,
                PermissionCatalog.PartyUnblock,
                PermissionCatalog.PartyDeactivate,
                PermissionCatalog.PartyReactivate,
                PermissionCatalog.PartyAnonymise,
                PermissionCatalog.PartyRead,
                // Milestone 3 step 3 (D-88): the ten address and contact permissions.
                PermissionCatalog.AddressCreate,
                PermissionCatalog.AddressUpdate,
                PermissionCatalog.AddressAnonymise,
                PermissionCatalog.AddressRead,
                PermissionCatalog.ContactCreate,
                PermissionCatalog.ContactUpdate,
                PermissionCatalog.ContactDeactivate,
                PermissionCatalog.ContactReactivate,
                PermissionCatalog.ContactAnonymise,
                PermissionCatalog.ContactRead,
                // Milestone 3 step 3, release 3-2 (D-88): the seven party role permissions.
                PermissionCatalog.PartyRoleCreate,
                PermissionCatalog.PartyRoleUpdate,
                PermissionCatalog.PartyRoleBlock,
                PermissionCatalog.PartyRoleUnblock,
                PermissionCatalog.PartyRoleDeactivate,
                PermissionCatalog.PartyRoleReactivate,
                PermissionCatalog.PartyRoleRead,
                // Milestone 2 step 12 (P12-2): the five LOT permissions, held where ITEM.UPDATE is.
                PermissionCatalog.LotCreate,
                PermissionCatalog.LotUpdate,
                PermissionCatalog.LotBlock,
                PermissionCatalog.LotRelease,
                PermissionCatalog.LotRead,
                // Milestone 3 step 4 (D-89): the three attachment permissions.
                PermissionCatalog.AttachmentCreate,
                PermissionCatalog.AttachmentRead,
                PermissionCatalog.AttachmentContentRead,
                // Milestone 3 step 2 (P32-7): payment terms and exchange rates.
                PermissionCatalog.PaymentTermsCreate,
                PermissionCatalog.PaymentTermsUpdate,
                PermissionCatalog.PaymentTermsRead,
                PermissionCatalog.ExchangeRateCreate,
                PermissionCatalog.ExchangeRateUpdate,
                PermissionCatalog.ExchangeRateRead,
                // Milestone 3 step 2, release 2-2 (P32-16): item units.
                PermissionCatalog.ItemUnitCreate,
                PermissionCatalog.ItemUnitUpdate,
                PermissionCatalog.ItemUnitRead,
            ]),
            new RoleDefinition(JournalPreparerRoleId, Code.From(JournalPreparerRoleCode), "Journal preparer",
            [
                PermissionCatalog.ManualJournalCreate,
                PermissionCatalog.ManualJournalUpdate,
                PermissionCatalog.ManualJournalDiscard,
                PermissionCatalog.ManualJournalRead,
            ]),
            new RoleDefinition(JournalPosterRoleId, Code.From(JournalPosterRoleCode), "Journal poster",
            [
                PermissionCatalog.ManualJournalPost,
                PermissionCatalog.ManualJournalReverse,
                PermissionCatalog.ManualJournalRead,
            ]),
            // Milestone 2 step 13 (D-78): the owner roles a bootstrap creates, assigned to nobody here.
            .. AccessRoles.Owners.Select((owner, index) => new RoleDefinition(OwnerRoleId(index + 1), owner.Role.Code, owner.Role.Name, owner.Role.Permissions)),
        ],
        [
            new RoleAssignmentDefinition(ClerkPreparerAssignmentId, ClerkId, PreparerRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(ClerkPosterAssignmentId, ClerkId, PosterRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(PreparerAssignmentId, PreparerId, PreparerRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(ClerkItemMaintainerAssignmentId, ClerkId, ItemMaintainerRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(SettingsAdministratorAssignmentId, SettingsAdministratorId, SettingsAdministratorRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(OrganisationAdministratorAssignmentId, OrganisationAdministratorId, OrganisationAdministratorRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(ClerkJournalPreparerAssignmentId, ClerkId, JournalPreparerRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(ClerkJournalPosterAssignmentId, ClerkId, JournalPosterRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
            new RoleAssignmentDefinition(PreparerJournalPreparerAssignmentId, PreparerId, JournalPreparerRoleId, companyId, SiteId: null, ValidFrom, ValidTo: null),
        ],
        [.. AccessRoles.Owners.Select((owner, index) => new MasterDataDomainDefinition(DomainId(index + 1), owner.Domain, OwnerRoleId(index + 1)))]);
}
