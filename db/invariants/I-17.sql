-- I-17: no journal line without an account role is on a control account (R-ACC-01, D-75). Such a line comes from a manual
-- journal, which never posts to a control account; a control account gets its lines from the posting profile, and those
-- carry their role. An account that has journal lines keeps its control flag (ACCOUNT.UPDATE refuses the change, D-69), so
-- the flag read here is the one the line was posted under.
SELECT l.company_id,
       l.journal_entry_id,
       l.id AS journal_line_id,
       l.account_id,
       'line without an account role on a control account' AS violation
FROM kernel.journal_line l
         JOIN kernel.account a ON a.id = l.account_id
WHERE l.account_role IS NULL
  AND a.is_control
ORDER BY 1, 2, 3;
