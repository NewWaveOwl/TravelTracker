# Milestone 5 live Azure demo script

Slot: 15 minutes, with 8 to 10 minutes of slides, 5 to 7 minutes of demo and the
rest for questions. The demo runs against the deployed Azure Container Apps, not
the local machine.

`FRONTEND` is `https://traveltracker-frontend.politebush-89a65c90.canadacentral.azurecontainerapps.io`.

## Presenters

| Presenter | Owns in the demo | Can explain |
| --- | --- | --- |
| Artiom | steps 1 and 2, resource list and health | AppHost, Aspire publish, images, registry, managed identity, teardown |
| Christel | steps 5 and 6, authorization failure and sign-out | service split, bearer validation, internal ingress, least privilege |
| Jimmy | steps 3 and 4, sign-in and the cross-service journey | Users, Trips and Settings boundaries, tests and CI, scaling trade-offs |

Every member can run the deployment (`dotnet run --file deploy/azure/DeployDemo.cs -- --aspire-deploy`, see
[azure-demo-deployment.md](../azure-demo-deployment.md)) and explain the others'
steps if a presenter is unavailable.

## Before starting

- Fresh browser profile, window at 100% zoom, only the demo tab open.
- A terminal already signed in with `az login`, subscription `Azure for Students`,
  zoomed so the table is readable. Clear the history so no earlier command shows.
- A demo traveller account created for the presentation, with no real personal data.
  Credentials live in a password manager and are pasted, never typed on screen.
- Warm the apps: open `$FRONTEND/ready` and load History once, so the six APIs
  have no cold start (each keeps one replica warm).
- Close mail, chat and unrelated tabs, and turn off notifications.
- Never show the Azure subscription identifier, tokens or the portal's account
  menu. Use `-o table` output only, and do not run `az account show`.

## Steps

| # | Presenter | Action | Expected result | Time |
| --- | --- | --- | --- | --- |
| 1 | Artiom | `az resource list --resource-group rg-traveltracker-demo -o table` | Seven Container Apps, the `traveltracker-standard` environment, the Standard registry and the `traveltracker-image-pull` identity, all in Canada Central | 1 min |
| 2 | Artiom | `curl -sS -w " HTTP %{http_code}\n" $FRONTEND/ready`, then `az containerapp list --resource-group rg-traveltracker-demo --query "[].{app:name,state:properties.runningStatus,ingress:properties.configuration.ingress.external}" -o table` | `HTTP 200`; every app Running; `ingress` is `true` only for the frontend | 1 min |
| 3 | Jimmy | Open `$FRONTEND` in the fresh profile and sign in with the demo traveller | Verified HTTPS padlock, redirect to the account page, profile loads (Users) | 1 min |
| 4 | Jimmy | Open Settings, then History, then create a trip with one attraction and save it | Settings load (Settings service), History lists trips (Trips), the new trip saves and its itinerary shows the attraction (Trips calls Attractions and Users) | 2 min |
| 5 | Christel | In a private window open `$FRONTEND/account`; in the terminal run `curl -sS -o /dev/null -w "%{http_code}\n" https://traveltracker-users.politebush-89a65c90.canadacentral.azurecontainerapps.io/ready` | The private window shows "Sign in to view your profile" and no data; the direct API address returns `404` because the APIs have internal ingress only | 1 min |
| 6 | Christel | Sign out in the main window and press Back | The account page asks for sign-in again; the session no longer reads profile data | 30 s |

Total about 6 minutes 30 seconds. If time is short, drop step 6 first, then the
Settings part of step 4.

## Expected failure to explain in step 5

The frontend and each API validate the bearer token and its scope on every request.
The six APIs are not reachable from the internet at all, so a client cannot skip the
frontend or the Users service. A signed-out visitor receives the sign-in page with
`cache-control: no-store`.

## Fallback

Record one successful pass of steps 1 to 6 against Azure (about 7 minutes, screen
and terminal only, no audio needed) and save it as `milestone-5-azure-demo.mp4`.
Store a copy on a device other than the demo machine, such as a phone or a USB
drive, and record that device and path in the table below. If a live step fails
after one retry, say so, play only the matching segment from the recording and
continue live from the next step. Segment start times are noted in the table.

| Item | Value |
| --- | --- |
| Recording file | `milestone-5-azure-demo.mp4` |
| Stored on | to be filled in after the recording |
| Segment start times | step 1, 2, 3, 4, 5, 6 |
| Segment used in class | none |

## Rehearsal log

Rehearse the full sequence from a fresh browser profile against Azure with each
presenter driving their own steps. Record the date, the elapsed time and any
step that needed a retry.

| Date | Elapsed | Retries | Notes |
| --- | --- | --- | --- |
| to be filled in | | | |

## After the demo

Sign out of every shared session, close the terminal and delete the clipboard
history. Keep the deployment for one week, then follow the teardown steps in
[azure-demo-deployment.md](../azure-demo-deployment.md#post-demo-teardown).
