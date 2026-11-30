# Milestone 4, Part 2 — NoteGarden peer review

- Reviewing team: TravelTracker. Assigned reviewer: Artiom Sova (NewWaveOwl), Team A, [TravelTracker #144](https://github.com/NewWaveOwl/TravelTracker/issues/144).
- Reviewed repository: [NoteGarden in Azure DevOps](https://dev.azure.com/2477548/2477548/_git/NoteGarden).
- Reviewed branch and commit: [`feature/milestone-4-security` at `555c9cbf9d36b2b0e5d13f5dfea64a0548ffdaa3`](https://dev.azure.com/2477548/2477548/_git/NoteGarden/commit/555c9cbf9d36b2b0e5d13f5dfea64a0548ffdaa3).
- The local run used integration commit `940dc0de3437e4ba8315de6f421d51f8b8def801`. Git reports the same tree, `354e529d83de07cb9af6362654a00385df71edce`, for both commits.
- Procedure: [Course Milestone 4, Part 2](https://gabriellarco-jac.github.io/420-5W6-website/docs/project/milestone-4-part-2/). The read-only Code Review agent supplied candidates. The source and test evidence below were checked separately. No changes were committed or pushed to NoteGarden.

## Startup and evidence

Read NoteGarden’s `Docs/RunningLocally.md`, `Docs/Architecture/StartupGuide.md`, architecture notes and the `Docs/Milestone4/` threat model, configuration audit, submission index, cross-device journey and session lifecycle. The startup guide specifies `dotnet run --project src/NoteGarden.AppHost` with Docker Desktop. The `docker` command was unavailable on the review machine, so the documented Docker-backed run was unavailable. `dotnet build src/NoteGarden.AppHost` passed with zero warnings and errors, and `npm ci --no-audit --no-fund` installed the client dependencies.

For the local runtime check, the eight APIs ran directly against separate local SQL Server databases with standalone Keycloak and the Vite proxy. All eight proxied health endpoints returned HTTP 200. Keycloak authorization-code sign-in with PKCE and proxied User, Plant and Garden requests returned HTTP 200. This run did not repeat the full .NET suite or the live cross-device picture and session-lifecycle procedures. The project’s automated evidence and its stated limitations were reviewed separately.

## Findings and decisions

| ID | Area and severity | Observation and evidence | Decision |
| --- | --- | --- | --- |
| NG-1 | Authentication onboarding, P2 | The signed-out app offers **Sign in**. The configured Keycloak form offers existing-credential sign-in with no registration instructions. See `src/NoteGarden.Client/src/components/AccountBar.tsx` and `src/NoteGarden.AppHost/Realms/notegarden-realm.json` (`registrationAllowed: false`). The sign-in form was also checked in the local runtime. | Filed in [Azure Boards #69](https://dev.azure.com/2477548/2477548/_workitems/edit/69) at Artiom’s direction. The title search found an existing completed sign-in implementation item (#44) and no duplicate of this onboarding issue. |
| NG-2 | List behavior, P2 | On **Plants in a garden**, load a valid garden ID, then submit the same ID again. The rendered client showed **Loading records…** and kept the fetch count at one. `src/NoteGarden.Client/src/pages/ListPage.tsx` clears the rows and sets the same scope without changing the load-effect dependencies. The check used a successful empty response. | Filed in [Azure Boards #70](https://dev.azure.com/2477548/2477548/_workitems/edit/70) at Artiom’s direction. The title search found no duplicate. |
| NG-3 | Authentication and tests, candidate | A question about the documented JWT expiry boundary and test coverage remains under review. | Human confirmation pending. |

TravelTracker reviewer **Artiom Sova** reported personally checking NoteGarden issues #69 and #70 on November 29, 2026, at 8:00 p.m. and 8:30 p.m. Toronto time. The two times are recorded together. Azure Boards attributes both items to **Sova, Artem**.

Both issues were updated and verified in Azure Boards at revision 2. Their descriptions now identify TravelTracker as the reviewing team and include P2 severity, the affected area, Milestone 4 links, and acceptance criteria.

### Rejected candidates

- **Missing JWT validation categories.** The shared JWT fixtures and per-service JWT tests cover signature, issuer, audience and expiry failures. NG-3 concerns the tested expiry boundary.
- **Caller-controlled profile identity.** `UsersController.GetCurrent` and the profile picture controller derive identity from the validated `sub`; picture routes are self-scoped. The ownership tests cover a second subject and attempted by-ID access.
- **Missing picture upload or cross-device coverage.** `ProfilePictureControllerTests`, `ProfilePictureAuthTests`, `ImageSignatureTests` and `CrossDeviceProfilePictureJourneyTests` cover format and size gates, authentication and ownership, fresh tokens for a second device, and authenticated retrieval of the stored bytes. The live browser journey remains separately documented.
- **Committed production credentials.** The reviewed startup path injects database and identity configuration through Aspire. The tracked client example contains loopback endpoints and a public client ID. The configuration audit documents the scope of the repository’s own scan.
- **Layering violations based on layout.** The reviewed Domain project references and controller/client paths preserve the Domain, Data and HTTP boundaries. Folder and naming differences alone do not establish a violation.
- **Unbounded editing by a review agent.** The reviewed note on agent scope and the Code Review agent’s read-only role did not substantiate the candidate. No general claim about unrelated agent workflows is made.

## TravelTracker guidance

No skill or agent was changed for NG-1 and NG-2. TravelTracker’s existing Project Review procedure covers incorrect behavior and evidence-based reproduction. Neither finding currently establishes a missing repeatable security check in TravelTracker. The JWT expiry candidate remains under review.

## Feedback received from Xavier Mohammed

Xavier (`PolaricksX`) reviewed TravelTracker. The following are incoming issues, separate from the NoteGarden findings Artiom filed.

| GitHub issue | Area | Reported finding |
| --- | --- | --- |
| [TravelTracker #152](https://github.com/NewWaveOwl/TravelTracker/issues/152) | Authentication, P2 | Update the historical plan’s bearer-provider compatibility statement. |
| [TravelTracker #153](https://github.com/NewWaveOwl/TravelTracker/issues/153) | Security evidence, P2 | Supplement older evidence with the current role-gated administrator scope behavior. |
| [TravelTracker #155](https://github.com/NewWaveOwl/TravelTracker/issues/155) | Configuration, P3 | Move tracked local database connection strings to untracked settings. |

[Open TravelTracker issues filed by Xavier](https://github.com/NewWaveOwl/TravelTracker/issues?q=is%3Aissue+state%3Aopen+author%3APolaricksX)

## Submission status

TravelTracker’s review branch is `feature/milestone-4-part-2-review`. The previous [setup PR #150](https://github.com/NewWaveOwl/TravelTracker/pull/150) was merged into `milestone_4` and covers the review framework only. Artiom selected GitHub for the TravelTracker submission PR. The original assignment specifies Azure DevOps.
