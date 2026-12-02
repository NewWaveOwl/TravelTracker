-- Read-only deployment preflight for the bridge between the two Users models.
-- A compatible schema returns one row. The caller separately checks EF history.
SELECT true AS users_compatible
WHERE
    (SELECT count(*) = 4
     FROM pg_catalog.pg_attribute
     WHERE attrelid = 'public."UserAccounts"'::regclass AND NOT attisdropped
       AND attname IN ('Email', 'VerifiedEmail', 'NormalizedLogin', 'PasswordHash')
       AND atttypid = 'text'::regtype AND NOT attnotnull AND NOT atthasdef)
    AND EXISTS (
        SELECT 1 FROM pg_catalog.pg_constraint
        WHERE conrelid = 'public."UserAccounts"'::regclass
          AND conname = 'CK_UserAccounts_Email' AND contype = 'c' AND convalidated)
    AND EXISTS (
        SELECT 1 FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        JOIN pg_catalog.pg_class idx ON idx.oid = i.indexrelid
        JOIN pg_catalog.pg_am am ON am.oid = idx.relam
        WHERE i.indrelid = 'public."UserAccounts"'::regclass
          AND i.indexrelid = to_regclass('public."IX_UserAccounts_NormalizedLogin"')
          AND am.amname = 'btree' AND i.indisunique AND i.indisvalid AND i.indisready
          AND i.indnatts = 1 AND a.attname = 'NormalizedLogin'
          AND pg_catalog.pg_get_expr(i.indpred, i.indrelid) = '("NormalizedLogin" IS NOT NULL)');
