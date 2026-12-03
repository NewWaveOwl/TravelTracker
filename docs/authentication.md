# API bearer authentication (#34)

**Identity: built in by default, Supabase Auth optionally.** With the default `Local` provider the Users API stores a password hash per account in its own PostgreSQL database and issues the access tokens; every other API is a resource server that verifies them. Setting `Authentication:Bearer:Provider` to `Supabase` hands login to Supabase Auth instead and the APIs verify Supabase's tokens; see [Supabase Auth](supabase-auth.md). Everything below describes the Local provider unless it says otherwise. Auth0 was removed. The Users service stays the owner of TravelTracker profiles, roles and account standing in both cases.

## How a token is made

- `POST /api/v1/auth/register` and `POST /api/v1/auth/login` (anonymous, HTTPS only) take `{ "username", "password" }`. A username is 3 to 32 ASCII letters, digits, `.`, `_` or `-`, is compared case-insensitively, and is fixed at registration. New passwords are at least 12 and at most 128 characters, with no other rules and are hashed with ASP.NET Core's `PasswordHasher` (PBKDF2); only the hash is stored (`UserAccounts.PasswordHash`). Existing passwords shorter than 12 characters still work at sign-in. Login compares against a dummy hash when the username is unknown, so a miss costs the same as a wrong password and both answer `401`. A banned or deactivated account answers `403`. Registration returns an empty `204` for a valid submission, regardless of whether it created an account. Sign in separately to obtain a token. Administrator login also accepts an optional `authenticatorCode` field in the request schema and requires it for administrator sign-in. Both registration outcomes hash the password and attempt the same database insert. A successful insertion can still take a different amount of time.
- A token is an ES256 JWT with `iss` = the configured issuer, `aud` = the configured audience, `sub` = the account's public ID, `scope` = the traveller scopes (`catalogue.read catalogue.write users.read users.write settings.read settings.write trips.read trips.write`, plus `users.admin` only for accounts whose stored role is administrator) and a lifetime of `Authentication:Issuer:LifetimeMinutes` (default 60). Administrator sign-in also requires a current, unused authenticator code and carries the signed `aal2` assurance claim. Users administration checks `users.admin`, assurance and current Users standing. Catalogue administrator operations also check assurance and live standing. Reauthenticate with your authenticator after promotion.
- `POST /api/v1/auth/service-token` takes the operator secret `UsersAccess:ServiceToken` (at least 32 characters) as its bearer and returns a token whose subject is `traveltracker-service` and whose only scope is `users.access`, valid for `Authentication:Issuer:ServiceLifetimeMinutes` (default 60). The other backends send it to the Users internal routes for account-standing lookups.
- The system holds no email addresses. There is no confirmation or refresh token. A session ends when its token does.
- `POST /api/v1/auth/login` locks a username for 15 minutes after 5 failed attempts inside that window and answers `429` with `Retry-After`, even for the right password. Unknown usernames count the same way, so the response never says whether an account exists, and a successful sign-in clears the count. The Users service reserves each attempt atomically in PostgreSQL before verifying credentials. This includes unfinished attempts and applies across replicas. The service prunes expired rows in batches. The frontend accepts 10 sign-in or registration submissions per minute per address. The internal Users API accepts up to 120 login, registration or password reset requests per minute per connection address, per replica. Behind a proxy, that defensive cap can be shared by callers that use the same connection address.
- Local administrators include `"authenticatorCode"` from their authenticator app in the login JSON. A missing, wrong or already-used code fails sign-in and counts toward username lockout. The Users service persists the last accepted time step to deny replays across replicas. See the [administrator setup instructions](first-administrator-setup.md#administrator-mfa).
- A signed-in password change is `POST /api/v1/users/me/password` with `{ "currentPassword", "newPassword" }`, requires `users.write`, and is limited to the caller's own credential: the lookup uses the validated issuer and subject from the token, never a value from the request. The current password must match (a mismatch answers `400` on `errors.currentPassword`, and nothing is written). The new password follows the same 12 to 128 character rule as registration, enforced by `PasswordCredentials` for both paths. On success the hash is replaced, the previous recovery code is invalidated and the route answers `204`. Generate a replacement recovery code after changing the password. The frontend reports success only after that `204`.
- An active account can generate a one-use recovery code through `POST /api/v1/users/me/recovery-code` with `{ "currentPassword" }`, HTTPS and `users.write`. The response contains the only plaintext copy and uses `Cache-Control: private, no-store`. Save the code privately. Generating another code replaces the previous one. The service stores only the SHA-256 digest of the 256-bit random code.
- `POST /api/v1/auth/reset-password` (anonymous, HTTPS only) takes `{ "username", "recoveryCode", "newPassword" }`. A successful reset atomically consumes the code and replaces the hash. Missing, wrong, used and wrong-account codes use the same failure when the request is syntactically valid. Existing sessions expire on their original schedule. Sign in again and generate a replacement code after a reset. Accounts without a saved code cannot use this flow.
- Session decision: a password change does **not** sign the caller out and does **not** revoke tokens. Tokens are stateless, so an already issued token keeps working until its `LifetimeMinutes` runs out, including one issued before the change. The frontend keeps the session and tells the user it stayed signed in. Revoking earlier tokens would need a server-side revocation store, which this service does not have; that is a known residual risk for a stolen token.

## Nothing is stored in application code

The private signing key is read from configuration (`Authentication:Issuer:PrivateKey`, a PEM ECDSA P-256 key) and never written anywhere by TravelTracker. Accounts, hashes, roles and audit rows are PostgreSQL data. The frontend's only state is the in-memory session registry, which a restart clears.

## Configuration and startup

Every API host reads the same settings (environment variables use `__` for `:`):

| Setting | Meaning |
| --- | --- |
| `Authentication:Bearer:Provider` | `Local` (default) or `Supabase`. Supabase also needs `Authority` (the project's `/auth/v1` URL, the same as `Issuer`) and verifies tokens against its published signing keys instead of `PublicKey`. |
| `Authentication:Bearer:PublicKey` | Local only. PEM public key (`-----BEGIN PUBLIC KEY-----`) that verifies signatures. Not secret. The Users API may leave it blank and derives it from its private key. |
| `Authentication:Bearer:AdditionalPublicKeys` | Local only. Up to two additional PEM public keys accepted during rollover. Use `Authentication__Bearer__AdditionalPublicKeys__0` for the first entry. |
| `Authentication:Bearer:Issuer` | Exact `iss` the tokens must carry. The launcher uses the Users origin. |
| `Authentication:Bearer:Audience` | The `aud` this API accepts. |
| `Authentication:Bearer:ScopeClaimType` | Claim that carries scopes, `scope`. |
| `Authentication:Bearer:ClockSkewSeconds` | 0 to 120, default 30. |
| `Authentication:Bearer:ValidAlgorithms` | Allowed asymmetric algorithms, default `["ES256"]`. |
| `Authentication:Issuer:PrivateKey` | Users API only. PEM ES256 private key. |

Generate a key pair with OpenSSL:

```sh
openssl ecparam -name prime256v1 -genkey -noout | tee private.pem | openssl ec -pubout > public.pem
```

`scripts/StartDev.cs` generates a throwaway pair in memory on every launch and hands the halves to the right hosts. Missing or unparsable `PublicKey`, a blank issuer or audience, an out-of-range clock skew and an unsupported algorithm all fail startup in every environment. The checked-in `appsettings.Development.json` files carry a placeholder public key with no matching private key, so Development starts with working health and Swagger while every token is rejected until real settings are supplied.

Without `Authentication:Issuer:PrivateKey` the sign-in endpoints answer `503` and log why. Signature, exact issuer, audience, expiration and not-before are checked; tokens must be signed and carry an expiration, and only explicitly allowed algorithms validate (symmetric algorithms and `none` fail startup). Client responses omit validation internals (`IncludeErrorDetails=false`); logs carry failure categories without token values. Never put a private key, real token or password in committed settings or HTTP examples.

`ScopeClaimType` selects one exact claim name. Matching is ordinal and case-sensitive: `catalogue.read.extra`, comma-separated values and roles never imply `catalogue.read`. A missing or malformed scope claim grants nothing; protected operations return `403` when the required grant is absent.

## Implemented policy map

| Operation | Required permission |
| --- | --- |
| GET `/health` | None; explicitly anonymous, including with an invalid bearer token |
| GET `/api/v1/accommodations` and `/api/v1/accommodations/{id}` | `catalogue.read` |
| POST `/api/v1/accommodations` | `catalogue.write` |
| GET `/api/v1/attractions` | `catalogue.read` |
| GET `/api/v1/attractions/{id}` | `catalogue.read` |
| POST `/api/v1/attractions` | `catalogue.write` |
| PATCH `/api/v1/attractions/{id}` | `catalogue.write` |
| GET `/api/v1/transport-modes` and `/api/v1/transport-modes/{id}` | `catalogue.read` |
| POST `/api/v1/transport-modes` | `catalogue.write` |
| GET `/api/v1/route-points` and `/api/v1/route-points/{id}` | `catalogue.read` |
| POST `/api/v1/route-points` | `catalogue.write` |
| GET `/api/v1/settings` | `settings.read` |
| PUT `/api/v1/settings` | `settings.write` |
| GET `/api/v1/trips` and `/api/v1/trips/{id}` | `trips.read` |
| POST `/api/v1/trips` | `trips.write` and `catalogue.read` |
| PUT `/api/v1/trips/{id}` | `trips.write` and `catalogue.read` |
| GET `/api/v1/users/me` | `users.read` |
| PATCH `/api/v1/users/me` | `users.write` |
| POST `/api/v1/users/me/password` | `users.write` |
| GET `/api/v1/users` and PATCH `/api/v1/users/{id}/role` | `users.admin` plus live active-administrator authorization |
| Users bootstrap/admin/internal and legacy service-access routes | The route-specific policy and identity rules in [the API contract](api.md#users-contracts); the legacy `/api/v1/users/access` service credential remains separate |

Read and write are independent. A write-only token cannot subsequently GET the created Location without read permission. Missing/invalid tokens yield `401` and a Bearer challenge; valid tokens lacking a required scope yield `403`, before model binding or mutation. Existing validation and not-found semantics apply after permission checks. The fallback policy and bare `[Authorize]` deny matched endpoints without an explicit grant. Add a named policy to every protected endpoint and `[AllowAnonymous]` to deliberately public endpoints. Unmatched requests still return `404`. Swagger describes implicitly denied operations and lists both `401` and `403`.

Development Swagger has an **Authorize** control for an access token and documents each operation's permission plus `401`/`403`. Swagger itself is available only in Development; protect or disable it in deployed environments. Send API tokens only over HTTPS outside local development.

## Identity and boundaries

Inbound claim mapping is disabled and `User.Identity.Name` is the validated `sub`. Each accepted user token must contain exactly one nonblank `sub`; The issuer must match the configured issuer. Use the validated `(iss, sub)` pair for Users mapping; for password accounts `sub` is the account's public ID. Request headers, query values and bodies cannot replace this identity. No production identity-debug endpoint is exposed.

Bearer validation establishes only the caller identity and token permissions. Each owning service separately enforces account-standing and resource-ownership rules where its contract requires them. A token with write permission authorizes only the operations listed for that host; the identity provider must grant permissions only to authorized callers. Do not treat scopes as a substitute for ownership or account-status enforcement. The Users service requires `users.admin` and rechecks live active-administrator standing for account listing and role changes. First-administrator bootstrap instead requires `catalogue.read` plus the one-time operator secret and verified identity described in [the API contract](api.md#users-contracts).

## Adoption recipe

1. Reference `Microsoft.AspNetCore.Authentication.JwtBearer` matching the service's .NET runtime. Copy the focused settings/registration/policy types into the owning API, preserving one-way layer dependencies. Domain and Data do not depend on bearer or HTTP types.
2. Configure the shared public key, issuer and audience described above; the Users API's `TokenIssuer` supplies the scopes.
3. Register `AddApiBearerAuthentication`, then call `UseAuthentication` before `UseAuthorization`. Add explicit policies for the service's agreed scopes (`users.read/write/admin`, `trips.read/write`, `settings.read/write`, or catalogue permissions), independently of roles or standing rules.
4. Annotate each action with its least-privilege policy, explicitly exempt health, and publish the operation-to-policy map in OpenAPI. Add the owning service's required ownership/account checks separately.
5. Run the real bearer matrix below in that service's host. Never copy test signing keys into production.

## Verification and security considerations

The API test hosts sign tokens with isolated test keys and add that key to the production validator's key list, so the real handler, validation settings and policies stay on. `AuthenticationTests` in the Attractions and Transport suites also assert that configuration with a missing or malformed public key, blank issuer or audience, bad clock skew or unsupported algorithms fails startup. `PasswordAuthTests` and `CredentialPersistenceTests` in the Users suite cover registration, login, the uniform refusal for wrong passwords and unknown emails, non-active accounts, the service token and the persisted hash. `PasswordChangeApiTests` covers the signed-in change: success with the session kept, a wrong current password, the length bounds, anonymous and forged bearers, read-only scope, banned accounts, and that one account cannot reach another's hash. These local tests do not prove deployed TLS, key distribution or the configured key's confidentiality.

The production JWT handler, validation settings, token-validated event and policy registration stay on in every API test host. The six host suites exercise valid signed tokens and missing/malformed/unsigned tokens, invalid signatures, expired/not-yet-valid/missing-expiry tokens, wrong issuer/audience, missing/blank subject, and the host's scope behavior. The Attractions and Transport suites additionally cover configured clock tolerance, algorithm allowlisting, alternate scope claim names, repeated claims, all their route policies, identity header/query spoofing, and configuration validation. The Accommodations, Settings, Trips and Users suites verify rejected tokens stop before dependency lookups, account provisioning or mutations where applicable. The response contract is checked for a bearer challenge without echoed token material. Anonymous health is exercised with no credential and malformed bearer credentials. Automated tests use local keys and discovery stubs; they do not require Supabase credentials or verify live project settings, configured signing-key algorithms, hook deployment, or role/scope grants.

### M4-01 reproducible verification

Run from the repository root after restoring the solution packages:

```powershell
dotnet test tests/TravelTracker.Accommodations.Api.Tests --configuration Release --no-restore --filter "Category!=PostgreSQL"
dotnet test tests/TravelTracker.Attractions.Api.Tests --configuration Release --no-restore --filter "Category!=PostgreSQL"
dotnet test tests/TravelTracker.Settings.Api.Tests --configuration Release --no-restore --filter "Category!=PostgreSQL"
dotnet test tests/TravelTracker.Transport.Api.Tests --configuration Release --no-restore --filter "Category!=PostgreSQL"
dotnet test tests/TravelTracker.Trips.Api.Tests --configuration Release --no-restore --filter "Category!=PostgreSQL"
dotnet test tests/TravelTracker.Users.Tests --configuration Release --no-restore --filter "Category!=PostgreSQL"
```

The rollover test verifies both keys during overlap, removal of the old key, and rejection of an unrelated key through the real bearer handler.

The CI-wide verification is `dotnet build TravelTracker.Tests.slnx --configuration Release` followed by `dotnet test TravelTracker.Tests.slnx --configuration Release --filter "Category!=PostgreSQL"`. The implementation record in [M4-01 plan](milestone-4/M4-01-plan.md) lists the exact run results. The tests verify local bearer validation and HTTP contracts. Deployed TLS and live key rollout require environment-specific verification.

The bearer token establishes caller identity. Signature, issuer and audience validation reject forged tokens and tokens issued for other services. Exact scopes prevent implicit permission inheritance. Residual risks include a compromised issuer key, replay of a stolen token before expiry and operator coordination during a key rotation. The frontend and internal Users API apply per-address limits per replica. The Azure demo uses one frontend replica. Deployments that scale it out need a shared edge limit for an equivalent per-address guarantee.

Framework reference: [Microsoft's .NET 10 JWT bearer configuration guidance](https://learn.microsoft.com/en-us/aspnet/core/security/authentication/configure-jwt-bearer-authentication?view=aspnetcore-10.0).


## Rotate local signing keys

1. Distribute the next public key to all six API hosts as an additional verification key. Restart the hosts while keeping the existing private key on Users.
2. Once all hosts accept both keys, switch the Users issuer to the new private key. If Users explicitly configures its primary public key, switch that to the new key too and put the old public key in the additional set. If Users derives its primary key, put the old public key in the additional set before restarting the issuer.
3. Update the other hosts' primary key to the new public key while retaining the old one as additional. Remove the old key after the longest old access or service token lifetime plus clock skew. In a compromise, remove the old key promptly and expect affected sessions to sign in again.

The private key stays on Users. Supabase deployments follow the identity provider's published-key rotation process.