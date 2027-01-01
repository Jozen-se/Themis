using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Identity;

/// <summary>
/// The command catalogue of this build as permissions (Phase 0 Specification, Security entities): one permission
/// per command and one TYPE.READ per resource type with a query (D-47). Themis.Migrator seeds the catalogue on
/// every run and never removes a permission. A unit test holds the catalogue and the command and query types to
/// each other in both directions: every type names a permission here, and every permission here has its type, is
/// checked inside a handler (<see cref="HandlerChecked"/>, milestone 2 step 6), or is listed in
/// <see cref="AwaitingCommands"/> with the milestone step that builds the command (Build Brief, step 4
/// named the INVENTORY_ADJUSTMENT verbs ahead of steps 7 and 8, which built them).
/// </summary>
internal static class PermissionCatalog
{
    public const string CompanyRead = "COMPANY.READ";
    public const string ItemCreate = "ITEM.CREATE";
    public const string ItemRead = "ITEM.READ";
    public const string InventoryAdjustmentCreate = "INVENTORY_ADJUSTMENT.CREATE";
    public const string InventoryAdjustmentUpdate = "INVENTORY_ADJUSTMENT.UPDATE";
    public const string InventoryAdjustmentPost = "INVENTORY_ADJUSTMENT.POST";
    public const string InventoryAdjustmentReverse = "INVENTORY_ADJUSTMENT.REVERSE";
    public const string InventoryAdjustmentDiscard = "INVENTORY_ADJUSTMENT.DISCARD";
    public const string InventoryAdjustmentRead = "INVENTORY_ADJUSTMENT.READ";
    public const string StockStatusChangeCreate = "STOCK_STATUS_CHANGE.CREATE";
    public const string StockStatusChangeUpdate = "STOCK_STATUS_CHANGE.UPDATE";
    public const string StockStatusChangeDiscard = "STOCK_STATUS_CHANGE.DISCARD";
    public const string StockStatusChangePost = "STOCK_STATUS_CHANGE.POST";
    public const string StockStatusChangeReverse = "STOCK_STATUS_CHANGE.REVERSE";
    public const string StockStatusChangeRead = "STOCK_STATUS_CHANGE.READ";
    public const string ManualJournalCreate = "MANUAL_JOURNAL.CREATE";
    public const string ManualJournalUpdate = "MANUAL_JOURNAL.UPDATE";
    public const string ManualJournalDiscard = "MANUAL_JOURNAL.DISCARD";
    public const string ManualJournalPost = "MANUAL_JOURNAL.POST";
    public const string ManualJournalReverse = "MANUAL_JOURNAL.REVERSE";
    public const string ManualJournalRead = "MANUAL_JOURNAL.READ";
    public const string SettingSet = "SETTING.SET";
    public const string SettingClear = "SETTING.CLEAR";
    public const string SettingRead = "SETTING.READ";
    public const string CompanyCreate = "COMPANY.CREATE";
    public const string CompanyUpdate = "COMPANY.UPDATE";
    public const string ChartOfAccountsCreate = "CHART_OF_ACCOUNTS.CREATE";
    public const string ChartOfAccountsUpdate = "CHART_OF_ACCOUNTS.UPDATE";
    public const string ChartOfAccountsRead = "CHART_OF_ACCOUNTS.READ";
    public const string SiteCreate = "SITE.CREATE";
    public const string SiteUpdate = "SITE.UPDATE";
    public const string SiteRead = "SITE.READ";
    public const string WarehouseCreate = "WAREHOUSE.CREATE";
    public const string WarehouseUpdate = "WAREHOUSE.UPDATE";
    public const string WarehouseRead = "WAREHOUSE.READ";
    public const string WarehouseBlock = "WAREHOUSE.BLOCK";
    public const string WarehouseUnblock = "WAREHOUSE.UNBLOCK";
    public const string WarehouseDeactivate = "WAREHOUSE.DEACTIVATE";
    public const string WarehouseReactivate = "WAREHOUSE.REACTIVATE";
    public const string CompanyDeactivate = "COMPANY.DEACTIVATE";
    public const string CompanyReactivate = "COMPANY.REACTIVATE";
    public const string ItemCompanyBlock = "ITEM_COMPANY.BLOCK";
    public const string ItemCompanyUnblock = "ITEM_COMPANY.UNBLOCK";
    public const string ItemCompanyDeactivate = "ITEM_COMPANY.DEACTIVATE";
    public const string ItemCompanyReactivate = "ITEM_COMPANY.REACTIVATE";
    public const string ItemCompanyRead = "ITEM_COMPANY.READ";
    public const string ItemUpdate = "ITEM.UPDATE";
    public const string ItemCompanyCreate = "ITEM_COMPANY.CREATE";
    public const string ItemCompanyUpdate = "ITEM_COMPANY.UPDATE";
    public const string AccountCreate = "ACCOUNT.CREATE";
    public const string AccountUpdate = "ACCOUNT.UPDATE";
    public const string AccountBlock = "ACCOUNT.BLOCK";
    public const string AccountUnblock = "ACCOUNT.UNBLOCK";
    public const string AccountDeactivate = "ACCOUNT.DEACTIVATE";
    public const string AccountReactivate = "ACCOUNT.REACTIVATE";
    public const string AccountRead = "ACCOUNT.READ";
    public const string ItemPostingGroupCreate = "ITEM_POSTING_GROUP.CREATE";
    public const string ItemPostingGroupUpdate = "ITEM_POSTING_GROUP.UPDATE";
    public const string ItemPostingGroupRead = "ITEM_POSTING_GROUP.READ";
    public const string LotCreate = "LOT.CREATE";
    public const string LotUpdate = "LOT.UPDATE";
    public const string LotBlock = "LOT.BLOCK_LOT";
    public const string LotRelease = "LOT.RELEASE_LOT";
    public const string LotRead = "LOT.READ";
    public const string PaymentTermsCreate = "PAYMENT_TERMS.CREATE";
    public const string PaymentTermsUpdate = "PAYMENT_TERMS.UPDATE";
    public const string PaymentTermsRead = "PAYMENT_TERMS.READ";
    public const string ExchangeRateCreate = "EXCHANGE_RATE.CREATE";
    public const string ExchangeRateUpdate = "EXCHANGE_RATE.UPDATE";
    public const string ExchangeRateRead = "EXCHANGE_RATE.READ";
    public const string ItemUnitCreate = "ITEM_UNIT.CREATE";
    public const string ItemUnitUpdate = "ITEM_UNIT.UPDATE";
    public const string ItemUnitRead = "ITEM_UNIT.READ";
    public const string PostingProfileRuleCreate = "POSTING_PROFILE_RULE.CREATE";
    public const string PostingProfileRuleUpdate = "POSTING_PROFILE_RULE.UPDATE";
    public const string PostingProfileRuleEnd = "POSTING_PROFILE_RULE.END";
    public const string PostingProfileRuleRead = "POSTING_PROFILE_RULE.READ";
    public const string FiscalYearCreate = "FISCAL_YEAR.CREATE";
    public const string FiscalYearRead = "FISCAL_YEAR.READ";
    public const string FiscalPeriodSoftClose = "FISCAL_PERIOD.SOFT_CLOSE";
    public const string FiscalPeriodClose = "FISCAL_PERIOD.CLOSE";
    public const string FiscalPeriodPostSoftClosed = "FISCAL_PERIOD.POST_SOFT_CLOSED";
    public const string NumberSeriesCreate = "NUMBER_SERIES.CREATE";
    public const string NumberSeriesUpdate = "NUMBER_SERIES.UPDATE";
    public const string NumberSeriesRead = "NUMBER_SERIES.READ";
    public const string InstallationNumberSeriesUpdate = "INSTALLATION_NUMBER_SERIES.UPDATE";
    public const string InstallationNumberSeriesRead = "INSTALLATION_NUMBER_SERIES.READ";
    public const string AuditReadPersonalData = AuditPermissions.ReadPersonalData;
    public const string PartyCreate = "PARTY.CREATE";
    public const string PartyUpdate = "PARTY.UPDATE";
    public const string PartyBlock = "PARTY.BLOCK";
    public const string PartyUnblock = "PARTY.UNBLOCK";
    public const string PartyDeactivate = "PARTY.DEACTIVATE";
    public const string PartyReactivate = "PARTY.REACTIVATE";
    public const string PartyAnonymise = "PARTY.ANONYMISE";
    public const string PartyRead = "PARTY.READ";
    public const string PartyOverrideDuplicate = PartyPermissions.OverrideDuplicate;
    public const string AddressCreate = "ADDRESS.CREATE";
    public const string AddressUpdate = "ADDRESS.UPDATE";
    public const string AddressAnonymise = "ADDRESS.ANONYMISE";
    public const string AddressRead = "ADDRESS.READ";
    public const string ContactCreate = "CONTACT.CREATE";
    public const string ContactUpdate = "CONTACT.UPDATE";
    public const string ContactDeactivate = "CONTACT.DEACTIVATE";
    public const string ContactReactivate = "CONTACT.REACTIVATE";
    public const string ContactAnonymise = "CONTACT.ANONYMISE";
    public const string ContactRead = "CONTACT.READ";
    public const string PartyRoleCreate = "PARTY_ROLE.CREATE";
    public const string PartyRoleUpdate = "PARTY_ROLE.UPDATE";
    public const string PartyRoleBlock = "PARTY_ROLE.BLOCK";
    public const string PartyRoleUnblock = "PARTY_ROLE.UNBLOCK";
    public const string PartyRoleDeactivate = "PARTY_ROLE.DEACTIVATE";
    public const string PartyRoleReactivate = "PARTY_ROLE.REACTIVATE";
    public const string PartyRoleRead = "PARTY_ROLE.READ";
    public const string AttachmentCreate = "ATTACHMENT.CREATE";
    public const string AttachmentRead = "ATTACHMENT.READ";
    public const string AttachmentContentRead = "ATTACHMENT_CONTENT.READ";

    // Milestone 2 step 13 (D-78, P13-5 to P13-12): the user, role, role assignment, conflict pair and master data domain commands with their reads, and the audit trail query.
    public const string UserCreate = "USER.CREATE";
    public const string UserUpdate = "USER.UPDATE";
    public const string UserDisable = "USER.DISABLE";
    public const string UserEnable = "USER.ENABLE";
    public const string UserAnonymise = "USER.ANONYMISE";
    public const string UserRead = "USER.READ";
    public const string RoleCreate = "ROLE.CREATE";
    public const string RoleUpdate = "ROLE.UPDATE";
    public const string RoleSetPermissions = "ROLE.SET_PERMISSIONS";
    public const string RoleRead = "ROLE.READ";
    public const string RoleAssignmentAssign = "ROLE_ASSIGNMENT.ASSIGN";
    public const string RoleAssignmentEnd = "ROLE_ASSIGNMENT.END";
    public const string RoleAssignmentRead = "ROLE_ASSIGNMENT.READ";
    public const string SodConflictCreate = "SOD_CONFLICT.CREATE";
    public const string SodConflictRead = "SOD_CONFLICT.READ";
    public const string MasterDataDomainSetOwner = "MASTER_DATA_DOMAIN.SET_OWNER";
    public const string MasterDataDomainRead = "MASTER_DATA_DOMAIN.READ";
    public const string AuditRead = "AUDIT.READ";
    public const string InvariantRunRead = "INVARIANT_RUN.READ";

    // The specification's v1 conflict pairs name these commands of later steps and phases; they are pairs, not permissions, until their commands exist.
    public const string CustomerSetCreditLimit = "CUSTOMER.SET_CREDIT_LIMIT";
    public const string SalesOrderApproveCredit = "SALES_ORDER.APPROVE_CREDIT";

    // Milestone 2 step 6 (P6-12): FISCAL_PERIOD.REOPEN; its pair with MANUAL_JOURNAL.POST takes effect with milestone 2 step 11 (P11-2).
    public const string FiscalPeriodReopen = "FISCAL_PERIOD.REOPEN";

    public static PermissionCatalogDefinition Definition { get; } = new(
        [
            new(CompanyRead, PermissionRiskLevel.Normal),
            new(ItemCreate, PermissionRiskLevel.Normal),
            new(ItemRead, PermissionRiskLevel.Normal),
            new(InventoryAdjustmentCreate, PermissionRiskLevel.Normal),
            new(InventoryAdjustmentUpdate, PermissionRiskLevel.Normal),
            // Step 4 brief: INVENTORY_ADJUSTMENT.POST is Sensitive, the rest Normal.
            new(InventoryAdjustmentPost, PermissionRiskLevel.Sensitive),
            // Step 9 brief (milestone 2; D-74, P9-9): Sensitive, company scope; no conflict pair of its own, since a reversal chooses no account.
            new(InventoryAdjustmentReverse, PermissionRiskLevel.Sensitive),
            new(InventoryAdjustmentDiscard, PermissionRiskLevel.Normal),
            new(InventoryAdjustmentRead, PermissionRiskLevel.Normal),
            // Step 10 brief (milestone 2; D-75, P10-2): company scope, all Normal and in no conflict pair, since a status change moves no value and chooses no account.
            new(StockStatusChangeCreate, PermissionRiskLevel.Normal),
            new(StockStatusChangeUpdate, PermissionRiskLevel.Normal),
            new(StockStatusChangeDiscard, PermissionRiskLevel.Normal),
            new(StockStatusChangePost, PermissionRiskLevel.Normal),
            new(StockStatusChangeReverse, PermissionRiskLevel.Normal),
            new(StockStatusChangeRead, PermissionRiskLevel.Normal),
            // Step 11 brief (milestone 2; D-75, P11-2): company scope; POST and REVERSE are Sensitive, the rest Normal. POST is in five
            // conflict pairs below; REVERSE is in none (D-74), since a reversal chooses no account.
            new(ManualJournalCreate, PermissionRiskLevel.Normal),
            new(ManualJournalUpdate, PermissionRiskLevel.Normal),
            new(ManualJournalDiscard, PermissionRiskLevel.Normal),
            new(ManualJournalPost, PermissionRiskLevel.Sensitive),
            new(ManualJournalReverse, PermissionRiskLevel.Sensitive),
            new(ManualJournalRead, PermissionRiskLevel.Normal),
            // Step 2 brief (milestone 2): SETTING.SET and SETTING.CLEAR are Sensitive; an installation value is changed by a holder
            // with a company-wide assignment in any company (RR-52), so access reviews treat them as installation-wide.
            new(SettingSet, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(SettingClear, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(SettingRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Step 3 brief (milestone 2): COMPANY.CREATE, COMPANY.UPDATE and the chart header commands are Sensitive; COMPANY.CREATE
            // and the chart commands act installation-wide (RR-52), as access reviews treat SETTING.SET. The site and warehouse
            // commands and the four read permissions are Normal.
            new(CompanyCreate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(CompanyUpdate, PermissionRiskLevel.Sensitive),
            new(ChartOfAccountsCreate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(ChartOfAccountsUpdate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(ChartOfAccountsRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(SiteCreate, PermissionRiskLevel.Normal),
            new(SiteUpdate, PermissionRiskLevel.Normal),
            new(SiteRead, PermissionRiskLevel.Normal),
            new(WarehouseCreate, PermissionRiskLevel.Normal),
            new(WarehouseUpdate, PermissionRiskLevel.Normal),
            new(WarehouseRead, PermissionRiskLevel.Normal),
            // Step 4 brief (milestone 2; D-69): the six account commands are installation-scope and Sensitive, ACCOUNT.READ is Normal.
            new(AccountCreate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AccountUpdate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AccountBlock, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AccountUnblock, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AccountDeactivate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AccountReactivate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AccountRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Step 5 brief (milestone 2; P5-7, P5-8): the item posting group commands and their read are installation-scope and
            // Normal; the posting profile rule commands are company-scope and Sensitive, POSTING_PROFILE_RULE.READ Normal.
            new(ItemPostingGroupCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ItemPostingGroupUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ItemPostingGroupRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PostingProfileRuleCreate, PermissionRiskLevel.Sensitive),
            new(PostingProfileRuleUpdate, PermissionRiskLevel.Sensitive),
            new(PostingProfileRuleEnd, PermissionRiskLevel.Sensitive),
            new(PostingProfileRuleRead, PermissionRiskLevel.Normal),
            // Milestone 2 step 7a (P7-10): the lifecycle commands are company-scope and Normal, except COMPANY.DEACTIVATE and
            // COMPANY.REACTIVATE (Sensitive); no new conflict pair.
            new(WarehouseBlock, PermissionRiskLevel.Normal),
            new(WarehouseUnblock, PermissionRiskLevel.Normal),
            new(WarehouseDeactivate, PermissionRiskLevel.Normal),
            new(WarehouseReactivate, PermissionRiskLevel.Normal),
            new(CompanyDeactivate, PermissionRiskLevel.Sensitive),
            new(CompanyReactivate, PermissionRiskLevel.Sensitive),
            new(ItemCompanyBlock, PermissionRiskLevel.Normal),
            new(ItemCompanyUnblock, PermissionRiskLevel.Normal),
            new(ItemCompanyDeactivate, PermissionRiskLevel.Normal),
            new(ItemCompanyReactivate, PermissionRiskLevel.Normal),
            new(ItemCompanyRead, PermissionRiskLevel.Normal),
            // Milestone 2 step 7b (P7-3, P7-4, P7-10): ITEM.UPDATE is installation-scope and Normal (D-43); ITEM_COMPANY.CREATE and UPDATE
            // are company-scope and Normal; no new conflict pair.
            new(ItemUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ItemCompanyCreate, PermissionRiskLevel.Normal),
            new(ItemCompanyUpdate, PermissionRiskLevel.Normal),
            // Step 6 brief (milestone 2; P6-6, P6-8, Build item 8): the fiscal year, period and company number series commands and
            // FISCAL_PERIOD.POST_SOFT_CLOSED are company-scope and Sensitive; the installation number series update is installation-scope
            // and Sensitive; the reads are Normal.
            new(FiscalYearCreate, PermissionRiskLevel.Sensitive),
            new(FiscalYearRead, PermissionRiskLevel.Normal),
            new(FiscalPeriodSoftClose, PermissionRiskLevel.Sensitive),
            new(FiscalPeriodReopen, PermissionRiskLevel.Sensitive),
            new(FiscalPeriodClose, PermissionRiskLevel.Sensitive),
            new(FiscalPeriodPostSoftClosed, PermissionRiskLevel.Sensitive),
            new(NumberSeriesCreate, PermissionRiskLevel.Sensitive),
            new(NumberSeriesUpdate, PermissionRiskLevel.Sensitive),
            new(NumberSeriesRead, PermissionRiskLevel.Normal),
            new(InstallationNumberSeriesUpdate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(InstallationNumberSeriesRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Step 8a brief (milestone 2; D-73, P8-14): AUDIT.READ_PERSONAL_DATA is Sensitive and installation-scope, checked by the
            // personal data resolver for the audit trail query of step 13; since release 13-3 in two conflict pairs below.
            new(AuditReadPersonalData, PermissionRiskLevel.Sensitive, InstallationScope: true),
            // Step 8b brief (milestone 2; P8-12, P8-14): PARTY is installation scope; CREATE, UPDATE, BLOCK, UNBLOCK, DEACTIVATE,
            // REACTIVATE and READ are Normal, ANONYMISE is Sensitive; PARTY.OVERRIDE_DUPLICATE is Sensitive and handler-checked by
            // PARTY.CREATE and PARTY.UPDATE (and, from step 8c, by the company commands); no new conflict pair.
            new(PartyCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyBlock, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyUnblock, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyDeactivate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyReactivate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyAnonymise, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(PartyRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PartyOverrideDuplicate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            // Step 12 brief (milestone 2; D-76, P12-2): a lot belongs to its installation-wide item, so its commands and the one read
            // permission of LOT.READ and the list (D-47) are installation-scope, all Normal; no new conflict pair.
            new(LotCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(LotUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(LotBlock, PermissionRiskLevel.Normal, InstallationScope: true),
            new(LotRelease, PermissionRiskLevel.Normal, InstallationScope: true),
            new(LotRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Milestone 3 step 2 (D-86, P32-7): payment terms and exchange rates belong to the installation, all Normal; no conflict pair.
            new(PaymentTermsCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PaymentTermsUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(PaymentTermsRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ExchangeRateCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ExchangeRateUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ExchangeRateRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Milestone 3 step 2, release 2-2 (D-86, P32-16): item units belong to the installation, as the item (D-43); all Normal, no conflict pair.
            new(ItemUnitCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ItemUnitUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ItemUnitRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Milestone 3 step 3 (D-88): addresses and contacts belong to the installation, as the party. The two ANONYMISE are Sensitive and
            // in no owner role; no conflict pair, as PARTY.ANONYMISE and USER.ANONYMISE have none.
            new(AddressCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(AddressUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(AddressAnonymise, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(AddressRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ContactCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ContactUpdate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ContactDeactivate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ContactReactivate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(ContactAnonymise, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(ContactRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // A party role is company-scope, as ITEM_COMPANY; all Normal, no conflict pair.
            new(PartyRoleCreate, PermissionRiskLevel.Normal),
            new(PartyRoleUpdate, PermissionRiskLevel.Normal),
            new(PartyRoleBlock, PermissionRiskLevel.Normal),
            new(PartyRoleUnblock, PermissionRiskLevel.Normal),
            new(PartyRoleDeactivate, PermissionRiskLevel.Normal),
            new(PartyRoleReactivate, PermissionRiskLevel.Normal),
            new(PartyRoleRead, PermissionRiskLevel.Normal),
            // Milestone 3 step 4 (D-89): ATTACHMENT.CREATE, the metadata reads and the read of the file, a resource type of its own (D-47). All Normal
            // and installation-scope while only a lot owns attachments; no conflict pair.
            new(AttachmentCreate, PermissionRiskLevel.Normal, InstallationScope: true),
            new(AttachmentRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(AttachmentContentRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Step 13 brief (milestone 2; D-78, P13-5 to P13-7): every command on users, roles and role assignments is Sensitive and
            // every read Normal, all installation-scope; ROLE.SET_PERMISSIONS and ROLE_ASSIGNMENT.ASSIGN are each in one conflict pair below (release 13-3).
            new(UserCreate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(UserUpdate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(UserDisable, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(UserEnable, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(UserAnonymise, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(UserRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(RoleCreate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(RoleUpdate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(RoleSetPermissions, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(RoleRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(RoleAssignmentAssign, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(RoleAssignmentEnd, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(RoleAssignmentRead, PermissionRiskLevel.Normal, InstallationScope: true),
            // Release 13-2 (P13-9, P13-11, P13-12): the commands and AUDIT.READ are Sensitive, the two other reads Normal, all installation-scope.
            new(SodConflictCreate, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(SodConflictRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(MasterDataDomainSetOwner, PermissionRiskLevel.Sensitive, InstallationScope: true),
            new(MasterDataDomainRead, PermissionRiskLevel.Normal, InstallationScope: true),
            new(AuditRead, PermissionRiskLevel.Sensitive, InstallationScope: true),
            // Milestone 2 step 14 (P14-8, D-80): the latest invariant check run, installation-wide or for one company; Normal, as every other read but AUDIT.READ.
            new(InvariantRunRead, PermissionRiskLevel.Normal, InstallationScope: true),
        ],
        [
            // The specification's example conflict pairs for v1 (R-SEC-02), each stored with its codes in order.
            Pair(CustomerSetCreditLimit, SalesOrderApproveCredit),
            // D-69: ACCOUNT.MAINTAIN with MANUAL_JOURNAL.POST is replaced by these four; a migration deletes its row (it was never a permission).
            Pair(AccountCreate, ManualJournalPost),
            Pair(AccountUpdate, ManualJournalPost),
            Pair(AccountUnblock, ManualJournalPost),
            Pair(AccountReactivate, ManualJournalPost),
            Pair(FiscalPeriodReopen, ManualJournalPost),
            // Step 5 brief, P5-12 (D-71): whoever decides where adjustments post does not post them; END redirects too (D-49).
            // Each later posting command that resolves rules gets the same three pairs.
            Pair(PostingProfileRuleCreate, InventoryAdjustmentPost),
            Pair(PostingProfileRuleUpdate, InventoryAdjustmentPost),
            Pair(PostingProfileRuleEnd, InventoryAdjustmentPost),
            // Release 13-3 (D-78 as amended 2026-12-26; RR-158): nobody can hold the right to read personal data while they give out roles. An access
            // administrator can still schedule it for themself for a period without their administrator role, which the audit trail shows.
            // All three permissions are installation-scope, so both pairs are checked over all of a user's assignments (D-70).
            Pair(AuditReadPersonalData, RoleAssignmentAssign),
            Pair(AuditReadPersonalData, RoleSetPermissions),
        ],
        [AccessRoles.AccessAdministrator]);

    /// <summary>
    /// The operator commands (D-78; Specification, Operator commands), apart from the permissions: they are never seeded, no role can
    /// hold them (ROLE.SET_PERMISSIONS refuses their codes) and only the operator tool dispatches them.
    /// </summary>
    public static IReadOnlyList<string> OperatorCommands { get; } = ["INSTALLATION.BOOTSTRAP", "INSTALLATION.SUSPEND", "INSTALLATION.RESUME", "ROLE_ASSIGNMENT.RECOVER"];

    /// <summary>
    /// Permissions seeded ahead of their commands, with the milestone step that builds the command; later steps add their
    /// permissions here first. Empty since milestone 2 step 13 built the audit trail query (D-73, P13-12).
    /// </summary>
    public static IReadOnlyDictionary<string, string> AwaitingCommands { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Permissions a command or a query checks inside its handler, not commands of their own (Specification, Security entities, as amended in
    /// milestone 2 step 6; P6-8), each with the commands whose handlers check it. The catalogue test accepts them without a command.
    /// FISCAL_PERIOD.POST_SOFT_CLOSED lets a posting dated in a SoftClosed period post (R-LED-04), the reversal of milestone 2 step 9 included (P9-9). Since milestone 2 step 8b a
    /// permission may be checked by several commands (P8-14): PARTY.OVERRIDE_DUPLICATE lets PARTY.CREATE and PARTY.UPDATE and, since
    /// step 8c, COMPANY.CREATE and COMPANY.UPDATE and, since milestone 3 step 3, ADDRESS.CREATE and ADDRESS.UPDATE pass the R-MD-01 duplicate check on a match. A handler-checked permission may be
    /// installation scope while a command that checks it is company scope (COMPANY.UPDATE); it is then checked at installation scope
    /// (P8-14, amending P6-8). AUDIT.READ_PERSONAL_DATA is checked by the resolver the audit trail query calls (D-73, P13-12).
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> HandlerChecked { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        [FiscalPeriodPostSoftClosed] = [InventoryAdjustmentPost, InventoryAdjustmentReverse, StockStatusChangePost, StockStatusChangeReverse, ManualJournalPost, ManualJournalReverse],
        [PartyOverrideDuplicate] = [PartyCreate, PartyUpdate, CompanyCreate, CompanyUpdate, AddressCreate, AddressUpdate],
        [AuditReadPersonalData] = [AuditRead],
    };

    /// <summary>A pair with its codes in ordinal order, so (a, b) and (b, a) are the same row.</summary>
    public static SodConflictDefinition Pair(string first, string second)
    {
        PermissionCodes.Validated(first);
        PermissionCodes.Validated(second);
        if (string.Equals(first, second, StringComparison.Ordinal))
        {
            throw new ArgumentException("A conflict pair names two different permissions.", nameof(second));
        }

        return string.CompareOrdinal(first, second) < 0 ? new SodConflictDefinition(first, second) : new SodConflictDefinition(second, first);
    }

    public static bool Contains(string permissionCode) =>
        Definition.Permissions.Any(permission => string.Equals(permission.Code, permissionCode, StringComparison.Ordinal));
}
