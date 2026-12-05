-- Read-only check of the three additive Users security migrations.
SELECT NOT EXISTS (
    SELECT 1
    FROM (VALUES
        (to_regclass('public."UserAccounts"'), 'RecoveryCodeDigest', 'text', false),
        (to_regclass('public."UserAccounts"'), 'LastAdministratorOtpStep', 'bigint', false),
        (to_regclass('public."LoginThrottle"'), 'Key', 'character(64)', true),
        (to_regclass('public."LoginThrottle"'), 'Failures', 'timestamp with time zone[]', true),
        (to_regclass('public."LoginThrottle"'), 'LockedUntil', 'timestamp with time zone', false),
        (to_regclass('public."LoginThrottle"'), 'ExpiresAt', 'timestamp with time zone', true)
    ) AS expected(relation, column_name, column_type, required)
    WHERE NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_attribute a
        WHERE a.attrelid = expected.relation
          AND a.attname = expected.column_name
          AND a.attnum > 0 AND NOT a.attisdropped
          AND pg_catalog.format_type(a.atttypid, a.atttypmod) = expected.column_type
          AND a.attnotnull = expected.required))
    AND EXISTS (
        SELECT 1 FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        WHERE i.indrelid = to_regclass('public."LoginThrottle"')
          AND i.indisprimary AND i.indimmediate AND i.indisvalid AND i.indisready
          AND i.indnkeyatts = 1 AND a.attname = 'Key')
    AND EXISTS (
        SELECT 1 FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        WHERE i.indrelid = to_regclass('public."LoginThrottle"')
          AND i.indexrelid = to_regclass('public."IX_LoginThrottle_ExpiresAt"')
          AND i.indisvalid AND i.indisready AND i.indpred IS NULL
          AND i.indnkeyatts = 1 AND a.attname = 'ExpiresAt') AS users_security_compatible;
