# Milestone 5 quality gates

Evidence that the split solution builds, passes its tests, composes locally with
Aspire and serves from Azure. Every result lists the command that produced it.
Checks that could not be reproduced from a plain workstation are listed
separately with the reason.

Recorded on December 6, 2026 from commit `6fadb53` (`origin/milestone_5`), .NET SDK
11.0.100, Linux.

## Solution build and tests

```bash
dotnet restore TravelTracker.slnx
dotnet build TravelTracker.slnx --configuration Release --no-restore
dotnet test TravelTracker.Tests.slnx --configuration Release --no-restore --filter "Category!=PostgreSQL&Category!=Aspire"
dotnet test tests/TravelTracker.AppHost.Tests/TravelTracker.AppHost.Tests.csproj --configuration Release --no-build
```

Build: 0 warnings, 0 errors.

| Test project | Level | Passed |
| --- | --- | --- |
| TravelTracker.Frontend.Tests | unit and component | 802 |
| TravelTracker.Trips.Api.Tests | HTTP integration | 229 |
| TravelTracker.Users.Tests | HTTP integration | 201 |
| TravelTracker.Attractions.Api.Tests | HTTP integration | 197 |
| TravelTracker.Transport.Api.Tests | HTTP integration | 156 |
| TravelTracker.Api.Tests | unit | 92 |
| TravelTracker.Trips.Domain.Tests | unit | 81 |
| TravelTracker.Settings.Api.Tests | HTTP integration | 80 |
| TravelTracker.Accommodations.Api.Tests | HTTP integration | 56 |
| TravelTracker.Settings.Domain.Tests | unit | 34 |
| TravelTracker.Users.Domain.Tests | unit | 25 |
| TravelTracker.Trips.Data.Tests | persistence | 19 |
| TravelTracker.Accommodations.Domain.Tests | unit | 10 |
| **Total without PostgreSQL** | | **1,982 passed, 0 failed, 0 skipped** |
| TravelTracker.AppHost.Tests | Aspire integration (real AppHost) | 3 passed |

Four projects (`Settings.Data.Tests`, `Accommodations.Data.Tests`,
`Users.Data.Tests`, `Journey.Tests`) contain only PostgreSQL or Aspire category
tests, so the filter above selects nothing in them. They run in CI against a
disposable PostgreSQL 17 service.

The unit and HTTP tests use test-only EF InMemory and in-process hosts. None reach
Azure, Supabase or the Windows routing backend.

## Continuous integration

`.github/workflows/ci.yml` runs on every pull request with three jobs:

| Job | What it checks |
| --- | --- |
| `aspire-integration` | starts the real AppHost and exercises the frontend, an API and service discovery |
| `cloud-templates` | publishes the Aspire Azure templates, then verifies ingress, readiness and secret references with `scripts/TestAspireCloud.cs`, `scripts/TestAzureDeployment.cs` and `DeployDemo.cs --help` |
| `test` | credential scan of tracked files, browser interaction tests, locked restore with NuGet audit, CycloneDX inventory, build and the full suite with PostgreSQL 17 |

A failing step fails the job and the pull request check. CI never deploys; no
deployment stage exists to report.

## Local health and cross-service journey

```bash
aspire run
dotnet run --file scripts/TestAspireJourney.cs   # add -- --restart to verify the data volume
```

`aspire run` starts one PostgreSQL container with six databases and the seven
projects. Each project waits for its dependencies and reports health on `/ready`
over HTTPS. `TestAspireJourney.cs` first confirms anonymous Trips access returns
401, registers and signs in a fresh user through the frontend, creates an
attraction and a trip that references it, then reads the trip back from History
and the itinerary page. It finishes by asserting that the dashboard holds one
trace with frontend, Trips and Users server spans for that itinerary request.

`TravelTracker.AppHost.Tests` covers the same composition in CI: 3 of 3 passed in
1 minute 3 seconds.

## Deployed service checks

Run from an unauthenticated client on December 6, 2026.
`FRONTEND` is `https://traveltracker-frontend.politebush-89a65c90.canadacentral.azurecontainerapps.io`.

| Check | Command | Result |
| --- | --- | --- |
| readiness over verified TLS | `curl -sS -o /dev/null -w "%{http_code} %{ssl_verify_result}" $FRONTEND/ready` | `200 0` |
| home page | `curl ... $FRONTEND/` | `200 0` |
| HTTP redirects to HTTPS | `curl ... http://<frontend host>/` | `301` to the HTTPS address |
| signed-out profile | `curl $FRONTEND/account` | 200 with "Sign in to view your profile" and `cache-control: no-store` |
| API ingress is internal | `curl https://traveltracker-users.politebush-89a65c90.canadacentral.azurecontainerapps.io/ready` (also `.internal.` and `trips`) | `404`; the APIs answer only inside the environment |

The frontend is the only app with external ingress. The Azure side of the release
(48 of 48 Aspire pipeline steps, seven ready revisions, image digests, registry and
identity) is recorded in
[azure-demo-deployment.md](../azure-demo-deployment.md#published-images-and-azure-inventory).

## Checks that need an operator session

These cannot run from a workstation without Azure, Docker, the Aspire CLI or account
credentials. Each lists who can run it and what to record.

| Check | Needs | Evidence to record |
| --- | --- | --- |
| PostgreSQL-category tests | PostgreSQL 17 and `TRAVELTRACKER_TEST_POSTGRES` | passed and failed counts from the full unfiltered `dotnet test` |
| `aspire run` dashboard health | Aspire CLI 17.0.0, Docker | dashboard screenshot with every resource Healthy |
| `TestAspireJourney.cs` | Aspire CLI and a running AppHost | script exit code and printed trace id |
| Azure resource list and health | `az login` on Azure for Students | `az resource list --resource-group rg-traveltracker-demo -o table`, revision health per app |
| Image digests match running revisions | `az containerapp show` per app | digest column compared with the inventory table |
| Signed-in journey from a fresh browser profile | a demo traveller account | sign in, profile, trip history and settings load (Users, Trips, Settings) |
| Authorization edge case | the same session | the dedicated service identity is refused at traveller sign-in; signed-out access returns the sign-in page |
| Sensitive value scan of published evidence | the final deck and recording | no keys, tokens, passwords or subscription identifiers visible |

Source and tracked configuration are scanned for credentials by
`scripts/TestTrackedConfiguration.cs` in every CI run.
