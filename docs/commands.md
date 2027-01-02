# Command catalogue

Generated from the catalogue attributes on each command (RR-07; milestone 2 step 4). Do not edit by hand: change the
attributes beside `[Command]` and regenerate with
`THEMIS_COMMANDS_RECORD=1 dotnet test --project tests/Themis.Architecture.Tests --filter-class Themis.Architecture.Tests.CommandCatalogueTests`.
The error codes are the command's own; every command also answers 401, 403, 409 for a concurrent duplicate,
422 `idempotency_key_reused` and, with If-Match, 428 from the pipeline (Build Brief, API conventions).

## Database roles

The database roles the commands and queries of an assembly may switch to (R-DB-01, RR-33). A request that asks for another
ends in 500 and is rolled back. A command that may use fewer has a row `Database roles` of its own.

| Assembly | Roles |
|---|---|
| `Themis.Kernel.Contracts` | `themis_kernel` |
| `Themis.Modules.Purchasing.Contracts` | `themis_kernel`, `themis_purchasing` |

## Permissions that are not commands

A role is a list of permission codes: those of the commands below, except the operator commands, and these. A `TYPE.READ`
permission covers every read of its type; each other one is checked by the commands or the read beside it.

| Permission | Scope | Risk | Checked by |
|---|---|---|---|
| `ACCOUNT.READ` | installation | Normal | its reads |
| `ADDRESS.READ` | installation | Normal | its reads |
| `ATTACHMENT.READ` | installation | Normal | its reads |
| `ATTACHMENT_CONTENT.READ` | installation | Normal | its reads |
| `AUDIT.READ` | installation | Sensitive | its reads |
| `AUDIT.READ_PERSONAL_DATA` | installation | Sensitive | `AUDIT.READ` |
| `CHART_OF_ACCOUNTS.READ` | installation | Normal | its reads |
| `COMPANY.READ` | company | Normal | its reads |
| `CONTACT.READ` | installation | Normal | its reads |
| `EXCHANGE_RATE.READ` | installation | Normal | its reads |
| `FISCAL_PERIOD.POST_SOFT_CLOSED` | company | Sensitive | `INVENTORY_ADJUSTMENT.POST`, `INVENTORY_ADJUSTMENT.REVERSE`, `STOCK_STATUS_CHANGE.POST`, `STOCK_STATUS_CHANGE.REVERSE`, `MANUAL_JOURNAL.POST`, `MANUAL_JOURNAL.REVERSE` |
| `FISCAL_YEAR.READ` | company | Normal | its reads |
| `INSTALLATION_NUMBER_SERIES.READ` | installation | Normal | its reads |
| `INVARIANT_RUN.READ` | installation | Normal | its reads |
| `INVENTORY_ADJUSTMENT.READ` | company | Normal | its reads |
| `ITEM.READ` | company | Normal | its reads |
| `ITEM_COMPANY.READ` | company | Normal | its reads |
| `ITEM_POSTING_GROUP.READ` | installation | Normal | its reads |
| `ITEM_UNIT.READ` | installation | Normal | its reads |
| `LOT.READ` | installation | Normal | its reads |
| `MANUAL_JOURNAL.READ` | company | Normal | its reads |
| `MASTER_DATA_DOMAIN.READ` | installation | Normal | its reads |
| `NUMBER_SERIES.READ` | company | Normal | its reads |
| `PARTY.OVERRIDE_DUPLICATE` | installation | Sensitive | `PARTY.CREATE`, `PARTY.UPDATE`, `COMPANY.CREATE`, `COMPANY.UPDATE`, `ADDRESS.CREATE`, `ADDRESS.UPDATE` |
| `PARTY.READ` | installation | Normal | its reads |
| `PARTY_ROLE.READ` | company | Normal | its reads |
| `PAYMENT_TERMS.READ` | installation | Normal | its reads |
| `POSTING_PROFILE_RULE.READ` | company | Normal | its reads |
| `PURCHASE_ORDER.READ` | company | Normal | its reads |
| `ROLE.READ` | installation | Normal | its reads |
| `ROLE_ASSIGNMENT.READ` | installation | Normal | its reads |
| `SETTING.READ` | installation | Normal | its reads |
| `SITE.READ` | company | Normal | its reads |
| `SOD_CONFLICT.READ` | installation | Normal | its reads |
| `STOCK_STATUS_CHANGE.READ` | company | Normal | its reads |
| `USER.READ` | installation | Normal | its reads |
| `WAREHOUSE.READ` | company | Normal | its reads |

## ACCOUNT.BLOCK

| Field | Value |
|---|---|
| Command type | `BlockAccount` |
| Permission | `ACCOUNT.BLOCK` |
| If-Match | required |
| Rules | D-56, D-69, R-API-02, R-DOC-01, R-PP-05 |
| Audits | Account |
| Events | `ACCOUNT_BLOCKED` |
| Errors | `reason_required`, `reason_too_long`, `account_not_found`, `version_stale`, `transition_not_allowed`, `account_used_by_posting_rule` |

## ACCOUNT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateAccount` |
| Permission | `ACCOUNT.CREATE` |
| If-Match | no |
| Rules | D-69, R-MD-05, RR-45 |
| Audits | Account |
| Events | `ACCOUNT_CREATED` |
| Errors | `is_control_required`, `chart_required`, `account_number_required`, `name_required`, `name_too_long`, `account_type_required`, `chart_of_accounts_unknown`, `account_number_duplicate` |

## ACCOUNT.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivateAccount` |
| Permission | `ACCOUNT.DEACTIVATE` |
| If-Match | required |
| Rules | D-56, D-69, D-75, R-API-02, R-DOC-01, R-PP-05 |
| Audits | Account |
| Events | `ACCOUNT_DEACTIVATED` |
| Errors | `account_not_found`, `version_stale`, `transition_not_allowed`, `account_used_by_posting_rule`, `account_balance_not_zero`, `open_documents` |

## ACCOUNT.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivateAccount` |
| Permission | `ACCOUNT.REACTIVATE` |
| If-Match | required |
| Rules | D-69, R-API-02, R-DOC-01 |
| Audits | Account |
| Events | `ACCOUNT_REACTIVATED` |
| Errors | `account_not_found`, `version_stale`, `transition_not_allowed` |

## ACCOUNT.UNBLOCK

| Field | Value |
|---|---|
| Command type | `UnblockAccount` |
| Permission | `ACCOUNT.UNBLOCK` |
| If-Match | required |
| Rules | D-69, R-API-02, R-DOC-01 |
| Audits | Account |
| Events | `ACCOUNT_UNBLOCKED` |
| Errors | `account_not_found`, `version_stale`, `transition_not_allowed` |

## ACCOUNT.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateAccount` |
| Permission | `ACCOUNT.UPDATE` |
| If-Match | required |
| Rules | D-69, R-API-02, R-DOC-01, R-MD-06, R-PP-04 |
| Audits | Account |
| Events | `ACCOUNT_UPDATED` |
| Errors | `name_required`, `name_too_long`, `account_type_required`, `is_control_required`, `account_not_found`, `version_stale`, `transition_not_allowed`, `account_number_fixed`, `account_chart_fixed`, `account_type_fixed`, `account_control_fixed` |

## ADDRESS.ANONYMISE

| Field | Value |
|---|---|
| Command type | `AnonymiseAddress` |
| Permission | `ADDRESS.ANONYMISE` |
| If-Match | required |
| Rules | D-66, D-88, R-API-02, R-DOC-01, R-MD-03, R-LED-08 |
| Audits | Address |
| Events | `ADDRESS_ANONYMISED` |
| Errors | `address_not_found`, `version_stale`, `address_anonymised`, `address_not_ended`, `address_in_use` |

## ADDRESS.CREATE

| Field | Value |
|---|---|
| Command type | `CreateAddress` |
| Permission | `ADDRESS.CREATE` |
| If-Match | no |
| Rules | D-66, D-88, R-MD-01, R-MD-02, R-DOC-01, R-SEC-01, R-LED-08, R-TIME-01 |
| Audits | Address |
| Events | `ADDRESS_CREATED` |
| Errors | `party_required`, `purposes_required`, `line1_required`, `line1_too_long`, `line2_too_long`, `attention_too_long`, `postal_code_required`, `postal_code_too_long`, `city_required`, `city_too_long`, `region_too_long`, `country_code_required`, `valid_from_required`, `date_out_of_range`, `valid_to_not_after_valid_from`, `reason_required`, `reason_too_long`, `override_reason_without_override`, `party_unknown`, `party_inactive`, `party_anonymised`, `legal_address_overlap`, `duplicate_party`, `override_not_permitted` |

## ADDRESS.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateAddress` |
| Permission | `ADDRESS.UPDATE` |
| If-Match | required |
| Rules | D-66, D-88, R-API-02, R-MD-01, R-MD-02, R-DOC-01, R-SEC-01, R-LED-08, R-TIME-01 |
| Audits | Address |
| Events | `ADDRESS_UPDATED` |
| Errors | `address_party_fixed`, `purposes_required`, `line1_required`, `line1_too_long`, `line2_too_long`, `attention_too_long`, `postal_code_required`, `postal_code_too_long`, `city_required`, `city_too_long`, `region_too_long`, `country_code_required`, `valid_from_required`, `date_out_of_range`, `valid_to_not_after_valid_from`, `reason_required`, `reason_too_long`, `override_reason_without_override`, `address_not_found`, `version_stale`, `address_anonymised`, `party_inactive`, `party_anonymised`, `legal_address_overlap`, `duplicate_party`, `override_not_permitted` |

## ATTACHMENT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateAttachment` |
| Permission | `ATTACHMENT.CREATE` |
| If-Match | no |
| Rules | R-ATT-01, D-89, D-66 |
| Audits | Attachment |
| Events | `ATTACHMENT_CREATED` |
| Errors | `owner_type_required`, `owner_type_not_supported`, `file_name_required`, `file_name_too_long`, `file_name_invalid`, `media_type_required`, `media_type_not_supported`, `classification_required`, `classification_not_supported`, `content_required`, `content_invalid`, `content_media_type_mismatch`, `sha256_invalid`, `sha256_mismatch`, `content_too_large` |

## CHART_OF_ACCOUNTS.CREATE

| Field | Value |
|---|---|
| Command type | `CreateChartOfAccounts` |
| Permission | `CHART_OF_ACCOUNTS.CREATE` |
| If-Match | no |
| Rules | R-MD-05, RR-45, RR-52 |
| Audits | ChartOfAccounts |
| Events | `CHART_OF_ACCOUNTS_CREATED` |
| Errors | `code_required`, `name_required`, `name_too_long`, `template_too_long`, `chart_of_accounts_code_duplicate` |

## CHART_OF_ACCOUNTS.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateChartOfAccounts` |
| Permission | `CHART_OF_ACCOUNTS.UPDATE` |
| If-Match | required |
| Rules | R-API-02, R-MD-06 |
| Audits | ChartOfAccounts |
| Events | `CHART_OF_ACCOUNTS_UPDATED` |
| Errors | `name_required`, `name_too_long`, `template_too_long`, `chart_of_accounts_not_found`, `version_stale`, `chart_of_accounts_code_fixed` |

## COMPANY.CREATE

| Field | Value |
|---|---|
| Command type | `CreateCompany` |
| Permission | `COMPANY.CREATE` |
| If-Match | no |
| Rules | D-64, D-65, D-73, R-MD-01, R-MD-05, R-DOC-01, R-DOC-08, R-SEC-01, R-LED-08, RR-45 |
| Audits | Party, Company |
| Events | `PARTY_CREATED`, `PARTY_UPDATED`, `COMPANY_CREATED` |
| Errors | `number_already_issued`, `fiscal_year_start_month_required`, `code_required`, `legal_name_required`, `legal_name_too_long`, `organisation_number_required`, `organisation_number_too_long`, `organisation_number_invalid`, `vat_number_too_long`, `time_zone_required`, `time_zone_invalid`, `country_code_required`, `base_currency_required`, `fiscal_year_start_month_out_of_range`, `chart_of_accounts_required`, `tax_rounding_level_required`, `reason_required`, `reason_too_long`, `override_reason_without_override`, `party_version_required`, `party_version_without_party`, `base_currency_unknown`, `chart_of_accounts_unknown`, `party_not_found`, `version_stale`, `party_not_linkable`, `company_code_duplicate`, `organisation_number_duplicate`, `party_already_company_party`, `duplicate_party`, `override_not_permitted`, `number_series_missing` |

## COMPANY.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivateCompany` |
| Permission | `COMPANY.DEACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-MD-03, R-SEC-01 |
| Audits | Company |
| Events | `COMPANY_DEACTIVATED` |
| Errors | `company_not_found`, `version_stale`, `transition_not_allowed`, `stock_on_hand`, `open_documents` |

## COMPANY.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivateCompany` |
| Permission | `COMPANY.REACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-SEC-01 |
| Audits | Company |
| Events | `COMPANY_REACTIVATED` |
| Errors | `company_not_found`, `version_stale`, `transition_not_allowed` |

## COMPANY.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateCompany` |
| Permission | `COMPANY.UPDATE` |
| If-Match | required |
| Rules | D-64, D-65, D-70, D-73, D-78, R-API-02, R-MD-01, R-MD-05, R-MD-06, RR-130, R-DOC-01, R-SEC-01, R-SEC-02, R-LED-08 |
| Audits | Company, Party |
| Events | `COMPANY_UPDATED`, `PARTY_UPDATED` |
| Errors | `fiscal_year_start_month_required`, `legal_name_required`, `legal_name_too_long`, `organisation_number_required`, `organisation_number_too_long`, `organisation_number_invalid`, `vat_number_too_long`, `time_zone_required`, `time_zone_invalid`, `country_code_required`, `base_currency_required`, `fiscal_year_start_month_out_of_range`, `chart_of_accounts_required`, `tax_rounding_level_required`, `rounding_mode_required`, `company_not_found`, `version_stale`, `base_currency_unknown`, `chart_of_accounts_unknown`, `organisation_number_duplicate`, `company_code_fixed`, `company_base_currency_fixed`, `company_time_zone_fixed`, `company_country_code_fixed`, `company_organisation_number_fixed`, `company_rounding_mode_fixed`, `company_chart_of_accounts_fixed`, `company_fiscal_year_start_month_fixed`, `transition_not_allowed`, `reason_required`, `reason_too_long`, `override_reason_without_override`, `duplicate_party`, `override_not_permitted`, `segregation_of_duties_conflict` |

## CONTACT.ANONYMISE

| Field | Value |
|---|---|
| Command type | `AnonymiseContact` |
| Permission | `CONTACT.ANONYMISE` |
| If-Match | required |
| Rules | D-66, D-88, R-API-02, R-DOC-01, R-MD-03, R-LED-08 |
| Audits | Contact |
| Events | `CONTACT_ANONYMISED` |
| Errors | `contact_not_found`, `version_stale`, `contact_anonymised`, `transition_not_allowed` |

## CONTACT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateContact` |
| Permission | `CONTACT.CREATE` |
| If-Match | no |
| Rules | D-66, D-88, R-DOC-01, R-LED-08 |
| Audits | Contact |
| Events | `CONTACT_CREATED` |
| Errors | `party_required`, `name_required`, `name_too_long`, `email_too_long`, `email_invalid`, `phone_too_long`, `job_title_too_long`, `party_unknown`, `party_inactive`, `party_anonymised` |

## CONTACT.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivateContact` |
| Permission | `CONTACT.DEACTIVATE` |
| If-Match | required |
| Rules | D-88, R-API-02, R-DOC-01, R-MD-03, R-LED-08 |
| Audits | Contact |
| Events | `CONTACT_DEACTIVATED` |
| Errors | `contact_not_found`, `version_stale`, `contact_anonymised`, `transition_not_allowed` |

## CONTACT.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivateContact` |
| Permission | `CONTACT.REACTIVATE` |
| If-Match | required |
| Rules | D-88, R-API-02, R-DOC-01, R-MD-03, R-LED-08 |
| Audits | Contact |
| Events | `CONTACT_REACTIVATED` |
| Errors | `contact_not_found`, `version_stale`, `contact_anonymised`, `transition_not_allowed` |

## CONTACT.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateContact` |
| Permission | `CONTACT.UPDATE` |
| If-Match | required |
| Rules | D-66, D-88, R-API-02, R-DOC-01, R-LED-08 |
| Audits | Contact |
| Events | `CONTACT_UPDATED` |
| Errors | `contact_party_fixed`, `name_required`, `name_too_long`, `email_too_long`, `email_invalid`, `phone_too_long`, `job_title_too_long`, `contact_not_found`, `version_stale`, `contact_anonymised`, `transition_not_allowed`, `party_inactive`, `party_anonymised` |

## EXCHANGE_RATE.CREATE

| Field | Value |
|---|---|
| Command type | `CreateExchangeRate` |
| Permission | `EXCHANGE_RATE.CREATE` |
| If-Match | no |
| Rules | D-86, R-MD-05, RR-45, R-MON-01 |
| Audits | ExchangeRate |
| Events | `EXCHANGE_RATE_CREATED` |
| Errors | `from_currency_required`, `to_currency_required`, `currencies_equal`, `rate_date_required`, `date_out_of_range`, `rate_required`, `rate_not_positive`, `value_out_of_range`, `rate_type_required`, `source_too_long`, `from_currency_unknown`, `to_currency_unknown`, `exchange_rate_duplicate` |

## EXCHANGE_RATE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateExchangeRate` |
| Permission | `EXCHANGE_RATE.UPDATE` |
| If-Match | required |
| Rules | D-86, R-API-02, R-MON-01 |
| Audits | ExchangeRate |
| Events | `EXCHANGE_RATE_UPDATED` |
| Errors | `exchange_rate_key_fixed`, `rate_required`, `rate_not_positive`, `value_out_of_range`, `source_too_long`, `exchange_rate_not_found`, `version_stale` |

## FISCAL_PERIOD.CLOSE

| Field | Value |
|---|---|
| Command type | `CloseFiscalPeriod` |
| Permission | `FISCAL_PERIOD.CLOSE` |
| If-Match | required |
| Rules | R-DOC-01, R-PER-01, R-API-02, R-LED-08, I-06, I-07 |
| Audits | FiscalPeriod |
| Events | `FISCAL_PERIOD_CLOSED` |
| Errors | `fiscal_period_not_found`, `version_stale`, `transition_not_allowed`, `fiscal_period_earlier_not_closed`, `reconciliation_failed`, `invariant_check_failed`, `invariant_check_stale` |

## FISCAL_PERIOD.REOPEN

| Field | Value |
|---|---|
| Command type | `ReopenFiscalPeriod` |
| Permission | `FISCAL_PERIOD.REOPEN` |
| If-Match | required |
| Rules | R-DOC-01, R-API-02, R-PER-01, R-LED-08, R-SEC-02 |
| Audits | FiscalPeriod |
| Events | `FISCAL_PERIOD_REOPENED` |
| Errors | `reason_required`, `reason_too_long`, `fiscal_period_not_found`, `version_stale`, `transition_not_allowed` |

## FISCAL_PERIOD.SOFT_CLOSE

| Field | Value |
|---|---|
| Command type | `SoftCloseFiscalPeriod` |
| Permission | `FISCAL_PERIOD.SOFT_CLOSE` |
| If-Match | required |
| Rules | R-DOC-01, R-PP-05, R-API-02, R-LED-04, R-LED-08, D-71 |
| Audits | FiscalPeriod |
| Events | `FISCAL_PERIOD_SOFT_CLOSED` |
| Errors | `fiscal_period_not_found`, `version_stale`, `transition_not_allowed`, `posting_profile_incomplete` |

## FISCAL_YEAR.CREATE

| Field | Value |
|---|---|
| Command type | `CreateFiscalYear` |
| Permission | `FISCAL_YEAR.CREATE` |
| If-Match | no |
| Rules | R-DOC-01, R-DOC-08, R-MD-05, R-MD-06, R-PP-05, R-LED-08, D-52, D-71 |
| Audits | FiscalYear, FiscalPeriod, NumberSeries |
| Events | `FISCAL_YEAR_CREATED`, `FISCAL_PERIOD_CREATED`, `NUMBER_SERIES_CREATED` |
| Errors | `date_out_of_range`, `company_required`, `code_required`, `fiscal_year_length_invalid`, `prefix_template_invalid`, `padding_out_of_range`, `prefix_too_long`, `number_format_too_long`, `fiscal_year_argument_not_allowed`, `company_unknown`, `fiscal_year_code_exists`, `fiscal_year_end_not_aligned`, `number_series_missing`, `number_series_prefix_taken`, `posting_profile_incomplete` |

## INSTALLATION.BOOTSTRAP

| Field | Value |
|---|---|
| Command type | `BootstrapInstallation` |
| Permission | (none: operator command, D-78; only Themis.Operator dispatches it) |
| If-Match | no |
| Rules | D-64, D-78, R-LED-08, R-MD-05, R-SEC-02, RR-45 |
| Audits | Installation, ChartOfAccounts, Party, Company, User, Role, MasterDataDomain, RoleAssignment |
| Events | `INSTALLATION_CREATED`, `CHART_OF_ACCOUNTS_CREATED`, `PARTY_CREATED`, `COMPANY_CREATED`, `USER_CREATED`, `ROLE_CREATED`, `MASTER_DATA_DOMAIN_CREATED`, `ROLE_ASSIGNMENT_ASSIGNED` |
| Errors | `operator_name_required`, `operator_name_too_long`, `reason_required`, `reason_too_long`, `installation_required`, `chart_of_accounts_required`, `company_required`, `administrator_required`, `code_required`, `name_required`, `name_too_long`, `default_locale_required`, `default_locale_too_long`, `chart_of_accounts_code_mismatch`, `installation_exists` |

## INSTALLATION.RESUME

| Field | Value |
|---|---|
| Command type | `ResumeInstallation` |
| Permission | (none: operator command, D-78; only Themis.Operator dispatches it) |
| If-Match | no |
| Rules | D-78, R-DOC-01 |
| Audits | Installation |
| Events | `INSTALLATION_RESUMED` |
| Errors | `operator_name_required`, `operator_name_too_long`, `reason_required`, `reason_too_long`, `transition_not_allowed` |

## INSTALLATION.SUSPEND

| Field | Value |
|---|---|
| Command type | `SuspendInstallation` |
| Permission | (none: operator command, D-78; only Themis.Operator dispatches it) |
| If-Match | no |
| Rules | D-78, R-DOC-01 |
| Audits | Installation |
| Events | `INSTALLATION_SUSPENDED` |
| Errors | `operator_name_required`, `operator_name_too_long`, `reason_required`, `reason_too_long`, `transition_not_allowed` |

## INSTALLATION_NUMBER_SERIES.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateInstallationNumberSeries` |
| Permission | `INSTALLATION_NUMBER_SERIES.UPDATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01 |
| Audits | NumberSeries |
| Events | `NUMBER_SERIES_UPDATED` |
| Errors | `number_series_field_fixed`, `padding_required`, `prefix_too_long`, `padding_out_of_range`, `number_format_too_long`, `prefix_template_not_allowed`, `number_series_not_found`, `version_stale`, `number_series_format_fixed` |

## INVENTORY_ADJUSTMENT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateInventoryAdjustment` |
| Permission | `INVENTORY_ADJUSTMENT.CREATE` |
| If-Match | no |
| Rules | R-DOC-01, R-INV-02, D-40, D-76 |
| Audits | Document, DocumentLine, InventoryAdjustment |
| Events | `INVENTORY_ADJUSTMENT_CREATED` |
| Errors | `document_date_required`, `date_out_of_range`, `line_number_required`, `line_quantity_required`, `stock_status_required`, `company_required`, `external_reference_too_long`, `line_number_not_positive`, `line_number_duplicate`, `line_item_required`, `line_quantity_zero`, `line_entered_unit_cost_negative`, `line_entered_unit_cost_precision`, `value_out_of_range`, `line_limit_exceeded`, `company_unknown`, `warehouse_unknown`, `warehouse_other_company`, `line_item_unknown`, `line_warehouse_required`, `line_warehouse_unknown`, `line_warehouse_other_company`, `line_lot_unknown`, `line_lot_other_item`, `quantity_precision`, `company_not_active`, `warehouse_not_active`, `item_not_active` |
| Transition | INVENTORY_ADJUSTMENT: Draft to Draft |

## INVENTORY_ADJUSTMENT.DISCARD

| Field | Value |
|---|---|
| Command type | `DiscardInventoryAdjustment` |
| Permission | `INVENTORY_ADJUSTMENT.DISCARD` |
| If-Match | required |
| Rules | R-DOC-01, R-DOC-06, R-API-02 |
| Audits | Document |
| Events | `INVENTORY_ADJUSTMENT_DISCARDED` |
| Errors | `inventory_adjustment_not_found`, `version_stale`, `transition_not_allowed` |
| Transition | INVENTORY_ADJUSTMENT: Draft to Discarded |

## INVENTORY_ADJUSTMENT.POST

| Field | Value |
|---|---|
| Command type | `PostInventoryAdjustment` |
| Permission | `INVENTORY_ADJUSTMENT.POST` |
| If-Match | required |
| Rules | R-LED-05, R-LED-08, R-INV-03, R-INV-05, R-PP-02, R-LED-04, R-DOC-01, R-DOC-07, R-DOC-08, D-69, D-76, RR-67, R-SEC-03 |
| Audits | Document, DocumentLine |
| Events | `INVENTORY_ADJUSTED` |
| Errors | `number_already_issued`, `inventory_adjustment_not_found`, `version_stale`, `transition_not_allowed`, `four_eyes_required`, `no_open_lines`, `reason_code_required`, `item_not_stocked`, `item_not_active`, `lot_required`, `lot_not_allowed`, `lot_not_of_item`, `posting_date_required`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `entered_unit_cost_on_outbound`, `entered_unit_cost_required`, `document_currency_not_base_currency`, `stock_insufficient`, `posting_rule_missing`, `posting_rule_account_not_active`, `amount_out_of_range`, `number_series_missing`, `company_not_active`, `warehouse_not_active`, `line_unit_not_base_unit` |
| Transition | INVENTORY_ADJUSTMENT: Draft to Posted |

## INVENTORY_ADJUSTMENT.REVERSE

| Field | Value |
|---|---|
| Command type | `ReverseInventoryAdjustment` |
| Permission | `INVENTORY_ADJUSTMENT.REVERSE` |
| If-Match | required |
| Rules | R-LED-01, R-LED-04, R-LED-05, R-LED-08, R-INV-03, R-INV-04, R-INV-07, R-INV-09, R-PP-03, R-DOC-01, R-DOC-07, R-DOC-08, D-56, D-74, D-76 |
| Audits | Document |
| Events | `INVENTORY_ADJUSTMENT_REVERSED` |
| Errors | `number_already_issued`, `date_out_of_range`, `reason_required`, `reason_too_long`, `inventory_adjustment_not_found`, `version_stale`, `transition_not_allowed`, `posting_date_required`, `reversal_date_before_original`, `company_not_active`, `item_not_active`, `warehouse_not_active`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `stock_insufficient`, `reversal_without_original_accounts`, `account_inactive`, `number_series_missing`, `amount_out_of_range` |
| Transition | INVENTORY_ADJUSTMENT: Posted to Reversed |

## INVENTORY_ADJUSTMENT.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateInventoryAdjustment` |
| Permission | `INVENTORY_ADJUSTMENT.UPDATE` |
| If-Match | required |
| Rules | R-DOC-02, R-API-02, R-INV-02, R-DOC-01, D-76 |
| Audits | Document, DocumentLine, InventoryAdjustment |
| Events | `INVENTORY_ADJUSTMENT_UPDATED` |
| Errors | `document_date_required`, `date_out_of_range`, `line_number_required`, `line_quantity_required`, `stock_status_required`, `external_reference_too_long`, `line_number_not_positive`, `line_number_duplicate`, `line_item_required`, `line_quantity_zero`, `line_entered_unit_cost_negative`, `line_entered_unit_cost_precision`, `value_out_of_range`, `line_limit_exceeded`, `inventory_adjustment_not_found`, `version_stale`, `document_not_draft`, `warehouse_unknown`, `warehouse_other_company`, `line_item_unknown`, `line_warehouse_required`, `line_warehouse_unknown`, `line_warehouse_other_company`, `line_lot_unknown`, `line_lot_other_item`, `quantity_precision`, `warehouse_not_active`, `item_not_active` |
| Transition | INVENTORY_ADJUSTMENT: Draft to Draft |

## ITEM.CREATE

| Field | Value |
|---|---|
| Command type | `CreateItem` |
| Permission | `ITEM.CREATE` |
| If-Match | no |
| Rules | R-MD-05, R-INV-02, RR-45, R-PP-05, D-71, D-86, D-88, R-LED-08, R-DOC-01 |
| Audits | Item, ItemCompany |
| Events | `ITEM_CREATED`, `ITEM_COMPANY_CREATED` |
| Errors | `item_number_required`, `base_unit_required`, `item_posting_group_required`, `sales_allowed_required`, `purchase_allowed_required`, `company_required`, `item_type_required`, `lot_tracking_required`, `tax_class_required`, `costing_method_required`, `description_required`, `description_too_long`, `net_weight_kg_negative`, `net_weight_kg_precision`, `sales_multiple_not_positive`, `min_order_qty_not_positive`, `value_out_of_range`, `default_purchase_unit_invalid`, `reorder_point_negative`, `reorder_quantity_negative`, `safety_stock_negative`, `lead_time_days_out_of_range`, `base_unit_unknown`, `item_posting_group_unknown`, `default_warehouse_unknown`, `default_warehouse_other_company`, `item_number_duplicate`, `quantity_precision`, `company_unknown`, `posting_profile_incomplete`, `warehouse_not_active`, `preferred_supplier_unknown`, `preferred_supplier_not_supplier`, `preferred_supplier_inactive` |

## ITEM.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateItem` |
| Permission | `ITEM.UPDATE` |
| If-Match | required |
| Rules | R-API-02, R-MD-06, D-72, D-76, D-86, R-INV-02, R-PP-05, D-71, R-LED-08, D-43, R-DOC-01, D-90 |
| Audits | Item |
| Events | `ITEM_UPDATED` |
| Errors | `base_unit_required`, `description_required`, `description_too_long`, `net_weight_kg_negative`, `net_weight_kg_precision`, `sales_multiple_not_positive`, `min_order_qty_not_positive`, `value_out_of_range`, `item_type_required`, `lot_tracking_required`, `item_not_found`, `version_stale`, `item_number_fixed`, `base_unit_unknown`, `quantity_precision`, `item_type_fixed`, `base_unit_fixed`, `lot_tracking_fixed`, `open_documents`, `posting_profile_incomplete` |

## ITEM_COMPANY.BLOCK

| Field | Value |
|---|---|
| Command type | `BlockItemCompany` |
| Permission | `ITEM_COMPANY.BLOCK` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, D-43, D-69, RR-67, R-SEC-01 |
| Audits | ItemCompany |
| Events | `ITEM_COMPANY_BLOCKED` |
| Errors | `reason_required`, `reason_too_long`, `item_company_not_found`, `version_stale`, `transition_not_allowed` |

## ITEM_COMPANY.CREATE

| Field | Value |
|---|---|
| Command type | `CreateItemCompany` |
| Permission | `ITEM_COMPANY.CREATE` |
| If-Match | no |
| Rules | R-MD-05, RR-45, R-PP-05, D-71, D-72, D-86, D-88, R-INV-02, R-MD-06, RR-145, R-LED-08, R-DOC-01, D-43, R-SEC-01 |
| Audits | ItemCompany |
| Events | `ITEM_COMPANY_CREATED` |
| Errors | `item_posting_group_required`, `sales_allowed_required`, `purchase_allowed_required`, `company_required`, `item_required`, `tax_class_required`, `costing_method_required`, `default_unit_not_supported`, `reorder_point_negative`, `reorder_quantity_negative`, `safety_stock_negative`, `value_out_of_range`, `lead_time_days_out_of_range`, `default_purchase_unit_invalid`, `quantity_precision`, `item_unknown`, `item_posting_group_unknown`, `default_warehouse_unknown`, `default_warehouse_other_company`, `warehouse_not_active`, `company_unknown`, `item_company_duplicate`, `posting_profile_incomplete`, `preferred_supplier_unknown`, `preferred_supplier_not_supplier`, `preferred_supplier_inactive` |

## ITEM_COMPANY.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivateItemCompany` |
| Permission | `ITEM_COMPANY.DEACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, D-43, RR-67, R-SEC-01 |
| Audits | ItemCompany |
| Events | `ITEM_COMPANY_DEACTIVATED` |
| Errors | `item_company_not_found`, `version_stale`, `transition_not_allowed`, `stock_on_hand`, `open_documents` |

## ITEM_COMPANY.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivateItemCompany` |
| Permission | `ITEM_COMPANY.REACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-PP-05, D-71, RR-145, R-SEC-01 |
| Audits | ItemCompany |
| Events | `ITEM_COMPANY_REACTIVATED` |
| Errors | `item_company_not_found`, `version_stale`, `transition_not_allowed`, `posting_profile_incomplete` |

## ITEM_COMPANY.UNBLOCK

| Field | Value |
|---|---|
| Command type | `UnblockItemCompany` |
| Permission | `ITEM_COMPANY.UNBLOCK` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-PP-05, D-71, RR-145, R-SEC-01 |
| Audits | ItemCompany |
| Events | `ITEM_COMPANY_UNBLOCKED` |
| Errors | `item_company_not_found`, `version_stale`, `transition_not_allowed`, `posting_profile_incomplete` |

## ITEM_COMPANY.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateItemCompany` |
| Permission | `ITEM_COMPANY.UPDATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-PP-05, D-71, RR-145, D-86, D-88, R-INV-02, R-MD-06, R-LED-08, D-43, R-SEC-01 |
| Audits | ItemCompany |
| Events | `ITEM_COMPANY_UPDATED` |
| Errors | `item_posting_group_required`, `tax_class_required`, `sales_allowed_required`, `purchase_allowed_required`, `default_unit_not_supported`, `reorder_point_negative`, `reorder_quantity_negative`, `safety_stock_negative`, `value_out_of_range`, `lead_time_days_out_of_range`, `default_purchase_unit_invalid`, `quantity_precision`, `item_company_not_found`, `version_stale`, `transition_not_allowed`, `item_posting_group_unknown`, `default_warehouse_unknown`, `default_warehouse_other_company`, `warehouse_not_active`, `posting_profile_incomplete`, `preferred_supplier_unknown`, `preferred_supplier_not_supplier`, `preferred_supplier_inactive` |

## ITEM_POSTING_GROUP.CREATE

| Field | Value |
|---|---|
| Command type | `CreateItemPostingGroup` |
| Permission | `ITEM_POSTING_GROUP.CREATE` |
| If-Match | no |
| Rules | D-71, R-MD-05, RR-45 |
| Audits | ItemPostingGroup |
| Events | `ITEM_POSTING_GROUP_CREATED` |
| Errors | `code_required`, `name_required`, `name_too_long`, `item_posting_group_duplicate` |

## ITEM_POSTING_GROUP.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateItemPostingGroup` |
| Permission | `ITEM_POSTING_GROUP.UPDATE` |
| If-Match | required |
| Rules | D-71, R-API-02, R-MD-06 |
| Audits | ItemPostingGroup |
| Events | `ITEM_POSTING_GROUP_UPDATED` |
| Errors | `item_posting_group_code_fixed`, `name_required`, `name_too_long`, `item_posting_group_not_found`, `version_stale` |

## ITEM_UNIT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateItemUnit` |
| Permission | `ITEM_UNIT.CREATE` |
| If-Match | no |
| Rules | D-86, R-MD-05, RR-45, R-MD-06, R-MON-01, R-LED-08, D-43 |
| Audits | ItemUnit |
| Events | `ITEM_UNIT_CREATED` |
| Errors | `item_required`, `unit_code_required`, `factor_to_base_required`, `factor_to_base_not_positive`, `value_out_of_range`, `purposes_required`, `item_unknown`, `unit_code_is_base_unit`, `item_unit_duplicate` |

## ITEM_UNIT.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateItemUnit` |
| Permission | `ITEM_UNIT.UPDATE` |
| If-Match | required |
| Rules | D-86, R-API-02, R-UOM-01, R-DOC-01, R-MON-01, R-LED-08 |
| Audits | ItemUnit |
| Events | `ITEM_UNIT_UPDATED` |
| Errors | `item_unit_key_fixed`, `factor_to_base_required`, `factor_to_base_not_positive`, `value_out_of_range`, `purposes_required`, `item_unit_not_found`, `version_stale`, `item_unit_factor_fixed`, `item_unit_purpose_in_use` |

## LOT.BLOCK_LOT

| Field | Value |
|---|---|
| Command type | `BlockLot` |
| Permission | `LOT.BLOCK_LOT` |
| If-Match | required |
| Rules | D-76, R-API-02, R-DOC-01, R-LED-08 |
| Audits | Lot |
| Events | `LOT_BLOCKED` |
| Errors | `reason_required`, `reason_too_long`, `lot_not_found`, `version_stale`, `transition_not_allowed` |

## LOT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateLot` |
| Permission | `LOT.CREATE` |
| If-Match | no |
| Rules | D-76, R-DOC-01, R-MD-05, RR-45, R-MD-06, R-LED-08, D-43, R-ATT-01, D-89 |
| Audits | Lot, Attachment |
| Events | `LOT_CREATED`, `ATTACHMENT_BOUND` |
| Errors | `date_out_of_range`, `item_required`, `lot_number_required`, `heat_number_too_long`, `supplier_lot_number_too_long`, `lot_dates_invalid`, `item_unknown`, `item_not_lot_tracked`, `lot_number_duplicate`, `certificate_attachment_unknown`, `certificate_attachment_bound` |

## LOT.RELEASE_LOT

| Field | Value |
|---|---|
| Command type | `ReleaseLot` |
| Permission | `LOT.RELEASE_LOT` |
| If-Match | required |
| Rules | D-76, R-API-02, R-DOC-01, R-LED-08 |
| Audits | Lot |
| Events | `LOT_RELEASED` |
| Errors | `reason_required`, `reason_too_long`, `lot_not_found`, `version_stale`, `transition_not_allowed` |

## LOT.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateLot` |
| Permission | `LOT.UPDATE` |
| If-Match | required |
| Rules | D-76, R-API-02, R-LED-08, R-ATT-01, D-89 |
| Audits | Lot, Attachment |
| Events | `LOT_UPDATED`, `ATTACHMENT_BOUND` |
| Errors | `date_out_of_range`, `heat_number_too_long`, `supplier_lot_number_too_long`, `lot_dates_invalid`, `lot_not_found`, `version_stale`, `certificate_attachment_unknown`, `certificate_attachment_bound` |

## MANUAL_JOURNAL.CREATE

| Field | Value |
|---|---|
| Command type | `CreateManualJournal` |
| Permission | `MANUAL_JOURNAL.CREATE` |
| If-Match | no |
| Rules | R-DOC-01, D-15, D-40, D-75 |
| Audits | Document, DocumentLine, ManualJournal |
| Events | `MANUAL_JOURNAL_CREATED` |
| Errors | `document_date_required`, `date_out_of_range`, `line_number_required`, `company_required`, `description_required`, `description_too_long`, `external_reference_too_long`, `line_number_not_positive`, `line_number_duplicate`, `account_required`, `line_amount_required`, `line_amount_zero`, `line_amount_precision`, `value_out_of_range`, `line_limit_exceeded`, `company_unknown`, `account_unknown`, `company_not_active`, `account_other_chart` |
| Transition | MANUAL_JOURNAL: Draft to Draft |

## MANUAL_JOURNAL.DISCARD

| Field | Value |
|---|---|
| Command type | `DiscardManualJournal` |
| Permission | `MANUAL_JOURNAL.DISCARD` |
| If-Match | required |
| Rules | R-DOC-01, R-DOC-06, R-API-02 |
| Audits | Document |
| Events | `MANUAL_JOURNAL_DISCARDED` |
| Errors | `manual_journal_not_found`, `version_stale`, `transition_not_allowed` |
| Transition | MANUAL_JOURNAL: Draft to Discarded |

## MANUAL_JOURNAL.POST

| Field | Value |
|---|---|
| Command type | `PostManualJournal` |
| Permission | `MANUAL_JOURNAL.POST` |
| If-Match | required |
| Rules | R-LED-02, R-LED-04, R-LED-05, R-LED-07, R-LED-08, R-ACC-01, R-MON-02, R-DOC-01, R-DOC-07, R-DOC-08, D-65, D-75, R-SEC-03 |
| Audits | Document |
| Events | `JOURNAL_POSTED` |
| Errors | `number_already_issued`, `manual_journal_not_found`, `version_stale`, `transition_not_allowed`, `four_eyes_required`, `posting_date_required`, `company_not_active`, `no_open_lines`, `journal_too_few_lines`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `document_currency_not_base_currency`, `amount_precision_exceeded`, `journal_not_balanced`, `account_other_chart`, `account_not_active`, `control_account_not_allowed`, `number_series_missing` |
| Transition | MANUAL_JOURNAL: Draft to Posted |

## MANUAL_JOURNAL.REVERSE

| Field | Value |
|---|---|
| Command type | `ReverseManualJournal` |
| Permission | `MANUAL_JOURNAL.REVERSE` |
| If-Match | required |
| Rules | R-LED-01, R-LED-04, R-LED-05, R-LED-07, R-LED-08, R-PP-03, R-DOC-01, R-DOC-07, R-DOC-08, D-56, D-74, D-75 |
| Audits | Document |
| Events | `MANUAL_JOURNAL_REVERSED` |
| Errors | `number_already_issued`, `date_out_of_range`, `reason_required`, `reason_too_long`, `manual_journal_not_found`, `version_stale`, `transition_not_allowed`, `posting_date_required`, `reversal_date_before_original`, `company_not_active`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `account_inactive`, `number_series_missing` |
| Transition | MANUAL_JOURNAL: Posted to Reversed |

## MANUAL_JOURNAL.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateManualJournal` |
| Permission | `MANUAL_JOURNAL.UPDATE` |
| If-Match | required |
| Rules | R-DOC-02, R-API-02, R-DOC-01, D-15, D-75 |
| Audits | Document, DocumentLine, ManualJournal |
| Events | `MANUAL_JOURNAL_UPDATED` |
| Errors | `document_date_required`, `date_out_of_range`, `line_number_required`, `description_required`, `description_too_long`, `external_reference_too_long`, `line_number_not_positive`, `line_number_duplicate`, `account_required`, `line_amount_required`, `line_amount_zero`, `line_amount_precision`, `value_out_of_range`, `line_limit_exceeded`, `manual_journal_not_found`, `version_stale`, `document_not_draft`, `account_unknown`, `account_other_chart` |
| Transition | MANUAL_JOURNAL: Draft to Draft |

## MASTER_DATA_DOMAIN.SET_OWNER

| Field | Value |
|---|---|
| Command type | `SetMasterDataDomainOwner` |
| Permission | `MASTER_DATA_DOMAIN.SET_OWNER` |
| If-Match | required |
| Rules | D-78, R-API-02, R-MD-04 |
| Audits | MasterDataDomain |
| Events | `MASTER_DATA_DOMAIN_OWNER_CHANGED` |
| Errors | `role_required`, `master_data_domain_not_found`, `version_stale`, `role_unknown` |

## NUMBER_SERIES.CREATE

| Field | Value |
|---|---|
| Command type | `CreateNumberSeries` |
| Permission | `NUMBER_SERIES.CREATE` |
| If-Match | no |
| Rules | R-MD-05, R-DOC-01, R-DOC-07, R-LED-08, RR-45, D-75 |
| Audits | NumberSeries |
| Events | `NUMBER_SERIES_CREATED` |
| Errors | `start_number_required`, `series_scope_required`, `company_required`, `document_type_required`, `document_type_unknown`, `number_series_type_not_allowed`, `number_series_scope_not_allowed`, `padding_required`, `prefix_too_long`, `padding_out_of_range`, `number_format_too_long`, `start_number_out_of_range`, `number_series_field_fixed`, `prefix_template_required`, `prefix_template_invalid`, `prefix_template_not_allowed`, `company_unknown`, `fiscal_year_unknown`, `number_series_exists`, `number_series_prefix_taken` |

## NUMBER_SERIES.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateNumberSeries` |
| Permission | `NUMBER_SERIES.UPDATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-DOC-07, R-LED-08 |
| Audits | NumberSeries |
| Events | `NUMBER_SERIES_UPDATED` |
| Errors | `number_series_field_fixed`, `padding_required`, `prefix_too_long`, `padding_out_of_range`, `number_format_too_long`, `prefix_template_invalid`, `number_series_not_found`, `version_stale`, `prefix_template_required`, `prefix_template_not_allowed`, `number_series_format_fixed`, `number_series_prefix_taken` |

## PARTY.ANONYMISE

| Field | Value |
|---|---|
| Command type | `AnonymiseParty` |
| Permission | `PARTY.ANONYMISE` |
| If-Match | required |
| Rules | D-66, D-73, D-88, D-90, R-API-02, R-DOC-01, R-MD-03 |
| Audits | Party, Address, Contact, PartyRole |
| Events | `PARTY_ANONYMISED`, `ADDRESS_ANONYMISED`, `CONTACT_ANONYMISED`, `PARTY_ROLE_ANONYMISED` |
| Errors | `party_not_found`, `version_stale`, `transition_not_allowed`, `party_not_erasable`, `party_anonymised`, `party_is_company_party`, `retention_period_open` |

## PARTY.BLOCK

| Field | Value |
|---|---|
| Command type | `BlockParty` |
| Permission | `PARTY.BLOCK` |
| If-Match | required |
| Rules | D-64, D-66, R-API-02, R-DOC-01 |
| Audits | Party |
| Events | `PARTY_BLOCKED` |
| Errors | `reason_required`, `reason_too_long`, `party_not_found`, `version_stale`, `transition_not_allowed`, `party_is_company_party` |

## PARTY.CREATE

| Field | Value |
|---|---|
| Command type | `CreateParty` |
| Permission | `PARTY.CREATE` |
| If-Match | no |
| Rules | D-61, D-66, D-73, R-MD-01, R-DOC-01, R-SEC-01, R-LED-08 |
| Audits | Party |
| Events | `PARTY_CREATED` |
| Errors | `is_sole_trader_required`, `number_already_issued`, `party_type_required`, `name_required`, `name_too_long`, `country_code_required`, `organisation_number_too_long`, `vat_number_too_long`, `language_too_long`, `sole_trader_not_applicable`, `reason_required`, `reason_too_long`, `override_reason_without_override`, `duplicate_party`, `override_not_permitted`, `number_series_missing` |

## PARTY.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivateParty` |
| Permission | `PARTY.DEACTIVATE` |
| If-Match | required |
| Rules | D-64, D-88, R-API-02, R-DOC-01, R-MD-03 |
| Audits | Party |
| Events | `PARTY_DEACTIVATED` |
| Errors | `party_not_found`, `version_stale`, `transition_not_allowed`, `party_is_company_party`, `party_has_active_roles` |

## PARTY.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivateParty` |
| Permission | `PARTY.REACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-MD-03 |
| Audits | Party |
| Events | `PARTY_REACTIVATED` |
| Errors | `party_not_found`, `version_stale`, `transition_not_allowed`, `party_anonymised` |

## PARTY.UNBLOCK

| Field | Value |
|---|---|
| Command type | `UnblockParty` |
| Permission | `PARTY.UNBLOCK` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01 |
| Audits | Party |
| Events | `PARTY_UNBLOCKED` |
| Errors | `party_not_found`, `version_stale`, `transition_not_allowed` |

## PARTY.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateParty` |
| Permission | `PARTY.UPDATE` |
| If-Match | required |
| Rules | D-64, D-66, D-73, R-API-02, R-DOC-01, R-MD-01, R-SEC-01, R-LED-08 |
| Audits | Party |
| Events | `PARTY_UPDATED` |
| Errors | `name_required`, `name_too_long`, `country_code_required`, `organisation_number_too_long`, `vat_number_too_long`, `language_too_long`, `is_sole_trader_required`, `sole_trader_not_applicable`, `reason_required`, `reason_too_long`, `override_reason_without_override`, `party_not_found`, `version_stale`, `transition_not_allowed`, `party_field_owned_by_company`, `duplicate_party`, `override_not_permitted` |

## PARTY_ROLE.BLOCK

| Field | Value |
|---|---|
| Command type | `BlockPartyRole` |
| Permission | `PARTY_ROLE.BLOCK` |
| If-Match | required |
| Rules | D-66, D-88, R-API-02, R-DOC-01, R-LED-08, R-SEC-01 |
| Audits | PartyRole |
| Events | `PARTY_ROLE_BLOCKED` |
| Errors | `reason_required`, `reason_too_long`, `party_role_not_found`, `version_stale`, `transition_not_allowed` |

## PARTY_ROLE.CREATE

| Field | Value |
|---|---|
| Command type | `CreatePartyRole` |
| Permission | `PARTY_ROLE.CREATE` |
| If-Match | no |
| Rules | D-88, R-DOC-01, R-MD-05, RR-45, R-MON-01, R-LED-08, R-SEC-01 |
| Audits | PartyRole |
| Events | `PARTY_ROLE_CREATED` |
| Errors | `party_required`, `company_required`, `role_type_required`, `role_type_not_supported`, `currency_required`, `payment_terms_required`, `party_posting_group_required`, `vat_status_required`, `incoterm_unknown`, `incoterm_place_too_long`, `complete_delivery_not_supported`, `over_delivery_tolerance_out_of_range`, `value_out_of_range`, `valid_from_required`, `valid_to_not_after_valid_from`, `date_out_of_range`, `party_unknown`, `company_unknown`, `currency_unknown`, `payment_terms_unknown`, `default_bill_to_address_unknown`, `default_bill_to_address_purpose`, `default_ship_to_address_unknown`, `default_ship_to_address_purpose`, `address_anonymised`, `party_anonymised`, `party_inactive`, `party_blocked`, `party_own_company`, `company_not_active`, `party_role_duplicate` |

## PARTY_ROLE.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivatePartyRole` |
| Permission | `PARTY_ROLE.DEACTIVATE` |
| If-Match | required |
| Rules | D-88, D-90, R-API-02, R-DOC-01, R-MD-03, R-LED-08, R-SEC-01 |
| Audits | PartyRole |
| Events | `PARTY_ROLE_DEACTIVATED` |
| Errors | `party_role_not_found`, `version_stale`, `transition_not_allowed`, `open_documents` |

## PARTY_ROLE.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivatePartyRole` |
| Permission | `PARTY_ROLE.REACTIVATE` |
| If-Match | required |
| Rules | D-88, R-API-02, R-DOC-01, R-MD-03, R-LED-08, R-SEC-01 |
| Audits | PartyRole |
| Events | `PARTY_ROLE_REACTIVATED` |
| Errors | `party_role_not_found`, `version_stale`, `transition_not_allowed`, `party_anonymised`, `party_inactive`, `party_blocked` |

## PARTY_ROLE.UNBLOCK

| Field | Value |
|---|---|
| Command type | `UnblockPartyRole` |
| Permission | `PARTY_ROLE.UNBLOCK` |
| If-Match | required |
| Rules | D-88, R-API-02, R-DOC-01, R-LED-08, R-SEC-01 |
| Audits | PartyRole |
| Events | `PARTY_ROLE_UNBLOCKED` |
| Errors | `party_role_not_found`, `version_stale`, `transition_not_allowed`, `party_blocked` |

## PARTY_ROLE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdatePartyRole` |
| Permission | `PARTY_ROLE.UPDATE` |
| If-Match | required |
| Rules | D-88, R-API-02, R-DOC-01, R-MON-01, R-LED-08, R-SEC-01 |
| Audits | PartyRole |
| Events | `PARTY_ROLE_UPDATED` |
| Errors | `party_role_party_fixed`, `party_role_company_fixed`, `party_role_type_fixed`, `currency_required`, `payment_terms_required`, `party_posting_group_required`, `vat_status_required`, `incoterm_unknown`, `incoterm_place_too_long`, `complete_delivery_not_supported`, `over_delivery_tolerance_out_of_range`, `value_out_of_range`, `valid_from_required`, `valid_to_not_after_valid_from`, `date_out_of_range`, `party_role_not_found`, `version_stale`, `transition_not_allowed`, `currency_unknown`, `payment_terms_unknown`, `default_bill_to_address_unknown`, `default_bill_to_address_purpose`, `default_ship_to_address_unknown`, `default_ship_to_address_purpose`, `address_anonymised` |

## PAYMENT_TERMS.CREATE

| Field | Value |
|---|---|
| Command type | `CreatePaymentTerms` |
| Permission | `PAYMENT_TERMS.CREATE` |
| If-Match | no |
| Rules | D-86, R-MD-05, RR-45 |
| Audits | PaymentTerms |
| Events | `PAYMENT_TERMS_CREATED` |
| Errors | `code_required`, `name_required`, `name_too_long`, `net_days_required`, `net_days_out_of_range`, `basis_required`, `payment_terms_duplicate` |

## PAYMENT_TERMS.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdatePaymentTerms` |
| Permission | `PAYMENT_TERMS.UPDATE` |
| If-Match | required |
| Rules | D-86, R-API-02 |
| Audits | PaymentTerms |
| Events | `PAYMENT_TERMS_UPDATED` |
| Errors | `payment_terms_code_fixed`, `name_required`, `name_too_long`, `net_days_required`, `net_days_out_of_range`, `basis_required`, `payment_terms_not_found`, `version_stale` |

## POSTING_PROFILE_RULE.CREATE

| Field | Value |
|---|---|
| Command type | `CreatePostingProfileRule` |
| Permission | `POSTING_PROFILE_RULE.CREATE` |
| If-Match | no |
| Rules | D-55, D-69, D-71, R-PP-04, R-PP-06, R-PP-07, R-MD-02, R-MD-06, R-LED-08, RR-150 |
| Audits | PostingProfileRule |
| Events | `POSTING_PROFILE_RULE_CREATED` |
| Errors | `date_out_of_range`, `company_required`, `account_role_required`, `account_role_unknown`, `account_role_not_rule_mapped`, `account_required`, `valid_from_required`, `valid_to_not_after_valid_from`, `company_unknown`, `account_unknown`, `item_posting_group_unknown`, `ship_to_scope_not_available`, `tax_code_not_available`, `account_not_active`, `account_other_chart`, `account_control_mismatch`, `key_not_in_role`, `posting_rule_overlap`, `posting_rule_used_after_date` |

## POSTING_PROFILE_RULE.END

| Field | Value |
|---|---|
| Command type | `EndPostingProfileRule` |
| Permission | `POSTING_PROFILE_RULE.END` |
| If-Match | required |
| Rules | D-71, R-API-02, R-PP-05, R-MD-02, R-LED-08, RR-144 |
| Audits | PostingProfileRule |
| Events | `POSTING_PROFILE_RULE_ENDED` |
| Errors | `date_out_of_range`, `posting_rule_field_fixed`, `valid_to_required`, `posting_rule_not_found`, `version_stale`, `posting_rule_date_out_of_range`, `posting_rule_used_after_date`, `posting_profile_incomplete` |

## POSTING_PROFILE_RULE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdatePostingProfileRule` |
| Permission | `POSTING_PROFILE_RULE.UPDATE` |
| If-Match | required |
| Rules | D-69, D-71, R-API-02, R-PP-04, R-PP-07, R-MD-02, R-LED-08, RR-150 |
| Audits | PostingProfileRule |
| Events | `POSTING_PROFILE_RULE_UPDATED` |
| Errors | `date_out_of_range`, `posting_rule_field_fixed`, `account_required`, `effective_from_required`, `posting_rule_not_found`, `version_stale`, `account_unknown`, `account_not_active`, `account_other_chart`, `account_control_mismatch`, `posting_rule_date_out_of_range`, `posting_rule_used_after_date` |

## PURCHASE_ORDER.CANCEL

| Field | Value |
|---|---|
| Command type | `CancelPurchaseOrder` |
| Permission | `PURCHASE_ORDER.CANCEL` |
| If-Match | required |
| Rules | D-90, R-DOC-01, R-API-02 |
| Audits | Document |
| Events | `PURCHASE_ORDER_CANCELLED` |
| Errors | `reason_required`, `reason_too_long`, `document_not_found`, `version_stale`, `transition_not_allowed` |
| Transition | PURCHASE_ORDER: Draft to Cancelled |
| Transition | PURCHASE_ORDER: Released to Cancelled |

## PURCHASE_ORDER.CREATE

| Field | Value |
|---|---|
| Command type | `CreatePurchaseOrder` |
| Permission | `PURCHASE_ORDER.CREATE` |
| If-Match | no |
| Rules | D-90, D-73, R-DOC-01, R-INV-02, R-LED-08 |
| Audits | Document, DocumentLine, PurchaseOrder, PurchaseOrderLine |
| Events | `PURCHASE_ORDER_CREATED` |
| Errors | `company_required`, `party_role_required`, `document_date_required`, `date_out_of_range`, `external_reference_too_long`, `incoterm_unknown`, `incoterm_place_too_long`, `line_number_required`, `line_quantity_required`, `line_quantity_not_positive`, `line_number_not_positive`, `line_number_duplicate`, `line_item_required`, `supplier_item_number_invalid`, `value_out_of_range`, `unit_price_negative`, `price_unit_qty_invalid`, `discount_out_of_range`, `line_limit_exceeded`, `company_unknown`, `company_not_active`, `party_role_unknown`, `party_role_not_active`, `currency_unknown`, `payment_terms_unknown`, `supplier_address_unknown`, `warehouse_unknown`, `warehouse_other_company`, `warehouse_not_active`, `line_item_unknown`, `item_not_active`, `line_warehouse_required`, `line_warehouse_unknown`, `line_warehouse_other_company`, `line_unit_not_allowed`, `quantity_precision`, `number_series_missing`, `number_already_issued` |
| Transition | PURCHASE_ORDER: no status to Draft |

## PURCHASE_ORDER.RELEASE

| Field | Value |
|---|---|
| Command type | `ReleasePurchaseOrder` |
| Permission | `PURCHASE_ORDER.RELEASE` |
| If-Match | required |
| Rules | D-90, D-73, R-DOC-01, R-DOC-05, R-API-02, R-INV-02, R-LED-08, R-MON-02, R-UOM-01 |
| Audits | Document, DocumentLine, PurchaseOrder, PurchaseOrderLine |
| Events | `PURCHASE_ORDER_RELEASED` |
| Errors | `document_not_found`, `version_stale`, `transition_not_allowed`, `company_not_active`, `party_role_not_active`, `header_warehouse_required`, `warehouse_not_active`, `no_open_lines`, `item_not_stocked`, `item_not_active`, `item_purchase_not_allowed`, `line_unit_not_allowed`, `unit_price_required`, `line_base_quantity_stale`, `supplier_address_not_valid`, `supplier_address_missing`, `value_out_of_range`, `quantity_precision` |
| Transition | PURCHASE_ORDER: Draft to Released |

## PURCHASE_ORDER.REOPEN

| Field | Value |
|---|---|
| Command type | `ReopenPurchaseOrder` |
| Permission | `PURCHASE_ORDER.REOPEN` |
| If-Match | required |
| Rules | D-90, R-DOC-01, R-API-02 |
| Audits | Document |
| Events | `PURCHASE_ORDER_REOPENED` |
| Errors | `document_not_found`, `version_stale`, `transition_not_allowed` |
| Transition | PURCHASE_ORDER: Released to Draft |

## PURCHASE_ORDER.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdatePurchaseOrder` |
| Permission | `PURCHASE_ORDER.UPDATE` |
| If-Match | required |
| Rules | D-90, D-73, R-DOC-01, R-DOC-02, R-API-02, R-INV-02 |
| Audits | Document, DocumentLine, PurchaseOrder, PurchaseOrderLine |
| Events | `PURCHASE_ORDER_UPDATED` |
| Errors | `document_date_required`, `date_out_of_range`, `external_reference_too_long`, `incoterm_unknown`, `incoterm_place_too_long`, `line_number_required`, `line_quantity_required`, `line_quantity_not_positive`, `line_number_not_positive`, `line_number_duplicate`, `line_item_required`, `supplier_item_number_invalid`, `value_out_of_range`, `unit_price_negative`, `price_unit_qty_invalid`, `discount_out_of_range`, `line_limit_exceeded`, `document_not_found`, `version_stale`, `document_not_draft`, `company_fixed`, `party_role_fixed`, `currency_fixed`, `payment_terms_unknown`, `supplier_address_unknown`, `party_anonymised`, `warehouse_unknown`, `warehouse_other_company`, `warehouse_not_active`, `line_item_unknown`, `item_not_active`, `line_warehouse_required`, `line_warehouse_unknown`, `line_warehouse_other_company`, `line_unit_not_allowed`, `quantity_precision` |
| Transition | PURCHASE_ORDER: Draft to Draft |

## ROLE.CREATE

| Field | Value |
|---|---|
| Command type | `CreateRole` |
| Permission | `ROLE.CREATE` |
| If-Match | no |
| Rules | D-78, R-MD-05, RR-45 |
| Audits | Role |
| Events | `ROLE_CREATED` |
| Errors | `code_required`, `name_required`, `name_too_long`, `role_code_taken` |

## ROLE.SET_PERMISSIONS

| Field | Value |
|---|---|
| Command type | `SetRolePermissions` |
| Permission | `ROLE.SET_PERMISSIONS` |
| If-Match | required |
| Rules | D-70, D-78, R-API-02, R-DOC-01, R-LED-08, R-SEC-02 |
| Audits | Role |
| Events | `ROLE_PERMISSIONS_CHANGED` |
| Errors | `permissions_required`, `permission_repeated`, `permission_unknown`, `role_not_found`, `version_stale`, `role_is_system`, `segregation_of_duties_conflict` |

## ROLE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateRole` |
| Permission | `ROLE.UPDATE` |
| If-Match | required |
| Rules | D-78, R-API-02, R-DOC-01 |
| Audits | Role |
| Events | `ROLE_UPDATED` |
| Errors | `name_required`, `name_too_long`, `role_not_found`, `version_stale`, `role_is_system` |

## ROLE_ASSIGNMENT.ASSIGN

| Field | Value |
|---|---|
| Command type | `AssignRole` |
| Permission | `ROLE_ASSIGNMENT.ASSIGN` |
| If-Match | no |
| Rules | D-70, D-78, R-LED-08, R-SEC-01, R-SEC-02, R-TIME-01 |
| Audits | RoleAssignment |
| Events | `ROLE_ASSIGNMENT_ASSIGNED` |
| Errors | `user_required`, `role_required`, `company_required`, `valid_from_required`, `date_out_of_range`, `valid_to_not_after_valid_from`, `user_unknown`, `role_unknown`, `company_unknown`, `site_unknown`, `site_other_company`, `valid_from_before_business_date`, `user_not_active`, `company_not_active`, `segregation_of_duties_conflict` |

## ROLE_ASSIGNMENT.END

| Field | Value |
|---|---|
| Command type | `EndRoleAssignment` |
| Permission | `ROLE_ASSIGNMENT.END` |
| If-Match | required |
| Rules | D-78, R-API-02, R-TIME-01 |
| Audits | RoleAssignment |
| Events | `ROLE_ASSIGNMENT_ENDED` |
| Errors | `valid_to_required`, `date_out_of_range`, `role_assignment_not_found`, `version_stale`, `valid_to_out_of_range` |

## ROLE_ASSIGNMENT.RECOVER

| Field | Value |
|---|---|
| Command type | `RecoverAccessAdministrator` |
| Permission | (none: operator command, D-78; only Themis.Operator dispatches it) |
| If-Match | no |
| Rules | D-70, D-78, R-LED-08, R-SEC-01, R-SEC-02, R-TIME-01 |
| Audits | RoleAssignment |
| Events | `ROLE_ASSIGNMENT_ASSIGNED` |
| Errors | `operator_name_required`, `operator_name_too_long`, `reason_required`, `reason_too_long`, `external_subject_required`, `company_code_required`, `user_unknown`, `company_unknown`, `user_not_active`, `company_not_active`, `segregation_of_duties_conflict` |

## SETTING.CLEAR

| Field | Value |
|---|---|
| Command type | `ClearSetting` |
| Permission | `SETTING.CLEAR` |
| If-Match | required |
| Rules | R-SET-01, D-63, R-API-02 |
| Audits | SettingValue |
| Events | `SETTING_CHANGED` |
| Errors | `key_required`, `level_required`, `company_required`, `site_required`, `warehouse_required`, `date_out_of_range`, `setting_key_invalid`, `setting_target_invalid`, `setting_unknown`, `setting_not_settable`, `setting_locked`, `setting_level_not_allowed`, `valid_from_required`, `valid_from_not_allowed`, `version_stale`, `company_unknown`, `site_unknown`, `site_other_company`, `warehouse_unknown`, `warehouse_other_company`, `setting_value_absent` |

## SETTING.SET

| Field | Value |
|---|---|
| Command type | `SetSetting` |
| Permission | `SETTING.SET` |
| If-Match | required |
| Rules | R-SET-01, D-63, R-API-02 |
| Audits | SettingValue |
| Events | `SETTING_CHANGED` |
| Errors | `key_required`, `level_required`, `company_required`, `site_required`, `warehouse_required`, `date_out_of_range`, `setting_key_invalid`, `setting_target_invalid`, `setting_value_required`, `setting_value_invalid`, `setting_unknown`, `setting_not_settable`, `setting_locked`, `setting_level_not_allowed`, `valid_from_required`, `valid_from_not_allowed`, `version_stale`, `company_unknown`, `site_unknown`, `site_other_company`, `warehouse_unknown`, `warehouse_other_company` |

## SITE.CREATE

| Field | Value |
|---|---|
| Command type | `CreateSite` |
| Permission | `SITE.CREATE` |
| If-Match | no |
| Rules | D-88, R-DOC-01, R-LED-08, R-MD-05, R-SEC-01 |
| Audits | Site |
| Events | `SITE_CREATED` |
| Errors | `company_required`, `code_required`, `name_required`, `name_too_long`, `time_zone_invalid`, `company_unknown`, `site_code_duplicate`, `address_unknown`, `address_other_party`, `address_anonymised` |

## SITE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateSite` |
| Permission | `SITE.UPDATE` |
| If-Match | required |
| Rules | D-88, R-API-02, R-DOC-01, R-LED-08, R-MD-06 |
| Audits | Site |
| Events | `SITE_UPDATED` |
| Errors | `name_required`, `name_too_long`, `time_zone_invalid`, `site_not_found`, `version_stale`, `site_code_fixed`, `address_unknown`, `address_other_party`, `address_anonymised` |

## SOD_CONFLICT.CREATE

| Field | Value |
|---|---|
| Command type | `CreateSodConflict` |
| Permission | `SOD_CONFLICT.CREATE` |
| If-Match | no |
| Rules | D-70, D-78, R-LED-08, R-SEC-02, RR-45, RR-64 |
| Audits | SodConflict |
| Events | `SOD_CONFLICT_CREATED` |
| Errors | `permission_unknown`, `permission_repeated`, `sod_conflict_exists`, `segregation_of_duties_conflict` |

## STOCK_STATUS_CHANGE.CREATE

| Field | Value |
|---|---|
| Command type | `CreateStockStatusChange` |
| Permission | `STOCK_STATUS_CHANGE.CREATE` |
| If-Match | no |
| Rules | R-DOC-01, R-INV-02, D-40, D-75, D-76 |
| Audits | Document, DocumentLine, StockStatusChange |
| Events | `STOCK_STATUS_CHANGE_CREATED` |
| Errors | `document_date_required`, `date_out_of_range`, `line_number_required`, `line_quantity_required`, `stock_status_required`, `company_required`, `external_reference_too_long`, `line_number_not_positive`, `line_number_duplicate`, `line_item_required`, `line_quantity_not_positive`, `to_stock_status_required`, `to_stock_status_same`, `value_out_of_range`, `line_limit_exceeded`, `company_unknown`, `warehouse_unknown`, `warehouse_other_company`, `line_item_unknown`, `line_warehouse_required`, `line_warehouse_unknown`, `line_warehouse_other_company`, `line_lot_unknown`, `line_lot_other_item`, `quantity_precision`, `company_not_active`, `warehouse_not_active`, `item_not_active` |
| Transition | STOCK_STATUS_CHANGE: Draft to Draft |

## STOCK_STATUS_CHANGE.DISCARD

| Field | Value |
|---|---|
| Command type | `DiscardStockStatusChange` |
| Permission | `STOCK_STATUS_CHANGE.DISCARD` |
| If-Match | required |
| Rules | R-DOC-01, R-DOC-06, R-API-02 |
| Audits | Document |
| Events | `STOCK_STATUS_CHANGE_DISCARDED` |
| Errors | `stock_status_change_not_found`, `version_stale`, `transition_not_allowed` |
| Transition | STOCK_STATUS_CHANGE: Draft to Discarded |

## STOCK_STATUS_CHANGE.POST

| Field | Value |
|---|---|
| Command type | `PostStockStatusChange` |
| Permission | `STOCK_STATUS_CHANGE.POST` |
| If-Match | required |
| Rules | R-INV-08, R-LED-05, R-LED-08, R-INV-03, R-INV-04, R-LED-04, R-DOC-01, R-DOC-07, R-DOC-08, D-75, D-76, RR-67, R-SEC-03 |
| Audits | Document, DocumentLine |
| Events | `STOCK_STATUS_CHANGED` |
| Errors | `number_already_issued`, `stock_status_change_not_found`, `version_stale`, `transition_not_allowed`, `four_eyes_required`, `no_open_lines`, `reason_code_required`, `item_not_stocked`, `item_not_active`, `lot_required`, `lot_not_allowed`, `lot_not_of_item`, `posting_date_required`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `document_currency_not_base_currency`, `stock_insufficient`, `amount_out_of_range`, `number_series_missing`, `company_not_active`, `warehouse_not_active`, `line_unit_not_base_unit` |
| Transition | STOCK_STATUS_CHANGE: Draft to Posted |

## STOCK_STATUS_CHANGE.REVERSE

| Field | Value |
|---|---|
| Command type | `ReverseStockStatusChange` |
| Permission | `STOCK_STATUS_CHANGE.REVERSE` |
| If-Match | required |
| Rules | R-LED-01, R-LED-04, R-LED-05, R-LED-08, R-INV-03, R-INV-04, R-INV-08, R-DOC-01, D-74, D-75, D-76 |
| Audits | Document |
| Events | `STOCK_STATUS_CHANGE_REVERSED` |
| Errors | `date_out_of_range`, `reason_required`, `reason_too_long`, `stock_status_change_not_found`, `version_stale`, `transition_not_allowed`, `posting_date_required`, `reversal_date_before_original`, `company_not_active`, `item_not_active`, `warehouse_not_active`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `stock_insufficient`, `amount_out_of_range` |
| Transition | STOCK_STATUS_CHANGE: Posted to Reversed |

## STOCK_STATUS_CHANGE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateStockStatusChange` |
| Permission | `STOCK_STATUS_CHANGE.UPDATE` |
| If-Match | required |
| Rules | R-DOC-02, R-API-02, R-INV-02, R-DOC-01, D-75, D-76 |
| Audits | Document, DocumentLine, StockStatusChange |
| Events | `STOCK_STATUS_CHANGE_UPDATED` |
| Errors | `document_date_required`, `date_out_of_range`, `line_number_required`, `line_quantity_required`, `stock_status_required`, `external_reference_too_long`, `line_number_not_positive`, `line_number_duplicate`, `line_item_required`, `line_quantity_not_positive`, `to_stock_status_required`, `to_stock_status_same`, `value_out_of_range`, `line_limit_exceeded`, `stock_status_change_not_found`, `version_stale`, `document_not_draft`, `warehouse_unknown`, `warehouse_other_company`, `line_item_unknown`, `line_warehouse_required`, `line_warehouse_unknown`, `line_warehouse_other_company`, `line_lot_unknown`, `line_lot_other_item`, `quantity_precision`, `warehouse_not_active`, `item_not_active` |
| Transition | STOCK_STATUS_CHANGE: Draft to Draft |

## USER.ANONYMISE

| Field | Value |
|---|---|
| Command type | `AnonymiseUser` |
| Permission | `USER.ANONYMISE` |
| If-Match | required |
| Rules | D-66, D-73, D-78, R-API-02, R-DOC-01, R-MD-03 |
| Audits | User |
| Events | `USER_ANONYMISED` |
| Errors | `reason_required`, `reason_too_long`, `user_not_found`, `version_stale`, `transition_not_allowed`, `user_has_assignments` |

## USER.CREATE

| Field | Value |
|---|---|
| Command type | `CreateUser` |
| Permission | `USER.CREATE` |
| If-Match | no |
| Rules | D-73, D-78, R-MD-05, RR-45 |
| Audits | User |
| Events | `USER_CREATED` |
| Errors | `external_subject_required`, `external_subject_too_long`, `external_subject_reserved`, `display_name_required`, `display_name_too_long`, `email_too_long`, `email_invalid`, `is_service_account_required`, `user_subject_taken` |

## USER.DISABLE

| Field | Value |
|---|---|
| Command type | `DisableUser` |
| Permission | `USER.DISABLE` |
| If-Match | required |
| Rules | D-78, R-API-02, R-DOC-01 |
| Audits | User |
| Events | `USER_DISABLED` |
| Errors | `reason_required`, `reason_too_long`, `user_not_found`, `version_stale`, `transition_not_allowed` |

## USER.ENABLE

| Field | Value |
|---|---|
| Command type | `EnableUser` |
| Permission | `USER.ENABLE` |
| If-Match | required |
| Rules | D-78, R-API-02, R-DOC-01 |
| Audits | User |
| Events | `USER_ENABLED` |
| Errors | `reason_required`, `reason_too_long`, `user_not_found`, `version_stale`, `transition_not_allowed` |

## USER.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateUser` |
| Permission | `USER.UPDATE` |
| If-Match | required |
| Rules | D-73, D-78, R-API-02, R-DOC-01 |
| Audits | User |
| Events | `USER_UPDATED` |
| Errors | `display_name_required`, `display_name_too_long`, `email_too_long`, `email_invalid`, `user_not_found`, `version_stale`, `transition_not_allowed` |

## WAREHOUSE.BLOCK

| Field | Value |
|---|---|
| Command type | `BlockWarehouse` |
| Permission | `WAREHOUSE.BLOCK` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, D-69, RR-67, R-SEC-01 |
| Audits | Warehouse |
| Events | `WAREHOUSE_BLOCKED` |
| Errors | `reason_required`, `reason_too_long`, `warehouse_not_found`, `version_stale`, `transition_not_allowed`, `warehouse_is_default` |

## WAREHOUSE.CREATE

| Field | Value |
|---|---|
| Command type | `CreateWarehouse` |
| Permission | `WAREHOUSE.CREATE` |
| If-Match | no |
| Rules | R-MD-05, R-SEC-01, R-DOC-01, RR-133 |
| Audits | Warehouse |
| Events | `WAREHOUSE_CREATED`, `WAREHOUSE_UPDATED` |
| Errors | `is_default_required`, `company_required`, `site_required`, `code_required`, `name_required`, `name_too_long`, `site_unknown`, `site_other_company`, `warehouse_code_duplicate`, `warehouse_default_taken` |

## WAREHOUSE.DEACTIVATE

| Field | Value |
|---|---|
| Command type | `DeactivateWarehouse` |
| Permission | `WAREHOUSE.DEACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, RR-67, R-SEC-01 |
| Audits | Warehouse |
| Events | `WAREHOUSE_DEACTIVATED` |
| Errors | `warehouse_not_found`, `version_stale`, `transition_not_allowed`, `warehouse_is_default`, `stock_on_hand`, `open_documents` |

## WAREHOUSE.REACTIVATE

| Field | Value |
|---|---|
| Command type | `ReactivateWarehouse` |
| Permission | `WAREHOUSE.REACTIVATE` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-SEC-01 |
| Audits | Warehouse |
| Events | `WAREHOUSE_REACTIVATED` |
| Errors | `warehouse_not_found`, `version_stale`, `transition_not_allowed` |

## WAREHOUSE.UNBLOCK

| Field | Value |
|---|---|
| Command type | `UnblockWarehouse` |
| Permission | `WAREHOUSE.UNBLOCK` |
| If-Match | required |
| Rules | R-API-02, R-DOC-01, R-SEC-01 |
| Audits | Warehouse |
| Events | `WAREHOUSE_UNBLOCKED` |
| Errors | `warehouse_not_found`, `version_stale`, `transition_not_allowed` |

## WAREHOUSE.UPDATE

| Field | Value |
|---|---|
| Command type | `UpdateWarehouse` |
| Permission | `WAREHOUSE.UPDATE` |
| If-Match | required |
| Rules | R-API-02, R-MD-06, R-DOC-01 |
| Audits | Warehouse |
| Events | `WAREHOUSE_UPDATED` |
| Errors | `is_default_required`, `name_required`, `name_too_long`, `warehouse_not_found`, `version_stale`, `warehouse_code_fixed`, `warehouse_not_active`, `warehouse_default_taken`, `transition_not_allowed` |
