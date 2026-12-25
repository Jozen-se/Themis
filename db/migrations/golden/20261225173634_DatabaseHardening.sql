START TRANSACTION;
ALTER FUNCTION kernel.journal_entry_balance_check() SET search_path = pg_catalog, kernel, pg_temp;

ALTER FUNCTION kernel.ledger_row_immutable() SET search_path = pg_catalog, kernel, pg_temp;

ALTER FUNCTION kernel.personal_data_value_immutable() SET search_path = pg_catalog, kernel, pg_temp;

DO $$
DECLARE
    v_pairs text;
BEGIN
    SELECT string_agg(permission_a || ' / ' || permission_b, ', ' ORDER BY permission_a COLLATE "C", permission_b COLLATE "C") INTO v_pairs
    FROM kernel.sod_conflict
    WHERE NOT (permission_a COLLATE "C" < permission_b COLLATE "C");
    IF v_pairs IS NOT NULL THEN
        RAISE EXCEPTION 'kernel.sod_conflict holds pairs that are not in ordinal order: %; swap the two codes of each before this migration orders them by collation "C" (R-SEC-02, RT-23)', v_pairs;
    END IF;
END
$$;

ALTER TABLE kernel.sod_conflict DROP CONSTRAINT ck_sod_conflict_order;

ALTER TABLE kernel.sod_conflict ADD CONSTRAINT ck_sod_conflict_order CHECK (permission_a COLLATE "C" < permission_b COLLATE "C");

ALTER TABLE kernel.personal_data_value ADD CONSTRAINT ck_personal_data_value_erased CHECK (erased_at IS NULL OR value IS NULL);

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261225173634_DatabaseHardening', '10.0.16');

COMMIT;
