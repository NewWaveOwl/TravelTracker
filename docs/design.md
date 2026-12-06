# Design

## 1. Purpose and scope

TravelTracker puts a traveller's journeys, accommodation stays and attraction visits into one itinerary. Travellers plan a trip, see it on a map next to a day-by-day list, and revisit past trips in a history.

This document says what the product does and how it is organized. It leaves technology choices to implementation.

The release labels below describe the product roadmap. The current app runs six independent service APIs and a Blazor frontend, including owner-scoped trip create, read, history and replacement. Capabilities marked later or planned below remain roadmap work; the [Trips service contract](trips-service.md) describes its implemented slice.

**Goals**

- Plan a complete trip by hand, with no outside service required.
- Keep the map and the itinerary list in sync.
- Keep every traveller's data private.
- Let each backend service run and be demonstrated on its own.

**Not in scope (later):** live tracking, real-time transit, booking or payment, shared trips, offline maps, airports and stations as trip endpoints, commercial ratings.

**Releases**

| Release | What the traveller gets |
| --- | --- |
| M1 Foundation | Six services running independently with sample data |
| M2 Core app | Accounts, places, trip planning, map, history, editing, deletion, settings, admin tools |
| M3 Planning help | Free-time summary, nearby suggestions, ticket import with review, timeline editing |

M2 must work fully without any outside service. M3 extras never block M1 or M2.

## 2. System overview

Persistence technology decision (repository owner, 2026-10-28): PostgreSQL with EF Core/Npgsql. All six services own their PostgreSQL persistence. See the [deployment diagram and boundary rationale](service-boundaries.md). See [Data](data.md) for the selected provider and implementation status.

The planned backend has six logical services. Each is intended to own its data and communicate through public interfaces. Attractions now has independent Api/Data/Domain projects with PostgreSQL on port 5104; the remaining host serves Transport entries and Route Points on 5105. Collaborators' original models and interface contracts are retained. The table records ownership and planned responsibilities; it does not imply all six services run today.

| Service | Owner | Responsibility |
| --- | --- | --- |
| Users | Christel | Sign-in, profiles, roles, account status, admin audit |
| Accommodations | Christel | Lodging places |
| Transport | Artiom | Transport entries: car, bus, train, pedestrian, bike, plane; typed route points; scheduled journeys are future work |
| Attractions | Artiom | Attraction places; later opening hours |
| Trips | James | Itineraries, history, map data, time calculations; later ticket import |
| Settings | James | User preferences |

**Saving a trip.** The whole itinerary is saved as one unit. The app checks the user, confirms every place and transport mode used, applies the trip rules, and keeps its own copy of each place's name and location. If anything fails, nothing is saved.

**When something is down.** The user gets a clear message and the form keeps what they typed. Saved trips stay readable even if the place catalogues are unavailable. Sign-in is always checked live, so if Users is down, protected actions wait rather than trusting stale permissions.

## 3. Accounts and access

TravelTracker has built-in username and password accounts. The Users service checks passwords against its own PostgreSQL database and issues signed access tokens. The Blazor server forwards those tokens to the APIs, which verify them with the configured public keys. Travellers can recover built-in accounts with a previously generated one-use code. The Users service also keeps profiles, roles, account standing and audit history. See [API authentication](authentication.md).

Every account is a traveller or an administrator, and is active, banned or deactivated.

| Who | Can do |
| --- | --- |
| Visitor | Register and sign in |
| Active traveller | Manage own profile, settings, trips and private places; use the shared catalogue |
| Banned traveller | View own data and sign out; change nothing |
| Deactivated or deleted | Nothing |
| Administrator | Manage accounts and the shared catalogue; cannot see other people's private trips |

- **Privacy.** Another person's private item looks like it does not exist. Something you can see but not change is refused as forbidden.
- **Sessions.** Signing out ends the current frontend session. Previously issued access tokens expire on their original schedule, including after a password change. Protected operations check the account's live standing where required by their API contract.
- **Admin safeguards.** Every status change needs a written reason and leaves a permanent audit entry. The last active administrator cannot be disabled or deleted.
- **Deletion.** Deleted accounts and trips vanish immediately. Their data is cleaned up in each service afterwards, with progress visible to administrators, and removed for good after a grace period.

## 4. Main concepts

| Concept | Meaning |
| --- | --- |
| Account | A person, with role, status and contact details |
| Accommodation | A place to stay: name, location, shared or private |
| Attraction | A place to visit: like an accommodation, plus a typical visit length and category |
| Transport mode | How a journey is made |
| Transport entry | A named catalogue entry with a supported mode code and optional description |
| Route point | A reusable accommodation, attraction or transport-stop location snapshot |
| Trip point | One ordered occurrence of a route point in a trip; the same location may be used more than once |
| Scheduled transport route | One transport entry travelling between route points at supplied departure/arrival times, with preparation and optional intermediate stop timings |
| Trip | A named, dated plan in a chosen time zone; it may have no stops, one stop, or connected journeys |
| Leg | One ordered trip journey selecting a scheduled transport route between trip-point occurrences |
| Stay | A booking at an accommodation, with check-in and check-out |
| Visit | Time spent at an attraction |
| Time block (M3) | A period the traveller marks as rest or unavailable |
| Settings | Theme, default map view, preferred transport, time zone; later interests and available hours |

- **Places** are private to their creator by default. Sharing a trip’s places from History publishes the owner’s selected itinerary locations to the shared catalogue. Administrators can also create shared catalogue locations directly. Travellers can add their own places while planning. A place that should no longer be chosen is archived, never deleted, so old trips keep working.
- **Saved copies.** A trip keeps its own copy of each place's name and location. Editing the catalogue never moves an old trip's markers.
- **Trip status** (upcoming, current, past) is worked out from the trip's dates when viewed. It reflects the plan, not proof the traveller went.
- **Concurrent edits.** If two people or two tabs change the same record, the later save is refused and the user can reload or review their changes rather than overwriting.

**Local service demonstration.** Independent Attractions exposes create/detail/list/search/PATCH on 5104 with PostgreSQL, private/shared ownership and live Users access checks. Accommodations exposes create/detail/list/name search on 5106 with PostgreSQL, private/shared ownership and live Users checks. Transport entries and Route Points run independently on 5105 with PostgreSQL. Each host has Development Swagger and public GUID DTOs. See [Attractions startup and access boundaries](attractions-service.md) and [Accommodations startup and access rules](accommodations-service.md). [Trips](trips-service.md) runs on 5108 with atomic itinerary saves, ordered stop snapshots and owner-scoped reads and replacements; [Settings](settings-service.md) runs on 5107. Route-point source IDs are optional unverified metadata. Schedules, boarding/dwell calculations, stays, visits and attraction suggestions remain future work.

**Trip-point and route relationship.** A route point stores a reusable location. A trip point represents one use of that location in an itinerary. A transport entry stores the mode, name and description; a future scheduled route adds the start/end points, departure/arrival, preparation and ordered intermediate stops. Current trip legs use direct journeys and retain snapshots. Any supported place type can be a trip's start, destination or only stop. The [relationship diagram and timing design](trip-points-and-routes.md) explain the planned scheduling integration.

## 5. Trip rules

The app saves the traveller's plan without prescribing which kinds of places they must visit (#105):

- **Minimal saved plan.** A nonblank name, recognized time zone, valid start/end with end at or after start, and an itinerary list are required. An empty itinerary or one catalogue-backed stop is valid. A single stop needs no invented journey, transport, visit or time. Unsaved browser drafts may still be incomplete; service saves enforce these basics.
- **Places are the traveller's choice.** Accommodation, attraction and transport-stop categories identify the owning catalogue; none is required. The plan can start or end at any supported type and needs no attraction or visit.
- **Round trip is intent.** The one-way/round-trip choice is stored as entered. Saving never demands a return leg, inserts one, or changes the selected flag.
- **Journeys form a connected chain.** When there are legs, every leg starts where the previous one ended. Two or more stops require connecting legs; unfinished disconnected maps can remain browser drafts.
- **Time flows forward.** Journeys happen in order, each takes some time, and the traveller cannot be on two journeys at once.
- **Visits fit the journey.** A visit happens at a place the traveller has actually reached, before they leave it, and never at the same time as another visit or a journey.
- **Stays are bookings.** A hotel booking can span the time the traveller is out travelling or sightseeing, so it never conflicts with them.
- **Everything stays inside the trip's dates.** Supplied journey times must have offsets valid for the chosen zone. Trip boundaries keep their entered offsets, including existing plans saved with UTC boundaries. The app may offer to extend the trip but never changes the dates on its own.
- **Places keep their meaning.** The app never silently reconnects, reorders or corrects the user's choices; it points out the problem and lets the user fix it.
- **Times are local to the trip.** Users enter times in the trip's time zone, and the app asks for clarification when a local time is ambiguous or impossible.

Every problem is reported next to the field that caused it.

The [save contract](trips-service.md#minimal-draft-and-save-fields-105) defines empty/single-stop requests, compatibility with existing leg payloads, and the checks retained for coordinates, account access and atomic persistence.

**Free time (M3).** Free time is the part of the traveller's available hours (adjustable per trip, with a sensible daily default) that is not taken up by travel, visits or time blocks the traveller has marked. A hotel booking does not count as busy, because otherwise nothing could be suggested while the traveller is at their hotel. The trip summary shows total free time and the individual free windows, explains which hours were counted, and shows "not enough information" for drafts that lack times.

**Nearby suggestions (M3).** From a free window the traveller picks a start place, transport mode and interests. The app lists attractions that fit: travel out, the visit, travel onward and a small buffer must all fit inside the window. Each suggestion explains why it fits. Attractions with unknown opening hours appear separately and are never labelled "open". Travel times are marked as estimates. Nothing is added automatically; the traveller reviews and saves through the normal editor.

## 6. Capabilities

What each part of the system lets people create, read, update and delete.

| Resource | Create | Read | Update | Delete | Who |
| --- | --- | --- | --- | --- | --- |
| Accounts | Register | Profile; admin search | Profile, password, status (admin) | Admin, audited | Self or admin |
| Session | Sign in | Current session |     | Sign out | Everyone |
| Accommodations | Add place | Search, view | Edit, archive | Archive only | Travellers (private), admin (shared) |
| Attractions | Add place | Search, view | Edit, archive | Archive only | Same as accommodations |
| Transport modes | Preloaded | List, view | Preloaded | None | Signed in |
| Settings | First save | View | Replace | None | Self |
| Trips | Create whole trip | List with filters, view | Rename, edit notes, replace itinerary | Delete | Owner |
| Map data |     | Points and route lines for a trip |     |     | Owner |
| Summary (M3) |     | Days, elapsed time, free time |     |     | Owner |
| Suggestions (M3) |     | Attractions that fit a window (changes nothing) |     |     | Owner |
| Ticket imports (M3) | Upload | Status and proposed fields | Confirm reviewed fields | Cancel | Owner |

## 7. User interface

**Navigation.** Map, Trip, History and User. Trip offers Create new and Open saved in the same workspace; creating a replacement handles unsaved work first. Existing `/new-trip`, `/map/{id}` and `/trips/{id}` links remain valid. Settings sits under User, and Admin appears only for administrators. Direct links obey the same permissions as menus.

**Map screen.** A large map with floating itinerary, tool and detail panels. Events show times, place, type and transport. Choosing a list item highlights its marker and vice versa. Markers are numbered with a legend, and each segment shows the transport icon, mode and duration. Straight lines are labelled approximate and never suggest a real road or flight path. Map controls and a text itinerary remain available. On phones, the floating panels start collapsed to their box icons. If the map cannot load, the list and details keep working.

**Locations.** Place forms show the street address prominently and the selected coordinates underneath in smaller gray text. Ordinary planning uses an explicit address search or interactive map selection followed by confirmation. Numeric controls are optional adjustments in closed Advanced details. Unknown addresses keep their map position unselected until the traveller chooses it; existing saved coordinates stay intact. Addresses remain editable and optional, and a missing address is shown honestly.

**Address help and route previews.** The shared RNDTransit backend supplies optional
Public Nominatim address suggestions and chosen-endpoint OTP routes. Address search
is submitted explicitly; marker placement/completed moves can request an editable
suggestion. An in-field spinner shows queued/in-progress lookup. No suggestion saves
automatically or overwrites a later manual edit. Route previews distinguish estimated,
scheduled and realtime timing and preserve manually entered times. See the
[implemented contract and provider rules](public-nominatim-integration.md).

**Trip editor.** The canonical screen family uses Basics, Itinerary and Review. Additional stays and visits remain planned capabilities where the current contracts do not implement them.

- In the Map/Trip workspace, **Trip duration** uses one calendar to choose a beginning day and an ending day, including both full days in the trip's time zone. Connection times stay separately editable. Existing saved trip timestamps are preserved until the date range is changed.
- Map View panel box icons toggle collapse/expand on a single click. Double-click, double-tap or Home restores the panel's original position and expands it without clearing edits. Dragging the header or icon moves a panel; arrow keys provide a keyboard alternative. New trip and Save trip stay at the top right. The Trip tab has no movement controls. Recenter returns to the first trip stop, or the initial map position for an empty trip.
- The traveller can explicitly add a return leg. A round-trip choice alone never inserts a place, reorders a route or invents times.
- Place search shows shared and private places, with Add Place when nothing matches.
- Legs can be added, removed and reordered (with a keyboard alternative to dragging). A broken connection is impossible by construction, because each leg's departure is the previous leg's destination. Reordering shows the resulting chain and highlights time clashes but never fixes them silently.
- Errors appear next to each field and in a summary that jumps to the first problem.
- **Save trip (#119)** stays prominent in the Map and Trip workspaces on desktop and mobile, including the step-by-step form. Ctrl+S and Cmd+S invoke the same save action while the editor is active; other pages keep the browser shortcut. Saving, saved and failure feedback stays visible beside the action. The same action resolves new catalogue entries before submitting the trip.
- Saving works only when the form is valid, cannot be double-submitted, and moves on only after the save is confirmed.
- If saving fails, nothing typed is lost. Unsaved work is kept only in memory, so leaving the editor asks first.

**Future tutorial.** Include the existing Map View quality prompt as a first-use step. Show it only until this browser has a preference. Confirming Automatic completes the step, and a preference saved from Settings also counts as completion. The traveller can change quality later from Map View or Settings.

**Other screens**

- **Trip details:** status, dates, legs, stays, visits and notes, with Edit, View on Map and Delete (with confirmation). A current-trip panel highlights the active or next planned event, based on the plan, not location.
- **History:** readable trip names, date ranges, planned status and an explicit Open trip action. Past trips appear first, newest on top; local search, overlapping date range, status, ordering and paging apply to the owner's saved summaries. Expanding a trip shows its itinerary and time zone. Owners can override the date-derived status and publish the places on that trip to the global catalogue. The same browser appears under Trip → Open saved. Empty history, no matching filters, loading and failed reads have distinct states. Later, several trips can be shown together on the map.
- **User and Settings:** profile and password are separate forms; settings cover theme, default map view, preferred transport and time zone.
- **Admin:** search accounts, change status with a reason, and see audit and cleanup progress. Nothing shows success until it is confirmed.
- Banned users see a read-only notice and no editing controls.

**Look and feel.** The [current canonical UI reference](milestone-4/canonical-ui-alignment.md) uses forest navigation and primary actions, a warm sand background, white cards and peach selection. Warm yellow identifies invalid user input; red identifies API/network/save failures and destructive actions. Aldrich headings and actions pair with Atkinson Hyperlegible content. Text is easy to read at any size, controls are comfortable to tap, and keyboard focus stays visible. WCAG 2.2 AA accessibility and a complete dark palette remain design goals; theme preferences do not imply that a dark palette is implemented. Every feedback state includes explicit text, with recovery actions where available.

## 8. Ticket import (M3)

Travellers can upload a ticket or booking (PDF or image) to pre-fill a draft: Upload, Validate, Extract, Review, Confirm, then save through the normal editor.

**Implemented PDF slice (#109).** Saved-trip details offer **Tickets & bookings → Import tickets**. The upload, extracting, editable review, reviewed-draft and failure screens follow Figma 02.8–02.12. This slice accepts text-bearing PDFs up to 10 MiB and 10 pages; originals are private, held in server memory for at most 15 minutes, and discarded on restart. No trip is saved or changed by extraction or finishing draft review. Permanent attachments, itinerary insertion and pasted-text input remain with #122/#110; images and OCR remain future work. See the [supported fields, access rules, limits and verification](ticket-import.md).

- Extraction only proposes values. The traveller sees the original beside the extracted fields, with missing or uncertain ones flagged, and confirms before anything reaches an itinerary.
- Unknown fields stay empty; nothing is guessed.
- Airports and stations are only ticket details in this version. The traveller picks the matching accommodation or attraction.
- A failed extraction never touches an existing trip, and manual review is always possible.
- Files are private to their owner and can be attached to a leg, stay or visit. Extraction runs entirely on the team's own systems; tickets never go to outside services.

## 9. Outside data and services

Everything the product relies on must be free for its intended use: no trials, no payment details, no surprise charges. If a free quota runs out, the feature turns off or falls back to local data. Manual entry never depends on an outside lookup.

| Need | Approach | If unavailable |
| --- | --- | --- |
| Cities and countries | Open dataset, searched locally | Type the location |
| Airport codes | Open dataset, searched locally | Choose or enter manually |
| Hotels and attractions | Regional open map data imported into the catalogues; optional public lookup, off by default | Search local data or drop a pin |
| Base map | Open map tiles with visible credit | List and details still work |
| Typed street addresses | Explicit searches through the shared backend and Public Nominatim, with OpenStreetMap attribution | Enter an address or place a pin manually |
| Route estimates | Optional self-hosted routing | Use entered times; show "estimate unavailable" |
| Ticket reading | Text and image recognition done locally | Manual review |
| Ratings | None | "No rating available" |

Principles: outside results are candidates the user confirms, never automatic saves; a city center is never used as a hotel position; a straight-line distance is never presented as a journey time; missing data shows as unknown, not guessed. Commercial rating services are excluded because they need billing, and reviews are never copied or scraped.
