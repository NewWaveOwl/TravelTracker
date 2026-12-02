-- Run against a disposable schema-only clone with the six legacy EF history records.
\set ON_ERROR_STOP on
BEGIN;
DO $guard$
BEGIN
    IF current_database() !~ '^tt_users_compat_rehearsal_[a-z0-9]+$'
        OR EXISTS (SELECT 1 FROM public."UserAccounts")
        OR EXISTS (SELECT 1 FROM public."AdministratorBootstrap")
        OR EXISTS (SELECT 1 FROM public."AdministratorAudit")
        OR EXISTS (SELECT 1 FROM public."UserPictures") THEN
        RAISE EXCEPTION 'Use an empty, disposable Users rehearsal database.';
    END IF;
END
$guard$;

INSERT INTO public."UserAccounts" ("Id", "UserId", "Issuer", "Subject", "Role", "Status", "Username",
    "NormalizedUsername", "Email", "VerifiedEmail", "Address", "CreatedAt", "ConcurrencyToken") VALUES
(-1001, 'e0000000-0000-4000-8000-000000000001', 'https://fixture.invalid/auth/v1', 'compat-admin',
    'administrator', 'active', 'CompatAdmin', 'COMPATADMIN', 'contact@example.invalid', 'verified@example.invalid',
    'Synthetic address', '2026-01-01T00:00:00Z', 'e0000000-0000-4000-8000-000000000002'),
(-1002, 'e0000000-0000-4000-8000-000000000003', 'https://fixture.invalid/auth/v1', 'compat-traveller',
    'traveller', 'banned', NULL, NULL, NULL, NULL, NULL, '2026-01-02T00:00:00Z',
    'e0000000-0000-4000-8000-000000000004');
INSERT INTO public."UserPictures" ("AccountId", "Content") VALUES (-1001, decode('89504e470d0a1a0a','hex'));
INSERT INTO public."AdministratorBootstrap" ("Id", "UserId", "Issuer", "Subject", "CompletedAt") VALUES
    (1, 'e0000000-0000-4000-8000-000000000001', 'https://fixture.invalid/auth/v1', 'compat-admin', '2026-01-01T00:00:00Z');
INSERT INTO public."AdministratorAudit" ("AuditId","UserId","Reason","Action","RecordedAt") VALUES
    ('e0000000-0000-4000-8000-000000000005','e0000000-0000-4000-8000-000000000001','Synthetic rehearsal','bootstrap','2026-01-01T00:00:00Z');

CREATE TEMP VIEW retained AS
    SELECT 'account' AS kind, to_jsonb(u) - 'NormalizedLogin' - 'PasswordHash' AS content FROM public."UserAccounts" u
    UNION ALL SELECT 'picture', to_jsonb(p) FROM public."UserPictures" p
    UNION ALL SELECT 'bootstrap', to_jsonb(b) FROM public."AdministratorBootstrap" b
    UNION ALL SELECT 'audit', to_jsonb(a) FROM public."AdministratorAudit" a
    UNION ALL SELECT 'history', to_jsonb(h) FROM public."__EFMigrationsHistory" h
        WHERE h."MigrationId" <> '20261119212111_PasswordCredentials';
CREATE TEMP TABLE original AS TABLE retained;
COMMIT;

\ir ../deploy/azure/sql/prepare-users-compatibility.sql
\ir ../deploy/azure/sql/prepare-users-compatibility.sql

DO $check$
BEGIN
    IF EXISTS ((TABLE retained EXCEPT ALL TABLE original) UNION ALL (TABLE original EXCEPT ALL TABLE retained)) THEN
        RAISE EXCEPTION 'Legacy records, picture bytes, or migration history changed.';
    END IF;
    IF (SELECT count(*) FROM public."__EFMigrationsHistory") <> 7
        OR NOT EXISTS (SELECT 1 FROM public."__EFMigrationsHistory"
            WHERE "MigrationId" = '20261119212111_PasswordCredentials' AND "ProductVersion" = '10.0.14')
        OR EXISTS (SELECT 1 FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '20261120022021_UsernameAsLogin')
        OR EXISTS (SELECT 1 FROM public."UserAccounts" WHERE "NormalizedLogin" IS NOT NULL OR "PasswordHash" IS NOT NULL) THEN
        RAISE EXCEPTION 'Unexpected credential values or migration history.';
    END IF;
END
$check$;

\ir ../deploy/azure/sql/verify-users-compatibility.sql
\if :ROW_COUNT
    \echo Verified Users deployment compatibility.
\else
    DO $$ BEGIN RAISE EXCEPTION 'Users deployment compatibility check failed.'; END $$;
\endif
