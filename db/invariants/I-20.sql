-- I-20: the accrual of goods receipts (R-INV-06, R-ACC-01, D-81, D-91), for the documents of a type whose registry row declares the movement
-- type Receipt. Part 'line': the journal lines in role GOODS_RECEIVED_NOT_INVOICED that name a document line as their source line sum to minus the
-- cost of its original entry from the receipt's posting date and to 0 from the reversal's, and in transaction currency to minus its line net
-- amount and to 0. A line whose original entry costs 0 has none. Part 'company': per company, the lines in the roles
-- GOODS_RECEIVED_NOT_INVOICED and RECEIPT_REVERSAL_DIFFERENCE together equal minus the cost of every entry of such documents.
-- Both parts compare the change on each posting date instead of a running balance as I-06 does: the balances agree on every date exactly when
-- every change does, and a row names the date that is wrong and not each later one. Not covered: the line net amount itself, which the
-- calling module calculates and nothing recomputes. One row per line or company, and posting date.
WITH receipt_line AS (SELECT l.id, l.company_id, l.line_net_amount
                      FROM kernel.document_line l
                               JOIN kernel.document d ON d.id = l.document_id
                               JOIN kernel.document_type t ON t.code = d.document_type
                      WHERE 'Receipt' = ANY (t.movement_types)),
     entry AS (SELECT i.company_id, i.source_line_id, i.posting_date, i.cost_amount,
                      i.reversal_of_entry_id IS NOT NULL AS reversing,
                      COALESCE(o.cost_amount, i.cost_amount) AS original_cost, l.line_net_amount
               FROM kernel.inventory_entry i
                        JOIN receipt_line l ON l.id = i.source_line_id
                        LEFT JOIN kernel.inventory_entry o ON o.id = i.reversal_of_entry_id),
     ledger AS (SELECT e.company_id, j.source_line_id, e.posting_date, j.account_role, j.amount, j.txn_amount
                FROM kernel.journal_line j
                         JOIN kernel.journal_entry e ON e.id = j.journal_entry_id
                WHERE j.account_role IN ('GOODS_RECEIVED_NOT_INVOICED', 'RECEIPT_REVERSAL_DIFFERENCE')),
     per_line AS (SELECT company_id, source_line_id, posting_date, amount, txn_amount, 0::numeric AS expected, 0::numeric AS expected_txn
                  FROM ledger
                  WHERE account_role = 'GOODS_RECEIVED_NOT_INVOICED'
                  UNION ALL
                  SELECT company_id, source_line_id, posting_date, 0, 0,
                         CASE WHEN reversing THEN original_cost ELSE -original_cost END,
                         CASE WHEN reversing THEN line_net_amount ELSE -line_net_amount END
                  FROM entry
                  WHERE original_cost <> 0),
     per_date AS (SELECT company_id, posting_date, amount, 0::numeric AS cost
                  FROM ledger
                  UNION ALL
                  SELECT company_id, posting_date, 0, cost_amount
                  FROM entry)
SELECT company_id,
       'line' AS part,
       source_line_id,
       posting_date,
       sum(amount) AS amount,
       sum(expected) AS expected,
       sum(txn_amount) AS txn_amount,
       sum(expected_txn) AS expected_txn
FROM per_line
GROUP BY company_id, source_line_id, posting_date
HAVING sum(amount) <> sum(expected)
    OR sum(txn_amount) IS DISTINCT FROM sum(expected_txn)
UNION ALL
SELECT company_id, 'company', NULL, posting_date, sum(amount), -sum(cost), NULL, NULL
FROM per_date
GROUP BY company_id, posting_date
HAVING sum(amount) <> -sum(cost)
ORDER BY 1, 2, 4, 3;
