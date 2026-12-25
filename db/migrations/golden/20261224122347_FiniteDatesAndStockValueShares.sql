START TRANSACTION;
ALTER TABLE kernel.journal_entry ADD CONSTRAINT ck_journal_entry_dates_finite CHECK (isfinite(document_date) AND isfinite(posting_date));

ALTER TABLE kernel.inventory_entry ADD CONSTRAINT ck_inventory_entry_dates_finite CHECK (isfinite(document_date) AND isfinite(posting_date));

ALTER TABLE kernel.document ADD CONSTRAINT ck_document_dates_finite CHECK (isfinite(document_date) AND (posting_date IS NULL OR isfinite(posting_date)) AND (reversal_posting_date IS NULL OR isfinite(reversal_posting_date)));

CREATE OR REPLACE VIEW reporting.stock_by_warehouse AS
WITH balance AS (
    SELECT b.company_id, b.item_id, b.warehouse_id,
           sum(b.on_hand_base) AS on_hand_total,
           coalesce(sum(b.on_hand_base) FILTER (WHERE b.stock_status = 'Available'), 0) AS on_hand_available,
           coalesce(sum(b.on_hand_base) FILTER (WHERE b.stock_status = 'Blocked'), 0) AS on_hand_blocked,
           sum(b.reserved_base) AS reserved
    FROM kernel.stock_balance b
    GROUP BY b.company_id, b.item_id, b.warehouse_id
    HAVING sum(b.on_hand_base) <> 0
),
share AS (
    SELECT bal.company_id, bal.item_id, bal.warehouse_id,
           bal.on_hand_total, bal.on_hand_available, bal.on_hand_blocked, bal.reserved,
           s.inventory_value, s.average_cost,
           trunc(div(s.inventory_value * power(10::numeric, cur.minor_units) * bal.on_hand_total, NULLIF(s.quantity_base, 0)) * power(10::numeric, -cur.minor_units), cur.minor_units) AS share_value,
           row_number() OVER (PARTITION BY bal.company_id, bal.item_id ORDER BY bal.on_hand_total DESC, bal.warehouse_id) AS allocation_rank
    FROM balance bal
    JOIN kernel.item_cost_state s ON s.company_id = bal.company_id AND s.item_id = bal.item_id
    JOIN kernel.company c ON c.id = bal.company_id
    JOIN kernel.currency cur ON cur.code = c.base_currency
),
allocated AS (
    SELECT sh.*,
           sh.share_value + CASE WHEN sh.allocation_rank = 1 THEN sh.inventory_value - sum(sh.share_value) OVER (PARTITION BY sh.company_id, sh.item_id) ELSE 0 END AS stock_value
    FROM share sh
)
SELECT a.company_id,
       c.code AS company_code,
       a.item_id,
       i.item_number,
       i.description AS item_description,
       a.warehouse_id,
       w.code AS warehouse_code,
       i.base_unit AS unit_code,
       a.on_hand_total,
       a.on_hand_available,
       a.on_hand_blocked,
       a.reserved,
       a.stock_value,
       c.base_currency AS currency_code,
       a.average_cost AS item_average_cost
FROM allocated a
JOIN kernel.company c ON c.id = a.company_id
JOIN kernel.item i ON i.id = a.item_id
JOIN kernel.warehouse w ON w.id = a.warehouse_id

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261224122347_FiniteDatesAndStockValueShares', '10.0.16');

COMMIT;
