# Independent service deployment

The frontend and six ASP.NET Core APIs run as separate processes. The
frontend calls public HTTP APIs using their JSON contracts. Each API
owns its database connection, EF Core context, and migration history.
The databases can share a PostgreSQL server.

```mermaid
flowchart TD
    Browser --> Frontend["Blazor frontend"]
    Frontend -->|"Public HTTP APIs"| Accounts["Users · Settings · Trips"]
    Frontend -->|"Public HTTP APIs"| Catalogue["Attractions · Accommodations · Transport"]
    Accounts -->|"Each service uses its own connection"| AccountDb[("Three service databases")]
    Catalogue -->|"Each service uses its own connection"| CatalogueDb[("Three service databases")]
    Trips["Trips API"] -->|"Checks catalogue references over HTTP"| Catalogue
    Consumers["Settings · Trips · catalogue APIs"] -->|"Checks live account standing over HTTP"| Users["Users API"]
```

## Ownership and dependencies

| Service | Owns | PostgreSQL database |
| --- | --- | --- |
| Users | Accounts, authentication, profiles, roles, and standing | `traveltracker_users` |
| Settings | Traveller preferences | `traveltracker_settings` |
| Trips | Itineraries, history, place snapshots, and ticket import drafts | `traveltracker_trips` |
| Attractions | Attraction catalogue and visibility | `traveltracker_attractions` |
| Accommodations | Accommodation catalogue and visibility | `traveltracker_accommodations` |
| Transport | Transport modes and route points | `traveltracker_transport` |

Each service's API references its own Data and Domain and the common Security
library. Data references its own Domain. Domain contains business rules and
types without web or persistence dependencies. Security provides shared
hosting, bearer validation, and service credential support. It owns no
business routes or data.

The boundaries follow the data lifecycle. Users makes account-standing
decisions. Each catalogue service controls visibility at the source. Trips
checks current visibility when validating references and stores snapshots
with the itinerary so later catalogue edits do not rewrite trip history.
Settings can load and save preferences independently of itinerary storage.
There are no cross-service EF references or database joins. The current
integration uses versioned HTTP contracts and introduces no event broker.

The Trips host owns the reference clients, validators, and application
services that previously lived in the shared API library. The old shared
Data and Domain projects have been retired. Attractions uses the same
scoped Users backchannel as the other consumers. For a rolling upgrade
from `Users:AccessEndpoint`, configure `Users:InternalBaseUrl` and a
`users.access` credential with an allowlisted subject. Deploy Attractions
against the existing internal routes first, then deploy Users with
`POST /api/v1/users/access` removed. Service migrations remain in their
owning Data projects. See [API contracts](api.md) and
[data ownership](data.md).

## Start one host

Run one of the following from the repository root with the .NET 11 SDK.
Each project has a local launch profile and exposes anonymous `GET /health`.

| Service | Command | Local address |
| --- | --- | --- |
| Users | `dotnet run --project src/TravelTracker.Users.Api --launch-profile https` | `https://localhost:5101` |
| Attractions | `dotnet run --project src/TravelTracker.Attractions.Api --launch-profile http` | `http://localhost:5104` |
| Transport | `dotnet run --project src/TravelTracker.Transport.Api --launch-profile http` | `http://localhost:5105` |
| Accommodations | `dotnet run --project src/TravelTracker.Accommodations.Api --launch-profile http` | `http://localhost:5106` |
| Settings | `dotnet run --project src/TravelTracker.Settings.Api --launch-profile http` | `http://localhost:5107` |
| Trips | `dotnet run --project src/TravelTracker.Trips.Api --launch-profile http` | `http://localhost:5108` |

Supply the host's `ConnectionStrings__<Service>` and bearer configuration
through its environment. For built-in sign-in, set
`Authentication__Bearer__PublicKey`, `Authentication__Bearer__Issuer` and
`Authentication__Bearer__Audience`. Set
`Authentication__Issuer__PrivateKey` only on Users. Protected
calls from catalogue services and Settings also need
`Users__InternalBaseUrl` and a service credential. Trips uses
`TripReferences__UsersBaseUrl`, `TripReferences__UsersServiceAccessToken`,
and the configured catalogue URLs. See [authentication](authentication.md)
and [environment configuration](environment-configuration.md) for the
provider options and secret handling.

Keep `Database__ApplyMigrations` disabled for a liveness check. Health does
not check database connectivity or downstream services. Before using
protected operations, apply the owning service's EF migrations and start
its required dependencies. For full local credentials and database setup,
use the [development launcher](../README.md#run-the-full-app).

CI builds the test solution and runs `dotnet run --file scripts/SmokeHosts.cs`
to start each project by itself and check liveness. It repeats the smoke
checks with migrations enabled against six disposable PostgreSQL databases.
The relational suites verify persistence separately.
