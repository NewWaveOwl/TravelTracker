# Users database compatibility for Aspire deployment

The hosted Users database reported six EF migrations on December 2, 2026. It
already contained `ProfilePicture`. The candidate maps `UserAccounts.PasswordHash`
and the November 24 deployed image uses `Email` and `VerifiedEmail`. Applying
the entire pending sequence would drop both email columns. Targeting an older
EF migration ID can also run a downgrade of the later picture migration.

[prepare-users-compatibility.sql](../deploy/azure/sql/prepare-users-compatibility.sql)
applies the DDL from `20261119212111_PasswordCredentials`. Both revisions can
use the resulting table. The script adds two nullable text columns and the EF
filtered unique index. It records only this migration using the version in its
EF designer. `20261120022021_UsernameAsLogin` remains pending. Azure API
startup uses `Database__ApplyMigrations=false`.

## Rehearsal procedure

Use PostgreSQL 17 client tools on a trusted machine. The source connection must
use verified TLS, the Supabase root certificate and the runtime role. Supply
connection settings in the process environment. The export contains only DDL
for the five Users relations and the EF migration IDs and versions. Keep both
files in a private temporary directory.

```powershell
# Source connection: PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD,
# PGSSLMODE=verify-full and PGSSLROOTCERT supplied to this shell.
$tables = 'UserAccounts','UserPictures','AdministratorBootstrap','AdministratorAudit','__EFMigrationsHistory'
$selection = $tables | ForEach-Object { '--table=public."' + $_ + '"' }
pg_dump --schema-only --no-owner --no-privileges --no-comments --no-security-labels --strict-names @selection --file "$scratch/schema.sql"
if ($LASTEXITCODE) { throw 'Schema export failed.' }
$history = 'SELECT "MigrationId","ProductVersion" FROM public."__EFMigrationsHistory" ORDER BY 1;' |
    psql -X -w -q -t --csv -v ON_ERROR_STOP=1
if ($LASTEXITCODE -or @($history).Count -ne 6) { throw 'Check the migration baseline before rehearsal.' }
```

Switch the connection to the disposable local PostgreSQL server before running
the restore. The checked-in rehearsal refuses existing account, audit, picture
or bootstrap rows.

```powershell
$env:PGHOST = '127.0.0.1'
$env:PGPORT = '55439'
$env:PGUSER = 'postgres'
$env:PGDATABASE = 'postgres'
$env:PGSSLMODE = 'disable'
Remove-Item Env:PGPASSWORD,Env:PGSSLROOTCERT -ErrorAction SilentlyContinue
$shadow = 'tt_users_compat_rehearsal_' + [guid]::NewGuid().ToString('N')
createdb $shadow
if ($LASTEXITCODE) { throw 'Local database creation failed.' }
$env:PGDATABASE = $shadow
psql -X -w -q -v ON_ERROR_STOP=1 -f "$scratch/schema.sql"
if ($LASTEXITCODE) { throw 'Local DDL restore failed.' }
@('COPY public."__EFMigrationsHistory" ("MigrationId","ProductVersion") FROM STDIN CSV;') + $history + '\.' |
    psql -X -w -q -v ON_ERROR_STOP=1
if ($LASTEXITCODE) { throw 'Local migration-history restore failed.' }
psql -X -w -q -v ON_ERROR_STOP=1 -f scripts/TestUsersCompatibility.sql
if ($LASTEXITCODE) { throw 'Users compatibility regression failed.' }
```

## Rehearsal evidence

The December 2 rehearsal on PostgreSQL 17.12 used a schema-only copy from the
hosted Users database and synthetic rows. The fixture included an active
administrator, a banned traveller, distinct contact and verified addresses,
nullable profile fields, picture bytes, bootstrap state and an audit row. The
script compared every original column and every original EF history record
after running the migration twice. Both applications succeeded. All retained
values matched, both new fields were null for every fixture account, and EF
history contained seven records.

The deployment predicate rejected the original schema and accepted the schema
after the bridge. On separate disposable copies, changing `PasswordHash` to the wrong
type made the predicate and migration reject the schema. A deliberately
conflicting index caused the entire migration to roll back, including the new
columns. Two simultaneous applications of the script on the clean legacy state
completed with one credential migration and a passing deployment predicate.

A separate restored clone exercised the HTTP boundary. Both images validated
signed synthetic account tokens against an isolated HTTPS JWKS issuer with
automatic migrations disabled. Each request below used the authenticated
`/api/v1/users/me` endpoint.

| Stage | Image | Result |
| --- | --- | --- |
| Original schema | Deployed Users image, digest `sha256:e1dd929698e855c946b350b67e8e0346a189ad294fa1b3cd491ff5fdc3f98f86` | Provisioned an account through GET, updated its address with PATCH, and read back the same public ID and address. All three requests returned 200. |
| Compatibility schema | Local .NET 11 candidate, image ID `sha256:13b97b977d13a143c083b8dd87e085756cca178cf64988d8443e1472fe9fd023` | Read and updated the original account. Provisioned, updated and read a second account. All requests returned 200. |
| Image rollback on the compatibility schema | Original deployed digest, restarted after stopping the candidate | Read both accounts by the same IDs, observed the candidate writes, and updated and reread the second account. All requests returned 200. |

The image rehearsal used the following commands, with registry and scratch
paths supplied locally. The fixture environment selected the restored Users
database, `Database__ApplyMigrations=false`, the synthetic HTTPS issuer,
ES256 and the authenticated audience. The test issuer's public CA was mounted
read-only to validate its certificate.

```powershell
$digest = az acr repository show --name $registry --image traveltracker-users:20261124032208 --query digest -o tsv
az acr login --name $registry
docker pull "$registryHost/traveltracker-users@$digest"
dotnet publish src/TravelTracker.Users.Api/TravelTracker.Users.Api.csproj -c Release --os linux --arch x64 /t:PublishContainer /p:ContainerRepository=tt-users-compat-candidate /p:ContainerImageTag=rehearsal "/p:ContainerArchiveOutputPath=$archive"
docker load -i $archive
# Run once per stage, using only the synthetic issuer and shadow database settings.
docker run --detach --network "container:$scratchPostgres" --mount "type=bind,src=$fixtureRoot,dst=/tmp/issuer-root.pem,readonly" @fixtureEnvironment $image
```

## Production operation

Obtain the database owner's approval and confirm a recoverable backup before
using the schema-owner connection. Schedule a brief write pause. The script
takes exclusive locks on the EF history and account tables inside one
transaction, waits at most five seconds to acquire each lock and limits each
statement to sixty seconds. A lock timeout aborts the transaction. Retry in
the approved window once the conflicting operation finishes.

A read-only privilege check found that the existing Users connection satisfied
the migration's ownership guard and had SELECT access to all five Users
relations with row security inactive. This permits a logical backup of their
contents. A production backup and its test restore require separate execution
before production preparation. The rehearsal copied schema and EF metadata
only.

```powershell
# Explicitly select the hosted Users database using the schema owner and verified TLS.
psql -X -w -q -v ON_ERROR_STOP=1 -f deploy/azure/sql/prepare-users-compatibility.sql
if ($LASTEXITCODE) { throw 'Users preparation failed.' }
# Select the verified-TLS runtime connection and check the flag before deploying.
$compatible = psql -X -w -qAt -v ON_ERROR_STOP=1 -f deploy/azure/sql/verify-users-compatibility.sql
if ($LASTEXITCODE -or $compatible -cne 't') { throw 'Users schema does not satisfy the compatibility check.' }
```

The Aspire deployment helper also checks the recorded migration IDs. For this
compatibility path, every release migration except `UsernameAsLogin` must be
present. Roll the application back by restoring the prior image or revision
and leave the additive columns in place. Removing the columns could discard
new credentials. Retiring the two legacy email columns requires a separate
data-retention decision after the old release's rollback window closes.


## Milestone 4 security migrations in the combined release

After running the compatibility preparation for `PasswordCredentials`, prepare
the three additive Users security migrations. Generate the idempotent SQL from
the combined release with the repository's EF Core version.

```powershell
dotnet ef migrations script 20261122215928_ProfilePicture 20261203172752_AdministratorOtpReplayGuard `
  --idempotent --project src/TravelTracker.Users.Data --startup-project src/TravelTracker.Users.Data `
  --output .artifacts/users-security-migrations.sql
```

This range creates the shared login-throttle table and its expiry index, then
adds the nullable recovery-code digest and administrator OTP replay columns.
Review the SQL and apply it on a restored copy with the legacy columns intact.
Rehearse both application revisions against that copy before applying the
reviewed script as the database owner during cutover. Apply the original
compatibility script first. Its history guard expects the pre-security
baseline. Keep `UsernameAsLogin` pending throughout the rollback window.

`--aspire-check` inventories the EF migration attributes, including the
hand-written shared login-throttle migration. It requires the three security
migration records and checks the live login-throttle table, primary key and
expiry index, plus the recovery digest and OTP replay columns. The release
and rollback rehearsal above predates these three migrations.
