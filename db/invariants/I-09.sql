-- I-09: gapless series have no gaps or duplicates (R-DOC-04, R-DOC-07). For every gapless number series the numbers
-- 1 to next_number - 1 each exist exactly once among the rows that took their number from it: for JOURNAL_ENTRY (D-52)
-- the journal entries of the series' company whose number carries the series' prefix and whose fiscal period lies in the
-- series' fiscal year; for MANUAL_JOURNAL (D-75, P11-10) the Posted and Reversed documents of that type, of the series'
-- company and with its prefix, whose posting date lies in a period of the series' fiscal year (a reversal keeps the number
-- and takes none). A number at or above next_number was never handed out by the series. A gapless series of another document
-- type is reported until this query covers its documents, so a new gapless type cannot pass unchecked. Duplicates are also
-- refused by ux_journal_entry_company_number and ux_document_company_type_number.
-- RR-77: the part of a number after the series prefix must be 1 to 18 digits; an entry or a document whose number parses in
-- none of the series it matches is reported with its id and number, and so is one that no gapless series of its type, its
-- company and its fiscal year took a number for: a prefix of no series, or the prefix of a series of another fiscal year.
-- Every journal entry and every posted manual journal is either counted by a series or reported: an entry in
-- journal_entry_id and entry_number, a document in document_id and document_number.
WITH series AS (SELECT s.id AS series_id, s.company_id, s.document_type, s.fiscal_year_id, coalesce(s.prefix, '') AS prefix, s.next_number
                FROM kernel.number_series s
                WHERE s.gapless),
     numbered AS (SELECT 'JOURNAL_ENTRY' AS document_type, e.company_id, p.fiscal_year_id, e.id, e.entry_number AS taken_number
                  FROM kernel.journal_entry e
                           JOIN kernel.fiscal_period p ON p.id = e.fiscal_period_id
                  UNION ALL
                  SELECT d.document_type, d.company_id, p.fiscal_year_id, d.id, d.document_number
                  FROM kernel.document d
                           LEFT JOIN kernel.fiscal_period p ON p.company_id = d.company_id AND d.posting_date BETWEEN p.start_date AND p.end_date
                  WHERE d.document_type = 'MANUAL_JOURNAL'
                    AND d.status IN ('Posted', 'Reversed')),
     taken AS (SELECT s.series_id,
                      n.document_type,
                      n.company_id,
                      n.id,
                      n.taken_number,
                      substring(n.taken_number FROM length(s.prefix) + 1) ~ '^[0-9]{1,18}$' AS parsable,
                      CASE WHEN substring(n.taken_number FROM length(s.prefix) + 1) ~ '^[0-9]{1,18}$'
                               THEN substring(n.taken_number FROM length(s.prefix) + 1)::bigint END AS number
               FROM series s
                        JOIN numbered n ON n.document_type = s.document_type AND n.company_id = s.company_id AND left(n.taken_number, length(s.prefix)) = s.prefix
               WHERE s.fiscal_year_id IS NULL OR n.fiscal_year_id = s.fiscal_year_id),
     violations AS (SELECT s.company_id,
                           s.series_id,
                           s.document_type,
                           s.prefix,
                           x.number,
                           x.violation,
                           NULL::uuid AS id,
                           NULL::text AS taken_number
                    FROM series s
                             CROSS JOIN LATERAL (
                        SELECT n.number, CASE WHEN count(t.id) = 0 THEN 'number missing (gap)' ELSE 'number taken more than once (duplicate)' END AS violation
                        FROM generate_series(1, s.next_number - 1) AS n(number)
                                 LEFT JOIN taken t ON t.series_id = s.series_id AND t.number = n.number
                        WHERE s.document_type IN ('JOURNAL_ENTRY', 'MANUAL_JOURNAL')
                        GROUP BY n.number
                        HAVING count(t.id) <> 1
                        UNION ALL
                        SELECT t.number, 'number at or above next_number, never handed out by the series'
                        FROM taken t
                        WHERE t.series_id = s.series_id
                          AND t.number >= s.next_number
                        UNION ALL
                        SELECT NULL, 'gapless series of a document type this query does not cover'
                        WHERE s.document_type NOT IN ('JOURNAL_ENTRY', 'MANUAL_JOURNAL')) x
                    UNION ALL
                    -- RR-77: a number whose part after the prefix is not 1 to 18 digits in every series it matches.
                    SELECT t.company_id,
                           NULL::uuid,
                           t.document_type,
                           NULL::text,
                           NULL::bigint,
                           'number after the series prefix is not 1 to 18 digits',
                           t.id,
                           t.taken_number
                    FROM taken t
                    GROUP BY t.company_id, t.document_type, t.id, t.taken_number
                    HAVING NOT bool_or(t.parsable)
                    UNION ALL
                    -- RR-77: a journal entry or a posted manual journal that no gapless series of its type, company and fiscal year took a number for.
                    SELECT n.company_id,
                           NULL::uuid,
                           n.document_type,
                           NULL::text,
                           NULL::bigint,
                           CASE WHEN n.document_type = 'JOURNAL_ENTRY' THEN 'journal entry number matches no gapless series of its company and fiscal year'
                                ELSE 'document number matches no gapless series of its type, company and fiscal year' END,
                           n.id,
                           n.taken_number
                    FROM numbered n
                    WHERE NOT EXISTS (SELECT 1 FROM taken t WHERE t.document_type = n.document_type AND t.id = n.id))
SELECT v.company_id,
       v.series_id,
       v.document_type,
       v.prefix,
       v.number,
       v.violation,
       CASE WHEN v.document_type = 'JOURNAL_ENTRY' THEN v.id END AS journal_entry_id,
       CASE WHEN v.document_type = 'JOURNAL_ENTRY' THEN v.taken_number END AS entry_number,
       CASE WHEN v.document_type <> 'JOURNAL_ENTRY' THEN v.id END AS document_id,
       CASE WHEN v.document_type <> 'JOURNAL_ENTRY' THEN v.taken_number END AS document_number
FROM violations v
ORDER BY 1, 2, 5, 8, 10;
