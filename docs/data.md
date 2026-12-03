# Data Layer

[TravelTracker.Attractions.Data](../src/TravelTracker.Attractions.Data), [TravelTracker.Accommodations.Data](../src/TravelTracker.Accommodations.Data) and [TravelTracker.Trips.Data](../src/TravelTracker.Trips.Data) own their PostgreSQL/EF Core contexts, migrations and repositories. Trips.Data references only [TravelTracker.Trips.Domain](../src/TravelTracker.Trips.Domain); its repository port `ITripRepository` lives beside its implementation, like the Settings and other service repositories. [TravelTracker.Data](../src/TravelTracker.Data) retains historical unused in-memory helpers and other unfinished service contracts. The historical [SQL schema](../src/Database/schema.sql) is not the applied migration history of either independent service. See the [Attractions](attractions-service.md) and [Accommodations](accommodations-service.md) startup and test instructions.

## Selected database

**PostgreSQL is the selected database**, confirmed by the repository owner on 2026-10-28. EF Core persistence uses the `Npgsql.EntityFrameworkCore.PostgreSQL` provider. This resolves database decision 3 in [Milestone 3 contracts](milestone-3-contracts.md) for #35, #36, #38 and the persistence work in #41. Provider package versions must be compatible with the project's .NET/EF Core version; no PostgreSQL server version has been selected here.

Keep each service's database ownership separate. Domain models remain free of EF Core/Npgsql dependencies; provider configuration, mappings and migrations belong in Data and API composition. Generate and verify migrations against PostgreSQL, and use isolated PostgreSQL databases for relational persistence tests. EF InMemory is the default test-only provider for application/domain/HTTP/security tests; run `dotnet test TravelTracker.Tests.slnx --configuration Release --filter "Category!=PostgreSQL"` without PostgreSQL. Tests marked `Category=PostgreSQL` retain real constraints, migrations, locking, rollback and restart checks with `TRAVELTRACKER_TEST_POSTGRES` (CREATEDB). EF InMemory and SQLite do not substitute for that relational evidence. Production remains PostgreSQL; no runtime in-memory switch is added. Connection strings and credentials come from environment-specific configuration and must not be committed or logged.

PostgreSQL is implemented for the independent Attractions, Accommodations, Users, Transport, Settings and Trips services. Transport/Route Points share their Transport service database; see [Transport service](transport-service.md). The existing SQL schema remains a historical foundation, separate from each service's migrations. See [Npgsql's provider documentation](https://www.npgsql.org/efcore/).

## Schema

API bearer authentication adds no token storage or signing keys to Data. The independent `TravelTracker.Users.Data` now persists accounts keyed by the validated `(iss, sub)` pair in its own PostgreSQL database; it does not use the historical Users table below. See [API authentication](authentication.md) and [Users setup](first-administrator-setup.md).

## Users persistence

Sign-in is built in: the Users database stores a password hash and a unique case-folded username
per account (`UserAccounts.PasswordHash`, `NormalizedUsername`), and new accounts use
their public ID as the subject. Identity pairs recorded under an earlier provider
stay as they are and never merge with a new account because of a matching username.
See [API authentication](authentication.md).

`TravelTracker.Users.Data` references its own Domain and EF Core/Npgsql only. Its committed migrations create account, permanent bootstrap-consumption and administrator-audit records. Public IDs are application-issued UUIDv7 values. Role changes and bootstrap share a transaction advisory lock, recheck live actor/target standing and roles, protect the last active administrator, and save the role plus actor/target/before/after/reason audit atomically. Listing also checks live administrator authority within the database transaction. First-use provisioning creates an active traveller and preserves existing standing and roles. The account row stores editable profile fields separately from verified provider email. A filtered unique index enforces case-insensitive username uniqueness. Profile writes check active standing and use an optimistic concurrency token.

Use a separate `ConnectionStrings:Users`; the Attractions service consumes the authenticated HTTPS access contract and never reads Users tables. Production uses PostgreSQL. Users HTTP tests use an isolated test repository; marked PostgreSQL tests exercise migrations, profile persistence, concurrency, permanent bootstrap consumption and audit rollback against disposable databases.

`UserPictures` holds at most one normalized PNG per account. Its foreign key
references `UserAccounts`, with cascade delete. Picture replacements advance
the account concurrency token in the same save as the picture write. The
profile-picture migration creates this table without changing existing
accounts or identity mappings. Rolling it back drops saved pictures.

The Users database also stores one-use password recovery digests and the shared login attempt window. Profile updates and picture writes save their audit event atomically in `AdministratorAudit`. See [security monitoring](security-monitoring.md) for audit fields and centralized logging.

## Accommodations persistence

`TravelTracker.Accommodations.Data` references its service-owned Domain and EF Core/Npgsql. Its initial migration creates the `Accommodations` catalogue table with a UUID primary key, name, address, decimal coordinates, validated owner issuer/subject and `IsShared`. Database checks enforce nonblank names, coordinate ranges and nonblank owner identity. The repository applies private/shared visibility predicates in PostgreSQL before materializing search or detail results. The Accommodations database is separate from the historical shared schema and every other service database. Configure `ConnectionStrings:Accommodations`; migrations are opt-in at startup through `Database:ApplyMigrations`.

Transport mode codes: `car`, `bus`, `train`, `pedestrian`, `bike`, `plane` (`TransportMode` is a class, not an enum). Historical `TripType` codes: `one_way`, `round_trip`; no `TripType` is declared in source now.

| Table | Columns |
|---|---|
| `Users` | `Id` bigint PK (app-issued), `Uuid` unique, `UserName` unique, `Password`, `Address` |
| `Accommodations` | `Id` bigint PK (app-issued), `Uuid` unique, `Name`, `Address` |
| `Attractions` | `Id` bigint PK (app-issued), `Uuid` unique, `Name`, `Address` |
| `Trips` | `Id` bigint PK (app-issued), `Uuid` unique, `UserId` FK -> `Users`, `Transport`, `Type`, `DeparturePlaceId` FK -> `Accommodations`, `DestinationPlaceId` FK -> `Attractions` |

No historical tables yet for `Stays`, `Visits`, `TicketImports`, scheduled transport routes or intermediate stops. `TripLegs` and route points are implemented in the Trips and Transport service databases.

Note: the historical `Trips` row above describes the legacy shape. The independent Trips service (`TravelTracker.Trips.Data`) stores trips in a `Trips` table with owner columns, `TripLegs` with ordered journeys and `TripStops` with ordered place snapshots (#105). The nullable TripLegs.EncodedPolyline column stores one compact ASCII route path per confirmed leg (up to 200,000 bytes of uncompressed payload). Manual and legacy legs have a null path. The nullable Trips.Status column stores an owner-selected History status. Existing trips use their dates when the status is null. The additive stop migration preserves existing rows; legacy trips without stop rows derive their stops from leg snapshots. Empty and single-stop plans need no leg. A create or replacement commits the parent, stops, legs and revision in one PostgreSQL transaction. Supported types and coordinates remain constrained, without enforcing any accommodation/attraction composition or return structure. See [Trips service](trips-service.md).

## Repository interfaces

| Preserved interface | Accessibility / ID type | Declared methods |
|---|---|---|
| [IAccommodationRepository](../src/TravelTracker.Accommodations.Data/Repositories/IAccommodationRepository.cs) | public / `Guid` | `GetVisibleAsync`, `GetVisibleByIdAsync`, `AddAsync` |
| [IAttractionRepository](../src/TravelTracker.Attractions.Data/Repositories/IAttractionRepository.cs) | public / `Guid` | `GetVisibleAsync`, `BeginWriteAsync`, `GetAllAsync`, `GetByIdAsync`, `AddAsync`, `UpdateAsync`, `DeleteAsync` |
| [ITransportModeRepository](../src/TravelTracker.Transport.Data/Repositories/ITransportModeRepository.cs) | public / `Guid` | `GetAllAsync`, `GetByIdAsync`, `GetByCodeAsync`, `AddAsync`, `UpdateAsync` |
| [ITripRepository](../src/TravelTracker.Trips.Data/Repositories/ITripRepository.cs) (Trips.Data) | public / `Guid` (public id) | owner-scoped `AddAsync(trip, issuer, subject)`, `ReplaceOwnedAsync`, `GetOwnedRevisionAsync` and `GetOwnedByIdAsync`; history and delete are not in the contract yet |

The legacy `IUserRepository` and `IAccomadationRepository` were internal and have been removed from source; accounts are persisted by `TravelTracker.Users.Data`.

Attraction and transport add/update methods return task completion, and the trip replace method returns a `TripReplacementStatus`. Trip referenced types now have empty partial declarations for compilation; their data contracts and persistence remain unfinished.

## Ownership

Users/Accommodations: Christel. Transport/Attractions: Artiom. Trips/Settings: James.


## Implemented service repositories

Attractions owns its EF context, mappings and migration history. Accommodations owns `AccommodationsDbContext`, its mapping, initial migration and visibility-scoped repository. Transport owns `TransportDbContext`, `EfTransportModeRepository`, `EfRoutePointRepository` and the initial Transport migration. All use PostgreSQL/Npgsql. Accommodation rows store their public UUID directly as the primary key with owner/visibility and coordinate constraints. Transport's dedicated tables store internal app-issued bigint keys and unique public UUIDs, enforce supported mode/type and coordinate constraints, and return detached domain values. Seeds preserve the existing sample public identities and cover all six modes, including bike. SourceId is unverified metadata with no foreign key. See [Transport startup, allocation limits and relational testing](transport-service.md).

Historical in-memory repositories in `TravelTracker.Data` remain unused by runnable hosts. Trip domain tests live in `tests/TravelTracker.Trips.Domain.Tests`. They do not represent production persistence.

## Private ticket-import originals (#109)

`TravelTracker.Trips.Data/TicketImports` implements owner-and-trip-scoped temporary storage in bounded server memory, separate from PostgreSQL trip persistence. It retains at most five 10 MiB PDFs per validated issuer/subject, 100 MiB of original bytes and 1,000 documents per process, for at most 15 minutes. Random import identifiers do not replace owner checks. Reads return copies; deletion, expiry and disposal clear retained bytes. There are no ticket tables, temporary disk files, public storage objects or migrations for this feature. Restarts discard originals; multiple instances require session affinity. See [ticket-import lifecycle and limitations](ticket-import.md).

## Planned trip-point and route persistence

The [relationship design](trip-points-and-routes.md) separates reusable locations and transport entries from scheduled journeys and ordered trip occurrences. Scheduled routes with start/end point references and separate stop occurrences remain future work. Stops need their own arrival/departure data because the same physical point can occur on many journeys. Today the Trips store commits each itinerary and its leg snapshots atomically.
