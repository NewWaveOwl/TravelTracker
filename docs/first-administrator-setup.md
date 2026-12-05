# First administrator setup

**Current identity: built-in password accounts** (see [API authentication](authentication.md)). Register the account that should become the administrator, set `Bootstrap:Username` to its username and `Bootstrap:Issuer` to the configured `Authentication:Bearer:Issuer`, then complete the setup action below. The Users API finds the account registered under `Bootstrap:Username` and requires the token to belong to it; the setup secret is the proof of ownership, since a username alone proves nothing about who registered it. With Supabase Auth selected instead ([Supabase Auth](supabase-auth.md)), set `Bootstrap:Email` to the administrator's address and `Bootstrap:Issuer` to the Supabase issuer: the Users API then confirms that email through Supabase before promoting the account. The Auth0 and OIDC details further down are historical. An existing administrator keeps its public account ID, role and durable bootstrap marker and must not be re-created.

Owner explicitly approved implementing a one-time first-administrator setup after requesting promotion of a named account. New Users Domain/Data/Api projects and tests under tests/TravelTracker.Users.Tests are assigned to the corresponding layer agents; frontend and solution wiring are handled by the coordinating agent.

The account is identified by its validated Auth0 issuer/subject. Bootstrap additionally requires an operator-owned secret, configured target verified email, live Auth0 userinfo with matching subject, and a previously unused durable bootstrap record. The target address and credentials live in local configuration, not source. PostgreSQL owns user roles and bootstrap audit state. A global transactional lock prevents concurrent first-admin claims. Completing bootstrap never provides a general self-promotion route.

Routes: Users health, authenticated current-user read and first-admin POST, plus a service-token-protected access lookup for the existing Attractions consumer contract. Self-profile reads and edits are documented in [Users contracts](api.md#users-contracts). The role-management extension is documented below. Service endpoints use HTTPS. Missing identity, configuration, verification or dependencies fail closed.

The frontend shows a one-time setup page and current role; bootstrap credentials stay on the server. Authentication continues through the existing OIDC session and the Users API validates the access token independently. API permission grants and Users administrator status remain distinct.

Verification includes pure domain tests, real bearer bootstrap rejection/success tests, isolated PostgreSQL bootstrap race/restart tests, UI access/failure tests and independent read-only security review. The live first-administrator promotion was confirmed from Users after the target account signed in.

## Local configuration and operation

The Users host runs at `https://localhost:5101`; use a trusted localhost development certificate. Configure its user-secrets (`traveltracker-users`) with `Authentication:Bearer:Authority`, `Issuer`, `Audience`, `ConnectionStrings:Users`, `Database:ApplyMigrations=true`, `Bootstrap:Username`, `Bootstrap:Issuer`, `Bootstrap:Secret` and the separate `UsersAccess:ServiceToken` used to obtain a backend JWT from `/api/v1/auth/service-token` in built-in authentication mode. Secrets must have at least 32 characters; generate unpredictable values and do not commit them. Role changes are never selected from request bodies or unverified email text.

Configure the frontend user-secrets with `Services:Users=https://localhost:5101` and `AdminBootstrap:Secret` matching the operator secret. Open `/admin-setup`, sign in as the selected verified account, then choose **Make this account administrator**. The frontend sends the credential only to the configured HTTPS bootstrap path and never renders it. Read the confirmed role from `/api/v1/users/me`; do not infer success from a clicked button. Once completed, remove/disable the bootstrap secrets. The durable marker prevents reuse even if the administrator is later demoted or deleted.

For Attractions, set `Users:InternalBaseUrl` to `https://localhost:5101` and `Users:ServiceAccessToken` to the scoped backend JWT. See [Attractions integration](attractions-service.md#users-consumer-integration-boundary). Unknown identities resolve as deactivated/traveller and cannot access protected Attractions operations until their first authenticated profile read provisions an account. Both the API's `catalogue.write` grant and appropriate live Users standing/ownership are still required for writes; becoming an application administrator does not change Auth0 grants.

The initial bootstrap slice provided first-admin setup, current-account standing and the Attractions access contract. The follow-up below adds administrator user listing and role changes; account status management remains separate. Local account data is durable PostgreSQL data outside git.

## Administrator MFA

Before promoting a built-in account, retrieve `publicId` from the account's own `GET /api/v1/users/me` response. Create a distinct random 160-bit Base32 seed and configure it through the Users service's secret store at `Authentication:AdminMfa:Secrets:<userId in lowercase without hyphens>`. The environment key uses the equivalent `Authentication__AdminMfa__Secrets__<id>` spelling. Install the same seed in the administrator's authenticator using time-based codes, SHA-1, six digits and a 30-second period. Deliver the seed through a secure channel that is separate from the account password. The Users service accepts a 32-character unpadded Base32 seed. Keep it out of Git, frontend configuration and logs.

For local development, use the Users service's `traveltracker-users` user-secrets store. The standalone launcher forwards MFA seed environment variables only to Users. After the account is promoted, sign out and provide both the password and a current authenticator code. Existing built-in administrators need a provisioned seed before their next sign-in. To replace a lost authenticator, an operator verifies the administrator's identity and replaces the account's seed across all Users replicas. A previous accepted time step remains blocked, so use a fresh code from the next time interval if needed. Password recovery alone cannot bypass MFA.

For the optional Supabase provider, enroll the administrator's TOTP with Supabase before the grant takes effect. Sign in with the provider's six-digit authenticator code. The API verifies the provider-signed `aal2` claim alongside the current Users role. [Supabase TOTP documentation](https://supabase.com/docs/guides/auth/auth-mfa/totp)

For built-in accounts, first-administrator setup and later promotions return `409` until the account has valid seed configuration. Configure the same seed on every Users replica before proceeding. A handover requires another active built-in administrator with a password credential and valid seed configuration.

## Review and test evidence

Independent read-only review found no Critical/High issues. Its one Medium finding (deactivated profile disclosure) was fixed and covered by a real-bearer regression. Tests cover verified email and subject mismatch, missing/wrong credentials, rejected JWTs, HTTPS, no provider-response redirect, permanent bootstrap consumption, concurrency, replay without re-elevation, deletion/demotion, atomic audit rollback, and frontend secret handling.

### Completed local verification

Final build: **0 warnings, 0 errors**. Full solution tests with an isolated PostgreSQL instance: **459 passed, 0 failed, 0 skipped** (API89, Attractions184, frontend146, Users40). Users includes 22 bearer/bootstrap HTTP tests, 13 domain cases and 5 PostgreSQL cases. The initial PostgreSQL timestamp precision issue was fixed by normalizing to database microseconds before persistence.

The live target account completed sign-in and the explicit setup action. The website confirmed **Administrator access confirmed** with the configured account. Bootstrap credentials were then disabled in local user-secrets; the permanent database marker and audit retain the operation. Auth0 catalogue write grants are independent and were not changed by this role assignment.

The verified local runtime uses website port 5100, Users HTTPS port 5101 and a dedicated PostgreSQL loopback instance. Runtime credentials and the target email remain outside source control. The owner requested these follow-ups be included in PR #75 alongside the attraction workspace.

## All users administrator panel

The owner approved listing TravelTracker accounts and promoting/demoting administrators. Work is assigned to Users.Data (durable role mutation and audit), Users.Api (authenticated public contracts and live account-role authorization) and the Blazor frontend (All users tab, confirmation/reason, refresh and safe state handling).

`/administrator` lists application accounts only for an active persisted administrator. Auth0 tenant identities are not fetched through a Management API; a user becomes a TravelTracker account after a validated sign-in profile read verifies its provider identity and email. First-use provisioning always creates a traveller and never overwrites an existing role/status.

GET `/api/v1/users` returns public userId/username/role/status only. PATCH `/api/v1/users/{id}/role` accepts exactly role, expectedRole and a trimmed 1 to 500 character reason. Authentication uses the existing valid audience and the `users.admin` scope, which the Users API puts only in an administrator's token; the additional authority for account administration is the live Users administrator role, not catalogue.write or token role claims. This does not change catalogue API permission checks.

Every list and mutation checks live standing. Role changes share the PostgreSQL transaction advisory lock with bootstrap, recheck the actor, verify the last-observed target role, protect the last active administrator, and write actor/target/old/new/reason audit evidence atomically. Same-role or stale requests return conflict without a new audit. Nonactive accounts cannot be promoted. Self-demotion is allowed only when another active administrator remains; subsequent panel reads are forbidden.

The UI requires a confirmation and reason, disables duplicate submissions, preserves input on failure, and announces only confirmed results. It never performs role changes automatically while rendering or testing a live user session.

### Administrator Panel validation

Historical, superseded by the test duplication cleanup below: final solution build **0 warnings, 0 errors**. Full suite with isolated PostgreSQL: **503 passed, 0 failed, 0 skipped** (API89, Attractions184, frontend159, Users71). No baseline tests were removed. The sign-out regression now captures the account-page antiforgery token before resetting its recorded request, because the account page legitimately checks the live administrator role; it still proves logout and subsequent protected reads send no new backend requests.

New coverage includes real-JWT administrator/nonadministrator/standing rules, verified ordinary-user provisioning with spoofed roles ignored, atomic audited promotion/demotion, last-active-admin concurrent demotions, stale/no-op refusal, reason/unknown-field validation, audit rollback, role persistence, self-demotion authority loss, UI confirmation and duplicate suppression, error input retention, and immediate removal of rendered personal data on account changes. Independent read-only review has **0 remaining actionable findings** after correcting service outage wording.

The live audit migration adds actor, action and previous/new role columns without changing existing account roles. No real users are promoted or demoted as part of rendering or checking this feature.

Live check: the signed-in administrator opened `/administrator`, the **All users** tab displayed the current application account with active administrator role, and its demotion action was disabled with the last-active-administrator explanation. The burger menu exposed both Attractions and Administrator Panel. No live role changes were performed during verification. Other identity-provider accounts appear only after verified TravelTracker registration/sign-in. The website and Users service were restarted with the new migration applied.

### Live attraction write access

With explicit owner approval, the Auth0 API's missing `catalogue.write` permission was defined and added to the frontend's user-delegated grant. The frontend requests `openid profile email catalogue.read catalogue.write` through local user-secrets. A fresh hosted sign-in and consent displayed **Create attraction**; opening it displayed the editable form, coordinate picker entry point and duration controls. This verifies granted-scope UI availability, not a saved live attraction: no sample attraction was submitted. Administrator status and OAuth catalogue permissions remain separate checks.

### Test duplication cleanup

The PostgreSQL tests share one per-test database lifecycle helper. The overlapping first-sign-in test is consolidated into the stronger spoofed-role/repeated-sign-in scenario, preserving its active-status and no-bootstrap assertions. HTTP role tests use configured repository results to verify status mapping and forwarding of the validated actor and reviewed request; their fake no longer reimplements role policy. Actual authorization, last-administrator, stale-role and audit guarantees remain covered by the production repository's PostgreSQL tests.

After cleanup, the solution build has **0 warnings, 0 errors**. **479 ordinary tests and 22 PostgreSQL tests passed, 0 failed, 0 skipped** (501 total: API 89, Attractions 184, frontend 159, Users 69). The count falls from 503 through consolidation of overlapping HTTP/provisioning scenarios; all 15 Users PostgreSQL cases remain. Test/helper code is 79 lines smaller. Restore, Release build and both filtered test groups used `-p:UseAppHost=false -p:OutputPath=bin/Pr75Validation/` for build/test outputs, preserving the running website.
