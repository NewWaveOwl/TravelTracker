-- Run through psql as the Users schema owner during the approved deployment window.
-- Keep both legacy email columns until all rollback revisions have been retired.
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';
LOCK TABLE public."__EFMigrationsHistory", public."UserAccounts" IN ACCESS EXCLUSIVE MODE;

DO $prepare$
DECLARE
    credential_id constant text := '20261119212111_PasswordCredentials';
    base_history constant text[] := ARRAY[
        '20261104170259_InitialUsersBootstrap',
        '20261104171950_AdministratorRoleAudit',
        '20261105140414_UserProfilePersistence',
        '20261105152600_SeparateVerifiedEmail',
        '20261105175417_StatusConcurrencyToken',
        '20261122215928_ProfilePicture'
    ];
    applied text[];
BEGIN
    IF EXISTS (
        SELECT 1 FROM pg_class
        WHERE oid IN ('public."__EFMigrationsHistory"'::regclass, 'public."UserAccounts"'::regclass)
          AND NOT pg_has_role(current_user, relowner, 'USAGE')
    ) THEN
        RAISE EXCEPTION 'Run the Users compatibility migration as the schema owner.';
    END IF;

    SELECT array_agg("MigrationId"::text ORDER BY "MigrationId") INTO applied
    FROM public."__EFMigrationsHistory" WHERE "MigrationId" <> credential_id;
    IF applied IS DISTINCT FROM base_history THEN
        RAISE EXCEPTION 'Users migration history differs from the supported legacy release.';
    END IF;

    IF (SELECT count(*) FROM pg_attribute WHERE attrelid = 'public."UserAccounts"'::regclass
        AND attname IN ('Email', 'VerifiedEmail') AND NOT attisdropped AND NOT attnotnull
        AND NOT atthasdef AND atttypid = 'text'::regtype) <> 2
        OR NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'public."UserAccounts"'::regclass
            AND conname = 'CK_UserAccounts_Email' AND contype = 'c' AND convalidated) THEN
        RAISE EXCEPTION 'Expected the legacy Users email columns and constraint.';
    END IF;

    IF NOT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = credential_id) THEN
        -- Plain DDL deliberately aborts on partially applied or conflicting objects.
        ALTER TABLE public."UserAccounts" ADD COLUMN "NormalizedLogin" text, ADD COLUMN "PasswordHash" text;
        CREATE UNIQUE INDEX "IX_UserAccounts_NormalizedLogin" ON public."UserAccounts" ("NormalizedLogin")
            WHERE "NormalizedLogin" IS NOT NULL;
        -- ProductVersion is taken from the PasswordCredentials EF designer.
        INSERT INTO public."__EFMigrationsHistory" ("MigrationId", "ProductVersion")
        VALUES (credential_id, '10.0.14');
    ELSIF (SELECT count(*) FROM pg_attribute WHERE attrelid = 'public."UserAccounts"'::regclass
        AND attname IN ('NormalizedLogin', 'PasswordHash') AND NOT attisdropped AND NOT attnotnull
        AND NOT atthasdef AND atttypid = 'text'::regtype) <> 2
        OR NOT EXISTS (SELECT 1 FROM pg_index i
            WHERE i.indexrelid = to_regclass('public."IX_UserAccounts_NormalizedLogin"')
              AND i.indrelid = 'public."UserAccounts"'::regclass AND i.indisvalid AND i.indisready
              AND i.indisunique AND i.indnatts = 1 AND pg_get_indexdef(i.indexrelid, 1, true) = '"NormalizedLogin"'
              AND pg_get_expr(i.indpred, i.indrelid) = '("NormalizedLogin" IS NOT NULL)') THEN
        RAISE EXCEPTION 'Recorded PasswordCredentials migration does not match the Users schema.';
    END IF;
END
$prepare$;

COMMIT;
