# Run TravelTracker with Aspire

Run `aspire run` at the repository root. Use the dashboard URL printed in your terminal. Select **frontend** to register and sign in, or open a service’s HTTPS endpoint to exercise its API. Dashboard access is local. Treat the dashboard sign-in link as a credential.

| Resource | Dependencies supplied by the AppHost |
| --- | --- |
| `frontend` | Users, Settings, Trips, Attractions, Accommodations, Transport. Optional external routing origin via `RoutingUrl`. |
| `users` | Its PostgreSQL database and a development signing key. |
| `settings`, `attractions`, `accommodations`, `transport` | Their respective databases and authenticated Users access over discovered HTTPS. |
| `trips` | Its database, Users, Attractions, Accommodations and Transport. |

The six database resources share PostgreSQL storage in the named volume `traveltracker-aspire-pgdata`. Each API receives only its own named connection and applies its EF migrations on local startup. The AppHost supplies local credentials automatically. Standalone hosts read their own user secrets or environment variables. Each API’s public `/health` identifies the service, `/alive` checks the process, and `/ready` includes a database query. OTLP export activates when the dashboard supplies its endpoint.

## Run the AppHost integration tests

With .NET 10, the .NET 11 SDK, a trusted development certificate and a running Linux container engine, run the dedicated MSTest project from the repository root:

```sh
dotnet test tests/TravelTracker.AppHost.Tests/TravelTracker.AppHost.Tests.csproj -c Release
```

The tests follow [Aspire workshop Lesson 08](https://github.com/dotnet-presentations/aspire-workshop/blob/main/workshop/Lesson-08-Integration-Testing/README.md). Aspire.Hosting.Testing starts the real AppHost, waits for the resource graph to become healthy, and supplies named HTTPS clients for API and rendered frontend assertions. The suite also verifies that all six HTTPS service endpoints reach the frontend through discovery. It removes the developer volume from the test model before starting PostgreSQL. CI runs this project in its own job.

## Verify the local journey

From a second terminal at the repository root:

```bash
aspire describe
dotnet run --file scripts/TestAspireJourney.cs -- --restart
```

The script creates a disposable traveller, attraction and trip in the local developer volume. It checks anonymous denial, registration via the frontend, the rendered History and itinerary, and the distributed trace. The restart option stops the local stack, starts it again, signs in and verifies the saved itinerary. Use `aspire stop` when finished. Screenshot only the resource names, states and health columns for coursework evidence.

## Start Users independently

Stop Aspire. Run a PostgreSQL instance with a local database for Users. The existing `dotnet run --file scripts/StartLocalDb.cs` starts one with the six databases; use its terminal output for the local connection details. In another PowerShell 7 terminal, configure and run Users:

```powershell
$env:ConnectionStrings__Users = Read-Host -MaskInput 'Local connection with Database=traveltracker_users'
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
$env:Authentication__Bearer__PublicKey = $key.ExportSubjectPublicKeyInfoPem()
$env:Authentication__Issuer__PrivateKey = $key.ExportPkcs8PrivateKeyPem()
$env:Authentication__Bearer__Issuer = 'https://localhost:5101'
$env:Authentication__Bearer__Audience = 'traveltracker-api'
$env:Database__ApplyMigrations = 'true'
dotnet run --project src/TravelTracker.Users.Api --launch-profile https
```

Open `https://localhost:5101/ready` and `https://localhost:5101/health`. Close the terminal after stopping Users to clear the process environment. Other APIs use the same connection setting pattern with the service name. Put standalone service credentials and dependency settings in the consuming project's user secrets or environment. See the service-specific guides in the README.

## Verification on December 2, 2026

The dashboard resource service reported **Healthy** for all seven applications, PostgreSQL, its six databases and the two local authentication parameters. With the AppHost stopped, a separate Users process on an isolated PostgreSQL database returned HTTP 200 from readiness and HTTP 201 for a test account registration. Omitting its required bearer public key failed startup and named the setting. The Release non-PostgreSQL suite passed 1,938 tests and the isolated PostgreSQL suite passed 89 tests, including three multi-service journey cases.

The authenticated local journey passed before and after a full restart. The dashboard recorded frontend, Trips and Users spans for reopening the saved itinerary.

The Windows verification used Aspire 17.0.0 and the Docker CLI connected to Podman’s WSL machine. The Docker-compatible endpoint also supports Aspire’s container file-copy operation on this setup.
