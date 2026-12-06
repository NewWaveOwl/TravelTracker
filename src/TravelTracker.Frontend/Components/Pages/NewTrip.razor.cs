using System.Globalization;
using TravelTracker.Frontend.Features.TicketImports;
using TravelTracker.Frontend.Auth;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.JSInterop;
using TravelTracker.Frontend.Api;
using TravelTracker.Frontend.Api.Accommodations;
using TravelTracker.Frontend.Api.Transport;
using TravelTracker.Frontend.Api.Trips;
using TravelTracker.Frontend.Components.Shared;
using TravelTracker.Frontend.Components.Trips;
using TravelTracker.Frontend.Features.Trips;
using TravelTracker.Frontend.Services;

namespace TravelTracker.Frontend.Components.Pages;

/** Coordinates the two editing views, review and the authenticated Trips contract. */
public partial class NewTrip : IAsyncDisposable
{
    enum MapTool
    {
        Markers,
        Transport,
    }

    const int UndoLimit = 10;
    static readonly (string Code, string Label)[] Markers =
        [("transport_stop", "Stop"), ("attraction", "Attraction"), ("accommodation", "Accommodation")];

    static readonly (string Code, string Label)[] Modes =
        [("pedestrian", "Walk"), ("bike", "Bike"), ("car", "Car"), ("bus", "Bus"), ("train", "Train"), ("plane", "Plane")];

    [Inject] NavigationManager Navigation { get; set; } = default!;
    [Inject] TripsClient Trips { get; set; } = default!;
    [Inject] TripPlacesClient PlaceCatalogue { get; set; } = default!;
    [Inject] TransportClient Transport { get; set; } = default!;
    [Inject] IJSRuntime JavaScript { get; set; } = default!;
    [Inject] MapQualityPreference MapQualityPreferences { get; set; } = default!;
    [Inject] IServiceProvider Services { get; set; } = default!;
    [Inject] AuthenticationStateProvider Authentication { get; set; } = default!;
    [Inject] ILogger<NewTrip> Logger { get; set; } = default!;
    [Parameter] public Guid? TripId { get; set; }
    [CascadingParameter] Microsoft.AspNetCore.Components.RouteData? ActiveRoute { get; set; }

    readonly CancellationTokenSource closed = new();
    bool disposed;
    readonly List<Action> undoHistory = [];
    readonly Dictionary<TripPlaceDto, HashSet<Guid>> pendingPlaceCreates = [];
    HashSet<string>? availableModeCodes;
    ElementReference plannerElement;
    Task<IJSObjectReference?>? editorShortcuts;
    DotNetObjectReference<NewTrip>? editorReference;
    int? focusReorderedStop;
    TripPlannerDraft draft = new();
    string mapQuality = MapQuality.Automatic;
    bool needsMapQualityChoice;
    bool mapQualitySaveFailed;
    IReadOnlyList<TripPlaceDto> places = [];
    IReadOnlyList<string> errors = [];
    int selected = -1;
    bool connectionSelected;

    bool showMap;
    bool browseAccommodations;
    bool browseSaved;
    bool stopsStep;
    long editorRevealVersion;
    IReadOnlyList<string> observedEditorErrors = [];
    string? observedEditorNotice;
    bool observedEditorReview;
    bool savedReview;
    MapTool? mapTool;
    (string Code, string Label)? pendingMode;
    int? connectionFrom;
    int insertAfter;
    bool review;
    bool busy;
    bool savingTrip;
    bool openingRoute;
    string editorPath = "new-trip";
    bool savingCatalogue;
    bool dirty;
    bool searched;
    bool placing;
    TripPlannerDraft.Stop? editingMarker;
    bool editingStopDetails;
    int markerNumber;
    bool actionFailed;
    string? observedPath;
    Guid? routeId;
    int routeVersion;
    Guid? pendingOpen;
    string? notice;
    string? browserDraftNotice;
    (string Prefix, BrowserDraft Snapshot)? newBrowserDraft;
    readonly HashSet<TripPlaceDto> restoredPlaces = [];
    string? markerType;
    string searchValue = "";
    string placeName = "";
    string placeAddress = "";
    int reverseAddressVersion;
    int addressLookupSequence;
    string openValue = "";
    decimal? latitude;
    decimal? longitude;

    TripPlannerDraft.Leg? CurrentLeg => selected > 0 && selected < draft.Stops.Count ? draft.LegTo(selected) : null;
    Guid? SelectedAccommodationId => selected >= 0 && selected < draft.Stops.Count &&
        draft.Stops[selected].Place is { Type: "accommodation" } place ? place.PlaceId : null;
    (decimal Lat, decimal Lon)? PickedCoordinates => latitude is { } lat && longitude is { } lon ? (lat, lon) : null;

    static string Pressed(bool active) => active ? "true" : "false";

    bool MapVisible => showMap;
    bool CanReorderStops => !review && !busy && draft.Stops.Count > 1;
    string TripTitle => string.IsNullOrWhiteSpace(draft.Name) ? "Untitled trip" : draft.Name;
    bool CanUndo => !busy && undoHistory.Count > 0;
    bool HasUnsavedWork => dirty || HasUnconfirmedMarkerChanges;
    bool HasUnconfirmedMarkerChanges => editingMarker is { } marker
        ? placeName != marker.Place.Name || placeAddress != marker.Place.Address || latitude != marker.Place.Lat || longitude != marker.Place.Lon
        : placing && (placeName.Length > 0 || placeAddress.Length > 0 || latitude is not null || longitude is not null);
    TripDiscardDialog confirmationDialog = default!;


    bool HasPendingCatalogueEntries => HasPendingModes || draft.Stops.Any(stop => stop.Place.PlaceId == Guid.Empty);
    bool HasPendingModes =>
        Enumerable.Range(1, Math.Max(0, draft.Stops.Count - 1)).Select(draft.LegTo)
            .Any(leg => leg.Mode?.TransportModeId == Guid.Empty);
    string ConnectionHint => pendingMode is null ? "Choose a mode, then select a connection or its two stops."
        : connectionFrom is { } from ? $"From {draft.Stops[from].Place.Name}. Select any other stop as the destination."
        : "Select an existing connection to change its transport, or select the starting stop.";

    (string Code, string Label)[] MapLegs => Enumerable.Range(1, Math.Max(0, draft.Stops.Count - 1)).Select(index =>
    {
        var leg = draft.LegTo(index);
        if (leg.Mode is not { } mode) return (string.Empty, string.Empty);
        return (mode.Code, DisplayedDuration(leg) is { } minutes
            ? $"{mode.Name} · {DurationLabel(minutes)}"
            : mode.Name);
    }).ToArray();

    string Icon(string code) => Assets[$"assets/trip-map/{code}.svg"];

    /**
     * Opens a connection and moves focus to the duration field for keyboard activation.
     * @param activation The destination index and whether the activation came from the keyboard.
     */
    void EditConnection((int Destination, bool FromKeyboard) activation)
    {
        var (destination, fromKeyboard) = activation;
        if (busy || review || destination <= 0 || destination >= draft.Stops.Count)
            return;

        var replacement = pendingMode;
        ShowStops();
        selected = destination;
        connectionSelected = true;
        if (replacement is { } mode) SelectMode(mode);
        focusDuration = fromKeyboard;
    }

    ElementReference durationHoursInput;
    ElementReference stopNameInput, savedStopSearchInput;
    bool focusDuration;
    bool focusStopDetails;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var needsAttention = errors.Count > 0 && !ReferenceEquals(errors, observedEditorErrors)
            || notice is not null && notice != observedEditorNotice || review && !observedEditorReview;
        observedEditorErrors = errors;
        observedEditorNotice = notice;
        observedEditorReview = review;
        if (showMap && needsAttention) { editorRevealVersion++; StateHasChanged(); }
        if (firstRender)
        {
            editorShortcuts = RegisterEditorShortcutsAsync();
            await LoadMapQualityAsync();
        }
        if (focusDuration)
        {
            focusDuration = false;
            await durationHoursInput.FocusAsync();
        }
        if (focusStopDetails)
        {
            focusStopDetails = false;
            await (markerType == "transport_stop" ? savedStopSearchInput : stopNameInput).FocusAsync();
        }
        if (firstRender)
            await editorShortcuts!;
        if (focusReorderedStop is { } position)
        {
            focusReorderedStop = null;
            if (editorShortcuts is not null && await editorShortcuts is { } registration)
                await registration.InvokeVoidAsync("focusStop", position);
        }
    }

    /** Restores the browser's map quality and checks whether to show the first-use prompt. */
    async Task LoadMapQualityAsync()
    {
        (mapQuality, needsMapQualityChoice) = await MapQualityPreferences.ReadAsync();
        StateHasChanged();
    }

    /**
     * Saves a quality choice and closes the first-use prompt when the browser accepts it.
     * @param choice Automatic, standard or low.
     * @return A task completing after the browser storage attempt.
     */
    async Task SaveMapQualityAsync(string choice)
    {
        mapQualitySaveFailed = !await MapQualityPreferences.SetAsync(choice);
        if (mapQualitySaveFailed) return;

        mapQuality = choice;
        needsMapQualityChoice = false;
    }

    /** @return The browser registration used to release editor interactions on navigation. */
    async Task<IJSObjectReference?> RegisterEditorShortcutsAsync()
    {
        try
        {
            await using var module = await JavaScript.InvokeAsync<IJSObjectReference>("import", "./Components/Pages/NewTrip.razor.js");
            if (module is null || disposed) return null;
            editorReference = DotNetObjectReference.Create(this);
            return await module.InvokeAsync<IJSObjectReference>("watchEditorShortcuts", plannerElement, editorReference);
        }
        catch (JSDisconnectedException)
        {
            Logger.LogInformation("Undo shortcut not registered because the browser connection closed");
            return null;
        }
        catch (JSException exception)
        {
            Logger.LogWarning("Undo shortcut could not be registered ({FailureType})", exception.GetType().Name);
            return null;
        }
    }

    static readonly string[] LocalDateTimeFormats = ["yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF"];

    static string DateTimeValue(DateTime? value) =>
        value?.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture) ?? "";

    static string OffsetValue(TimeSpan offset) => offset.ToString("c", CultureInfo.InvariantCulture);

    static string OffsetLabel(TimeSpan offset) =>
        $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture)}";

    /**
     * Records which occurrence of a repeated time the traveller chose.
     * @param change Selected option value from the offset picker.
     * @param time Local time associated with this picker.
     * @param options valid offsets for this local time.
     * @param previous Existing choice for undo and change detection.
     * @param apply Updates the associated draft field.
     */
    void SetOffset(ChangeEventArgs change, DateTime time, TimeSpan[] options,
        TripPlannerDraft.OffsetChoice? previous, Action<TripPlannerDraft.OffsetChoice?> apply)
    {
        if (TimeSpan.TryParseExact(change.Value?.ToString(), "c", CultureInfo.InvariantCulture, out var offset) &&
            options.Contains(offset))
            EditTripValue(previous, new TripPlannerDraft.OffsetChoice(time, draft.TimeZone.Trim(), offset), apply);
    }

    /**
     * Applies an inclusive day range as one undoable edit while retaining untouched saved instants.
     * @param range The beginning and ending calendar dates in the trip's local time zone.
     */
    void SetTripDates((DateOnly Start, DateOnly End) range)
    {
        var start = range.Start.ToDateTime(TimeOnly.MinValue);
        var end = range.End.ToDateTime(TimeOnly.MaxValue);
        TripPlannerDraft.OffsetChoice? startOffset = null, endOffset = null;
        var zoneId = draft.TimeZone.Trim();
        if (TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
        {
            var first = TripDayBoundary.Resolve(range.Start, zone, end: false);
            var last = TripDayBoundary.Resolve(range.End, zone, end: true);
            if (first is null || last is null || first > last)
            {
                errors = ["Choose dates that exist in the trip's time zone."];
                actionFailed = false;
                return;
            }
            (start, end) = (first.Value.DateTime, last.Value.DateTime);
            if (zone.IsAmbiguousTime(start)) startOffset = new(start, zoneId, first.Value.Offset);
            if (zone.IsAmbiguousTime(end)) endOffset = new(end, zoneId, last.Value.Offset);
        }
        if (draft.Start == start && draft.End == end && draft.StartOffset == startOffset && draft.EndOffset == endOffset) return;
        RememberEdit();
        (draft.Start, draft.End, draft.StartOffset, draft.EndOffset) = (start, end, startOffset, endOffset);
        MarkEdited();
    }

    /**
     * Keeps exact times when a save shortcut commits an unchanged minute field, and normalizes actual edits.
     * @param change The displayed local date and time.
     * @param previous The existing time, including saved or confirmed seconds.
     * @param apply Assigns a changed minute value or clears the field.
     */
    void SetDateTime(ChangeEventArgs change, DateTime? previous, Action<DateTime?> apply)
    {
        var input = change.Value?.ToString();
        if (string.IsNullOrEmpty(input))
            EditTripValue(previous, null, apply);
        else if (DateTime.TryParseExact(input, LocalDateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            if (DateTimeValue(date) == DateTimeValue(previous)) return;
            EditTripValue(previous, new DateTime(date.Ticks - date.Ticks % TimeSpan.TicksPerMinute, date.Kind), apply);
        }
        else
        {
            errors = ["Enter a valid date and time."];
            actionFailed = false;
            return;
        }
    }

    long? DisplayedDuration(TripPlannerDraft.Leg connection) =>
        draft.DurationFor(connection) is { } duration ? (long)Math.Ceiling(duration.TotalMinutes) : null;

    /**
     * Applies changed whole-minute durations while preserving exact times for an unchanged displayed duration.
     * @param connection The connection whose duration is being edited.
     * @param change The displayed hours or minutes.
     * @param hours Whether the changed field is hours rather than minutes.
     */
    void SetDurationPart(TripPlannerDraft.Leg connection, ChangeEventArgs change, bool hours)
    {
        var input = change.Value?.ToString();
        var part = 0;
        if (!string.IsNullOrEmpty(input) &&
            (!int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out part) || (!hours && part >= 60)))
        {
            errors = [hours ? "Enter whole hours, zero or greater." : "Enter whole minutes from 0 to 59."];
            actionFailed = false;
            return;
        }

        var current = DisplayedDuration(connection) ?? 0;
        var minutes = hours ? part * 60L + current % 60 : current / 60 * 60 + part;
        if (minutes > int.MaxValue)
        {
            errors = ["Enter a shorter duration for this connection."];
            actionFailed = false;
            return;
        }

        if (minutes == current) return;
        EditTripValue(connection.DurationMinutes, minutes == 0 ? null : (int)minutes,
            value => connection.DurationMinutes = value);
    }

    /** Confirms the active connection's planned times before review. */
    void ApplyConnectionChanges()
    {
        if (CurrentLeg is not { } connection || draft.ArrivalFor(connection) is null ||
            draft.DurationFor(connection) is null)
        {
            errors = ["Enter a departure and a later arrival or a duration for this connection."];
            actionFailed = false;
        }
        // every connection value already marks the draft as edited when it changes, so confirming alone leaves it clean
    }

    static string DurationLabel(long minutes) => minutes < 60
        ? $"{minutes} min"
        : $"{minutes / 60} h {minutes % 60} min";

    /** Initializes the entry view and loads a trip when a saved-trip link is opened. */
    protected override void OnInitialized() => Authentication.AuthenticationStateChanged += AuthenticationChanged;

    /**
     * Drops the catalogue results, draft and retry state when the signed-in account changes, so one account never inherits another's entries.
     * @param _state The latest validated authentication state, unused because the editor reads its access on demand.
     */
    void AuthenticationChanged(Task<AuthenticationState> _state) => _ = ResetForAccountAsync();

    async Task ResetForAccountAsync()
    {
        if (disposed) return;
        try
        {
            await InvokeAsync(() =>
            {
                // in-flight trip and catalogue calls from the previous account see a new route version and drop their results
                routeVersion++;
                busy = false;
                savingCatalogue = false;
                markerType = null;
                places = [];
                searched = false;
                review = false;
                savedReview = false;
                CancelConnection();
                ClearMarkerDetails();
                var hadTrip = draft.Id is not null;
                ResetDraftState();
                if (hadTrip) NavigateToPlanner(showMap, null, replace: true);
                StateHasChanged();
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Logger.LogError("Resetting the trip editor after an account change failed ({FailureType})", exception.GetType().Name);
        }
    }

    /** Clears the draft, its undo history and the pending catalogue retry state so no earlier entry can be saved again. */
    void ResetDraftState()
    {
        ResetPlannerDraft();
        placing = false;
        actionFailed = false;
    }

    protected override async Task OnParametersSetAsync()
    {
        var path = PlannerPath(Navigation.Uri);
        if (path == observedPath)
            return;

        var previousPath = observedPath;
        observedPath = path;
        routeVersion++;
        browserDraftNotice = null;
        busy = false;
        savingTrip = false;
        openingRoute = false;
        showMap = path.Split('/')[0].Equals("map", StringComparison.OrdinalIgnoreCase);
        if (path.Split('/')[0] is "trip" or "new-trip")
            editorPath = path.Split('/')[0];
        ShowBasics();

        // Map and New Trip share this component, even when the router reuses the same parameters.
        var tripId = ActiveRoute is null ? TripId : ActiveRoute.RouteValues.GetValueOrDefault(nameof(TripId)) as Guid?;
        if (tripId is { } id)
        {
            if (id != routeId || draft.Id != id)
                await OpenTripAsync(id, restoreRouteOnFailure: true);
        }
        else if (previousPath is not null && draft.Id is not null)
            ResetPlannerDraft();
    }

    /** Creates an empty trip only after the traveller chooses to discard unsaved changes. */
    async Task CreateNewAsync()
    {
        if (busy) return;
        var version = routeVersion;
        if (HasUnsavedWork && !await confirmationDialog.ConfirmAsync("Discard your unsaved trip changes and create a new trip?", closed.Token))
            return;
        if (version != routeVersion || closed.IsCancellationRequested) return;
        routeVersion++;
        ResetPlannerDraft();
        NavigateToPlanner(showMap, null);
    }

    /** Replaces all trip-specific buffers after an approved new-trip action or navigation. */
    void ResetPlannerDraft()
    {
        reviewedTicket = null;
        ClearRoutingGeometry();
        browseSaved = false;
        draft = new();
        ResetBrowserDraftTracking();
        undoHistory.Clear();
        pendingPlaceCreates.Clear();
        availableModeCodes = null;
        routeId = null;
        selected = -1;
        connectionSelected = false;
        pendingOpen = null;
        markerNumber = 0;
        openValue = "";
        dirty = false;
        notice = null;
        errors = [];
        actionFailed = false;
        ShowBasics();
    }

    /**
     * Gets the planner route without a query, fragment or trailing slash.
     * @param location The target URL or a relative route.
     * @return The normalized route relative to the app base.
     */
    string PlannerPath(string location) =>
        Navigation.ToBaseRelativePath(Navigation.ToAbsoluteUri(location).AbsoluteUri).Split('?', '#')[0].TrimEnd('/');

    sealed record BrowserDraft(TripPlannerDraft.BrowserSnapshot Map, int MarkerNumber,
        PendingPlace[] PendingPlaces);

    sealed record PendingPlace(TripPlaceDto Place, Guid[] ExistingIds);

    static string BrowserDraftKey(string prefix, Guid? id) => $"{prefix}-{id?.ToString("D") ?? "new"}";

    static bool IsBrowserDraftFailure(Exception error) =>
        error is JSException or CryptographicException or JsonException or InvalidOperationException or InvalidDataException;

    static string? AccountDraftPrefix(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true || user.FindFirst("sub") is not { } subject)
            return null;

        var identity = JsonSerializer.Serialize(new[] { user.FindFirst("iss")?.Value ?? subject.Issuer, subject.Value });
        var owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return $"traveltracker-map-draft-v1-{owner}";
    }

    void ResetBrowserDraftTracking()
    {
        newBrowserDraft = null;
        restoredPlaces.Clear();
    }

    /**
     * Saves or restores a protected browser copy of the current map.
     * @param restore Whether to load the browser copy instead of saving it.
     */
    async Task UseBrowserDraftAsync(bool restore)
    {
        if (busy)
            return;

        var version = routeVersion;
        var token = closed.Token;
        string? key = null;
        busy = true;
        browserDraftNotice = null;
        try
        {
            var auth = await Services.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync();
            var user = auth.User;
            var accountPrefix = AccountDraftPrefix(user);
            if (user.Identity?.IsAuthenticated == true && accountPrefix is null)
            {
                browserDraftNotice = "Sign in again to use your browser draft.";
                return;
            }
            key = BrowserDraftKey(accountPrefix ?? "traveltracker-map-draft-v1-anonymous", draft.Id);
            ProtectedBrowserStorage storage = accountPrefix is null
                ? Services.GetRequiredService<ProtectedSessionStorage>()
                : Services.GetRequiredService<ProtectedLocalStorage>();
            if (version != routeVersion || token.IsCancellationRequested)
                return;

            if (!restore)
            {
                var snapshot = new BrowserDraft(draft.CaptureBrowserSnapshot(), markerNumber,
                    pendingPlaceCreates.Select(pair => new PendingPlace(pair.Key, pair.Value.ToArray())).ToArray());
                await storage.SetAsync(key, snapshot);
                if (version == routeVersion && !token.IsCancellationRequested)
                {
                    if (snapshot.Map.Id is null)
                        newBrowserDraft = accountPrefix is null ? null : (accountPrefix, snapshot);
                    browserDraftNotice = "Map draft saved in this browser.";
                }
                return;
            }

            var result = await storage.GetAsync<BrowserDraft>(key);
            if (version != routeVersion || token.IsCancellationRequested)
                return;
            if (!result.Success || result.Value is not { } saved)
            {
                browserDraftNotice = "There is no saved map draft in this browser.";
                return;
            }
            if (dirty && !await confirmationDialog.ConfirmAsync("Replace your unsaved map edits with the browser draft?", token))
                return;
            if (version != routeVersion || token.IsCancellationRequested)
                return;

            if (saved.Map is null || saved.Map.Id != draft.Id || saved.PendingPlaces is null)
                throw new InvalidDataException("The browser draft does not match this trip or is missing catalogue data.");
            var restored = TripPlannerDraft.FromBrowserSnapshot(saved.Map);
            var pendingPlaces = new Dictionary<TripPlaceDto, HashSet<Guid>>();
            foreach (var place in saved.PendingPlaces)
                if (place?.Place is null || place.ExistingIds is null ||
                    !pendingPlaces.TryAdd(place.Place, place.ExistingIds.ToHashSet()))
                    throw new InvalidDataException("The browser draft contains invalid pending catalogue places.");
            draft = restored;
            ResetBrowserDraftTracking();
            if (draft.Id is null && accountPrefix is not null)
                newBrowserDraft = (accountPrefix, saved);
            restoredPlaces.UnionWith(draft.Stops.Where(stop => stop.Place.PlaceId == Guid.Empty)
                .Select(stop => PlaceDetails(stop.Place)));
            markerNumber = saved.MarkerNumber;
            selected = draft.Stops.Count > 0 ? 0 : -1;
            connectionSelected = false;
            pendingPlaceCreates.Clear();
            foreach (var place in pendingPlaces)
                pendingPlaceCreates.Add(place.Key, place.Value);
            availableModeCodes = null;
            undoHistory.Clear();
            ShowBasics();
            MarkEdited();
            browserDraftNotice = "Map draft restored from this browser.";
        }
        catch (Exception error) when (IsBrowserDraftFailure(error))
        {
            Logger.LogWarning("Could not {Operation} browser map draft {DraftKey}. ({FailureType})", restore ? "restore" : "save", key, error.GetType().Name);
            if (version == routeVersion)
                browserDraftNotice = restore ? "The browser draft could not be restored." : "The browser draft could not be saved.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (version == routeVersion)
                busy = false;
        }
    }

    /**
     * Confirms navigation that would abandon the current draft.
     * @param context The target location and cancellation for the navigation attempt.
     */
    async Task ConfirmDraftNavigationAsync(LocationChangingContext context)
    {
        if (!HasUnsavedWork)
            return;

        var path = PlannerPath(context.TargetLocation);
        var segments = path.Split('/');
        var planner = segments[0].Equals("map", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("new-trip", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("trip", StringComparison.OrdinalIgnoreCase);
        var sameDraft = planner && (segments.Length == 1 && draft.Id is null ||
            segments.Length == 2 && Guid.TryParse(segments[1], out var id) && id == draft.Id);
        if (sameDraft && !HasUnconfirmedMarkerChanges)
            return;

        try
        {
            var discard = await confirmationDialog.ConfirmAsync("You have unsaved trip changes. Leave this page and discard them?", context.CancellationToken);
            if (!discard)
                context.PreventNavigation();
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            // the navigation was superseded while the prompt was open
        }
        catch (JSDisconnectedException)
        {
            Logger.LogWarning("Leave confirmation unavailable because the browser connection closed; navigation was prevented");
            context.PreventNavigation();
        }
        catch (JSException exception)
        {
            Logger.LogWarning("Leave confirmation failed in the browser; navigation was prevented ({FailureType})", exception.GetType().Name);
            context.PreventNavigation();
        }
    }

    /** Cancels outstanding calls and unregisters the shortcut when the editor closes. */
    public async ValueTask DisposeAsync()
    {
        disposed = true;
        Authentication.AuthenticationStateChanged -= AuthenticationChanged;
        closed.Cancel();
        closed.Dispose();
        if (editorShortcuts is null) return;
        try
        {
            await using var registration = await editorShortcuts;
            if (registration is not null)
                await registration.InvokeVoidAsync("disconnect");
        }
        catch (JSDisconnectedException)
        {
            Logger.LogInformation("Undo shortcut not released because the browser connection closed");
        }
        catch (JSException exception)
        {
            Logger.LogWarning("Undo shortcut could not be released ({FailureType})", exception.GetType().Name);
        }
        finally
        {
            editorReference?.Dispose();
        }
    }

    /**
     * Changes editor views after confirming any marker fields that the view change would discard.
     * @param map Whether to show the map editor.
     * @return A task completing after navigation or a declined confirmation.
     */
    async Task SwitchView(bool map)
    {
        var version = routeVersion;
        if (HasUnconfirmedMarkerChanges && !await confirmationDialog.ConfirmAsync("Discard your unconfirmed marker details and switch editor views?", closed.Token))
            return;
        if (version != routeVersion || closed.IsCancellationRequested) return;
        showMap = map;
        ShowBasics();
        NavigateToPlanner(map, draft.Id);
    }

    void ShowBasics()
    {
        placing = false;
        ClearMarkerDetails();
        stopsStep = false;
        review = false;
        savedReview = false;
        mapTool = null;
        CancelConnection();
    }

    // Standard steps keep the editable marker buffer and child components intact.
    void ShowTripBasics() { stopsStep = false; review = savedReview = false; }
    void ShowTripItinerary() { stopsStep = true; review = savedReview = false; }

    void ShowStops()
    {
        stopsStep = true;
        review = false;
        savedReview = false;
        mapTool = MapTool.Transport;
        placing = false;
        ClearMarkerDetails();
        CancelConnection();
    }

    async Task BackFromReview()
    {
        if (showMap) ShowStops();
        else ShowTripItinerary();
        await Task.CompletedTask;
    }

    void OpenMarkers()
    {
        stopsStep = true;
        mapTool = MapTool.Markers;
        markerType = null;
        placing = false;
        searched = false;
        places = [];
        ClearMarkerDetails();
        insertAfter = selected >= 0 ? selected : draft.Stops.Count - 1;
        CancelConnection();
    }

    void OpenTransport() => ShowStops();

    void CancelConnection()
    {
        pendingMode = null;
        connectionFrom = null;
    }

    void ChooseMode((string Code, string Label) option)
    {
        if (!showMap)
        {
            SelectMode(option);
            return;
        }
        pendingMode = option;
        connectionFrom = null;
    }

    TicketReviewDraft? reviewedTicket;
    int ticketConnection;

    /** Applies reviewed ticket times to the chosen draft connection after checking their local times and order. */
    void ApplyTicketTimes()
    {
        if (busy || reviewedTicket is not { } ticket || ticketConnection < 1 || ticketConnection >= draft.Stops.Count) return;
        var sourceZone = TimeZoneInfo.FindSystemTimeZoneById(ticket.Value("timeZone"));
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(draft.TimeZone, out var targetZone))
        {
            errors = ["Choose a valid trip time zone before applying ticket times."];
            return;
        }
        DateTime Local(string prefix) => DateTime.ParseExact(ticket.Value(prefix + "Date") + " " + ticket.Value(prefix + "Time"),
            "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var departure = Local("departure");
        var arrival = Local("arrival");
        if (sourceZone.IsInvalidTime(departure) || sourceZone.IsInvalidTime(arrival) ||
            sourceZone.IsAmbiguousTime(departure) || sourceZone.IsAmbiguousTime(arrival))
        {
            errors = ["These ticket times fall in a clock change. Check the times and time zone on the ticket before applying them."];
            return;
        }
        var departureUtc = TimeZoneInfo.ConvertTimeToUtc(departure, sourceZone);
        var arrivalUtc = TimeZoneInfo.ConvertTimeToUtc(arrival, sourceZone);
        if (arrivalUtc <= departureUtc)
        {
            errors = ["Ticket arrival must be after departure."];
            return;
        }
        var leg = draft.LegTo(ticketConnection);
        RememberEdit();
        if (sourceZone.Id == targetZone.Id)
        {
            leg.Departure = departure;
            leg.Arrival = arrival;
            leg.DepartureOffset = leg.ArrivalOffset = null;
        }
        else
        {
            var start = TimeZoneInfo.ConvertTime(new DateTimeOffset(departureUtc), targetZone);
            var end = TimeZoneInfo.ConvertTime(new DateTimeOffset(arrivalUtc), targetZone);
            leg.Departure = start.DateTime;
            leg.Arrival = end.DateTime;
            leg.DepartureOffset = new(start.DateTime, draft.TimeZone, start.Offset);
            leg.ArrivalOffset = new(end.DateTime, draft.TimeZone, end.Offset);
        }
        leg.DurationMinutes = null;
        reviewedTicket = null;
        MarkEdited();
        notice = "Ticket times added to your draft. Save the trip when ready.";
    }

    void MarkEdited()
    {
        routingRevision++;
        dirty = true;
        savedReview = false;
        notice = null;
        browserDraftNotice = null;
        errors = [];
        actionFailed = false;
    }

    /** Records the draft and its selection before a single user edit. */
    void RememberEdit()
    {
        var restoreDraft = draft.CaptureUndo();
        var state = (selected, insertAfter, dirty, markerNumber, connectionSelected);
        if (undoHistory.Count == UndoLimit)
            undoHistory.RemoveAt(0);
        undoHistory.Add(() =>
        {
            restoreDraft();
            ClearRoutingGeometry();
            (selected, insertAfter, dirty, markerNumber, connectionSelected) = state;
        });
    }

    /** Restores the last draft edit without leaving the current planner view. */
    void Undo()
    {
        if (!CanUndo) return;

        var restore = undoHistory[^1];
        undoHistory.RemoveAt(undoHistory.Count - 1);
        restore();
        CancelConnection();
        if (editingMarker is { } marker)
        {
            if (draft.Stops.Contains(marker))
            {
                var place = marker.Place;
                (placeName, placeAddress, latitude, longitude) = (place.Name, place.Address, place.Lat, place.Lon);
            }
            else
                ClearMarkerDetails();
        }

        notice = "Last change undone.";
        errors = review ? draft.Build().Errors : [];
        actionFailed = false;
    }

    /**
     * Records and applies a changed field value.
     * @param previous The value before editing.
     * @param next The proposed value.
     * @param apply Assigns the new value.
     */
    void EditTripValue<T>(T previous, T next, Action<T> apply)
    {
        if (EqualityComparer<T>.Default.Equals(previous, next)) return;
        RememberEdit();
        apply(next);
        MarkEdited();
    }

    void ShowReview()
    {
        if (!HasUnconfirmedMarkerChanges)
        {
            placing = false;
            ClearMarkerDetails();
        }
        editorRevealVersion++;
        review = true;
        savedReview = false;
        CancelConnection();
        errors = draft.Build().Errors;
        actionFailed = false;
    }

    void SelectStop(int index)
    {
        if (busy || index < 0 || index >= draft.Stops.Count)
            return;

        selected = index;
        connectionSelected = false;
        if (pendingMode is not { } mode)
        {
            if (!review && (showMap || draft.Stops[index].Place.Type == "transport_stop"))
                EditSelectedStop();
            return;
        }

        if (connectionFrom is not { } from)
        {
            connectionFrom = index;
            return;
        }

        if (index == from)
            return;

        RememberEdit();
        selected = draft.JoinStops(from, index);
        connectionSelected = true;
        var leg = draft.LegTo(selected);
        if (leg.Mode?.Code != mode.Code)
            leg.Mode = new(Guid.Empty, mode.Code, mode.Label);
        MarkEdited();
        CancelConnection();
    }

    /**
     * Reorders an itinerary stop and keeps the selected stop and insertion point attached to their visits.
     * @param from Current index of the moved stop.
     * @param to Final index of the moved stop.
     * @return A task completing after the draft and itinerary have been updated.
     */
    [JSInvokable]
    public Task ReorderStop(int from, int to) => InvokeAsync(() =>
    {
        if (disposed || !CanReorderStops || from == to || from < 0 || from >= draft.Stops.Count || to < 0 || to >= draft.Stops.Count)
            return;

        RememberEdit();
        CancelConnection();
        draft.Move(from, to);
        selected = PositionAfterMove(selected);
        insertAfter = PositionAfterMove(insertAfter);
        connectionSelected = false;
        MarkEdited();
        focusReorderedStop = to;
        StateHasChanged();

        int PositionAfterMove(int index)
        {
            if (index == from) return to;
            if (from < index && index <= to) return index - 1;
            if (to <= index && index < from) return index + 1;
            return index;
        }
    });

    /** Moves a pin in Map View, returning from review to editing when necessary. */
    void MoveMarker((int Index, decimal Lat, decimal Lon) move)
    {
        if (busy || (review && !showMap) || move.Index < 0 || move.Index >= draft.Stops.Count)
            return;

        var stop = draft.Stops[move.Index];
        var previous = stop.Place;
        if (previous.Lat == move.Lat && previous.Lon == move.Lon)
            return;

        var retainEditor = placing && editingMarker is { } active &&
            ReferenceEquals(active.LocationIdentity, stop.LocationIdentity);
        RememberEdit();
        if (review)
            ShowStops();
        var updated = previous with { PlaceId = Guid.Empty, Lat = move.Lat, Lon = move.Lon, Address = "" };
        draft.UpdatePlace(stop, updated);
        selected = move.Index;
        connectionSelected = false;
        CancelConnection();
        if (retainEditor)
            (latitude, longitude, placeAddress) = (move.Lat, move.Lon, "");
        MarkEdited();
        if (!retainEditor) EditSelectedStop();
        reverseAddressVersion = ++addressLookupSequence;
    }

    void RemoveSelectedConnection()
    {
        if (review || busy || CurrentLeg?.Mode is null) return;
        RememberEdit();
        draft.RemoveConnection(selected);
        CancelConnection();
        MarkEdited();
        notice = "Connection removed. Reconnect the stops or remove an unused stop before saving the trip.";
    }

    void ReplaceTransport(ChangeEventArgs change)
    {
        var option = Modes.FirstOrDefault(mode => mode.Code == change.Value?.ToString());
        if (option.Code is null || busy || review) return;
        connectionSelected = true;
        SelectMode(option);
    }

    void ApplyManualConnection((int Destination, TransportDto Transport, DateTimeOffset? Departure) link)
    {
        if (busy || review || HasUnconfirmedMarkerChanges || link.Destination <= 0 || link.Destination >= draft.Stops.Count) return;
        RememberEdit();
        selected = link.Destination;
        connectionSelected = true;
        var leg = draft.LegTo(selected);
        leg.Mode = new(link.Transport.TransportModeId, link.Transport.Code, link.Transport.Name);
        leg.Path = null;
        if (link.Departure is { } departure)
        {
            leg.Departure = departure.DateTime;
            leg.DepartureOffset = new(departure.DateTime, draft.TimeZone.Trim(), departure.Offset);
        }
        CancelConnection();
        MarkEdited();
        notice = "Manual connection applied. Check its departure and arrival before saving.";
    }

    void RemoveStop(int index)
    {
        if (review || busy || index < 0 || index >= draft.Stops.Count)
            return;

        RememberEdit();
        CancelConnection();
        if (editingMarker == draft.Stops[index])
            ClearMarkerDetails();
        draft.Remove(index);
        selected = Math.Min(index, draft.Stops.Count - 1);
        connectionSelected = false;
        insertAfter = selected;
        MarkEdited();
    }

    void AddStop(TripPlaceDto place, int? after = null, bool returnToStart = false)
    {
        RememberEdit();
        connectionSelected = false;
        selected = returnToStart ? draft.AddReturnToStart() : draft.Add(place, after);
        insertAfter = selected;
        placing = false;
        editingMarker = null;
        MarkEdited();
    }

    /**
     * Adds a confirmed catalogue accommodation to the shared itinerary, or selects its existing stop.
     * @param accommodation The selected public record, or null when catalogue selection is cleared.
     * @return True when the itinerary took the place; false when the draft is busy or open on the map, or a clear had nothing to do.
     */
    bool SelectAccommodation(AccommodationDto? accommodation)
    {
        if (accommodation is null || busy || MapVisible)
            return false;

        for (var index = 0; index < draft.Stops.Count; index++)
        {
            var place = draft.Stops[index].Place;
            if (place.Type == "accommodation" && place.PlaceId == accommodation.AccommodationId)
            {
                SelectStop(index);
                StateHasChanged();
                return true;
            }
        }

        AddStop(new(accommodation.AccommodationId, "accommodation", accommodation.Name,
            accommodation.Address, accommodation.Lat, accommodation.Lon));
        // a plain delegate does not re-render this page the way an EventCallback did, so ask for it
        StateHasChanged();
        return true;
    }

    void AddReturnStop() => AddStop(draft.Stops[0].Place, returnToStart: true);

    void SelectMarker(string type)
    {
        if (showMap && (editingStopDetails || !placing || type != markerType))
            BeginPlacement();
        else if (editingStopDetails)
            CancelMarkerDetails();
        if (type == markerType)
            return;
        markerType = type;
        places = [];
        searched = false;
    }

    async Task SearchAsync()
    {
        if (markerType is not { } type) return;

        busy = true;
        searched = false;
        errors = [];
        actionFailed = false;
        var token = closed.Token;
        var version = routeVersion;
        try
        {
            var results = await PlaceCatalogue.SearchAsync(type, searchValue, token);
            if (version == routeVersion)
            {
                places = results;
                searched = true;
            }
        }
        catch (ApiError error) when (version == routeVersion)
        {
            Logger.LogWarning("Trip request failed as {Kind} (status {Status})", error.Kind, error.Status);
            errors = [error.Message];
            actionFailed = true;
        }
        catch (ApiError error) when (version != routeVersion)
        {
            Logger.LogInformation("Ignored a superseded trip request that failed as {Kind} (status {Status})", error.Kind, error.Status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // the editor closed while the request was running
        }
        finally
        {
            if (version == routeVersion)
                busy = false;
        }
    }

    void BeginPlacement()
    {
        ClearMarkerDetails();
        insertAfter = selected >= 0 ? selected : draft.Stops.Count - 1;
        placing = true;
    }

    void ClearMarkerDetails()
    {
        reverseAddressVersion = 0;
        editingMarker = null;
        editingStopDetails = false;
        placeName = "";
        placeAddress = "";
        latitude = null;
        longitude = null;
    }

    /** Opens an isolated edit buffer for the selected stop without moving the map. */
    void EditSelectedStop()
    {
        reverseAddressVersion = 0;
        var marker = draft.Stops[selected];
        editingMarker = marker;
        editingStopDetails = true;
        focusStopDetails = true;
        placing = true;
        stopsStep = true;
        mapTool = MapTool.Markers;
        markerType = marker.Place.Type;
        if (markerType == "transport_stop")
        {
            places = [];
            searched = false;
            searchValue = marker.Place.PlaceId == Guid.Empty ? "" : marker.Place.Name;
        }
        (placeName, placeAddress, latitude, longitude) =
            (marker.Place.Name, marker.Place.Address, marker.Place.Lat, marker.Place.Lon);
    }

    /** Discards unconfirmed marker fields while preserving the itinerary's original place. */
    void CancelMarkerDetails()
    {
        placing = false;
        ClearMarkerDetails();
    }

    /** Starts placement for a palette marker dropped on the map. */
    void PlaceDroppedMarker((string Type, decimal Lat, decimal Lon) marker)
    {
        if (!showMap || review || busy || !Markers.Any(option => option.Code == marker.Type))
            return;

        if (mapTool != MapTool.Markers)
            OpenMarkers();
        SelectMarker(marker.Type);
        PickLocation((marker.Lat, marker.Lon));
    }

    void PickLocation((decimal Lat, decimal Lon) position)
    {
        if (busy || !placing || markerType is not { } type)
            return;

        var useCustomName = editingMarker is null && !string.IsNullOrWhiteSpace(placeName);
        var name = useCustomName ? placeName.Trim() : $"{MarkerLabel(type)} {markerNumber + 1}";
        var address = editingMarker is null ? placeAddress.Trim() : "";
        AddStop(new(Guid.Empty, type, name, address, position.Lat, position.Lon), insertAfter);
        if (!useCustomName)
            markerNumber++;
        placing = true;
        editingMarker = draft.Stops[selected];
        placeName = name;
        placeAddress = address;
        (latitude, longitude) = position;
        reverseAddressVersion = ++addressLookupSequence;
    }

    /**
     * Uses a saved place, preserving connections when replacing a transport stop.
     * @param place The selected catalogue result.
     */
    void SelectSavedPlace(TripPlaceDto place)
    {
        if (editingStopDetails && editingMarker is { } marker && marker.Place.Type == "transport_stop")
        {
            EditTripValue(marker.Place, place, value => draft.UpdatePlace(marker, value));
            CancelMarkerDetails();
            places = [];
            searched = false;
            return;
        }

        AddStop(place, showMap ? insertAfter : null);
    }

    void AddPickedStop()
    {
        if (markerType is not { } type || string.IsNullOrWhiteSpace(placeName) || PickedCoordinates is not { } position ||
            position.Lat is < -90 or > 90 || position.Lon is < -180 or > 180)
        {
            errors = ["Enter a place name and choose an address result or a point on the map."];
            actionFailed = false;
            return;
        }
        if (editingMarker is { } marker)
        {
            var place = marker.Place with { Name = placeName.Trim(), Address = placeAddress.Trim(), Lat = position.Lat, Lon = position.Lon };
            if (place != marker.Place)
                place = place with { PlaceId = Guid.Empty };
            EditTripValue(marker.Place, place, value => draft.UpdatePlace(marker, value));
            (placeName, placeAddress) = (place.Name, place.Address);
            return;
        }
        AddStop(new(Guid.Empty, type, placeName.Trim(), placeAddress.Trim(), position.Lat, position.Lon), showMap ? insertAfter : null);
    }

    void SelectMode((string Code, string Label) option)
    {
        if (CurrentLeg is { } leg && leg.Mode?.Code != option.Code)
        {
            EditTripValue(leg.Mode, new TripDto.Mode(Guid.Empty, option.Code, option.Label), value => leg.Mode = value);
        }
    }

    async Task RequestOpenAsync()
    {
        var input = openValue.Trim().Split('?', '#')[0].TrimEnd('/');
        var lastSegment = input[(input.LastIndexOf('/') + 1)..];
        if (!Guid.TryParse(lastSegment, out var id) || id == Guid.Empty)
        {
            errors = ["Enter a saved trip link or its trip ID."];
            actionFailed = false;
            return;
        }
        if (HasUnsavedWork)
            pendingOpen = id;
        else
            await OpenTripAsync(id);
    }

    /**
     * Loads a saved trip and restores the current draft's link if opening a planner route fails.
     * @param tripId The saved trip to load.
     * @param restoreRouteOnFailure Whether the URL already points at the requested trip.
     */
    async Task OpenTripAsync(Guid tripId, bool restoreRouteOnFailure = false)
    {
        var version = routeVersion;
        busy = true;
        openingRoute = restoreRouteOnFailure && tripId != draft.Id;
        pendingOpen = null;
        errors = [];
        actionFailed = false;
        var token = closed.Token;
        try
        {
            var revision = await Trips.GetRevisionAsync(tripId, token);
            if (version != routeVersion)
                return;
            var saved = revision.Trip;
            draft = TripPlannerDraft.FromSaved(revision);
            ClearRoutingGeometry();
            availableModeCodes = null;
            browseSaved = false;
            ResetBrowserDraftTracking();
            undoHistory.Clear();
            selected = draft.Stops.Count > 0 ? 0 : -1;
            connectionSelected = false;
            placing = false;
            review = false;
            dirty = false;
            var user = (await Authentication.GetAuthenticationStateAsync()).User;
            if (version != routeVersion) return;
            reviewedTicket = Services.GetService<ReviewedTicketTransfer>()?.Take(tripId, SessionRegistry.IdFor(user));
            ticketConnection = 0;
            notice = $"Opened {saved.Name}.";
            UpdateLink(tripId);
        }
        catch (ApiError error) when (version == routeVersion)
        {
            Logger.LogWarning("Trip request failed as {Kind} (status {Status})", error.Kind, error.Status);
            errors = [error.Status == 404 ? "That saved trip is unavailable." : error.Message];
            actionFailed = true;
            if (restoreRouteOnFailure)
            {
                routeId = draft.Id;
                NavigateToPlanner(showMap, draft.Id, replace: true);
            }
        }
        catch (ApiError error) when (version != routeVersion)
        {
            Logger.LogInformation("Ignored a superseded trip request that failed as {Kind} (status {Status})", error.Kind, error.Status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // the editor closed while the request was running
        }
        finally
        {
            if (version == routeVersion)
            {
                busy = false;
                openingRoute = false;
            }
        }
    }

    /**
     * Runs the workspace button and keyboard save through the same validation and save path.
     * @return A task completing after validation or the trip request, including any required catalogue writes.
     */
    async Task SaveWorkspaceAsync()
    {
        editorRevealVersion++;
        if (busy || savingCatalogue || openingRoute || closed.IsCancellationRequested)
            return;

        notice = null;
        if (HasUnconfirmedMarkerChanges)
        {
            review = false;
            savedReview = false;
            mapTool = MapTool.Markers;
            AddPickedStop();
            if (HasUnconfirmedMarkerChanges)
                return;
        }

        ShowReview();
        if (HasPendingCatalogueEntries)
        {
            var version = routeVersion;
            await SaveCatalogueEntriesAsync();
            if (version != routeVersion || HasPendingCatalogueEntries || errors.Count != 0)
                return;
        }
        await SaveAsync();
    }

    /**
     * Saves the itinerary using confirmed catalogue references only.
     * @return A task completing after the save or a validation failure; failed saves retain the draft.
     */
    async Task SaveAsync()
    {
        if (busy || HasPendingCatalogueEntries || closed.IsCancellationRequested)
            return;

        var (request, problems) = draft.Build();
        errors = problems;
        actionFailed = false;
        if (request is null)
            return;

        busy = true;
        savingTrip = true;
        var token = closed.Token;
        var version = routeVersion;
        try
        {
            var revision = await Trips.SaveAsync(draft.Id, request, draft.ETag, token);
            if (version != routeVersion)
            {
                Logger.LogWarning("Trip save completed after the editor moved to another route, so the saved result was not shown");
                return;
            }
            var saved = revision.Trip;
            var checkpoint = draft.Id is null ? newBrowserDraft : null;
            ClearRoutingGeometry();
            draft = TripPlannerDraft.FromSaved(revision);
            availableModeCodes = null;
            ResetBrowserDraftTracking();
            undoHistory.Clear();
            dirty = false;
            savedReview = true;
            notice = $"Saved {saved.Name}.";
            UpdateLink(saved.TripId);
            if (checkpoint is { } local)
                await CopyBrowserDraftToSavedTripAsync(local.Prefix, local.Snapshot, saved.TripId, revision.ETag, version);
        }
        catch (ApiError error) when (version == routeVersion)
        {
            Logger.LogWarning("Trip request failed as {Kind} (status {Status})", error.Kind, error.Status);
            if (error.Status is 412 or 428)
            {
                errors = ["The saved trip version changed. Your edits are still here. Reopen the trip before saving again."];
                actionFailed = false;
                return;
            }

            errors = error.Status == 403
                ? ["Your account cannot save this trip. You can keep a draft in this browser. If your access recently changed, sign out and sign in again."]
                : error.Errors.Count == 0
                ? [error.Message]
                : error.Errors.Values.SelectMany(messages => messages).Where(message => message.Length > 0).DefaultIfEmpty(error.Message)
                    .Select(message => Regex.Replace(message, @"\blegs?\b", match => ConnectionWord(match.Value), RegexOptions.IgnoreCase)).ToArray();
            actionFailed = error.Kind != FailureKind.Validation;
            if (draft.Id is null && CreateRetryWarning.Applies(error))
                errors = [.. errors, CreateRetryWarning.Message];
        }
        catch (ApiError error) when (version != routeVersion)
        {
            Logger.LogInformation("Ignored a superseded trip request that failed as {Kind} (status {Status})", error.Kind, error.Status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Logger.LogWarning("Trip save was canceled while the editor closed, so its outcome is unknown");
        }
        finally
        {
            if (version == routeVersion)
            {
                busy = false;
                savingTrip = false;
            }
        }
    }

    /** Keeps the local checkpoint reachable from the assigned trip URL after its first server save. */
    async Task CopyBrowserDraftToSavedTripAsync(string prefix, BrowserDraft snapshot, Guid id, string etag, int version)
    {
        var key = BrowserDraftKey(prefix, id);
        try
        {
            var auth = await Services.GetRequiredService<AuthenticationStateProvider>().GetAuthenticationStateAsync();
            if (version != routeVersion || closed.IsCancellationRequested || AccountDraftPrefix(auth.User) != prefix)
                return;

            var storage = Services.GetRequiredService<ProtectedLocalStorage>();
            await storage.SetAsync(key, snapshot with { Map = snapshot.Map with { Id = id, ETag = etag } });
        }
        catch (Exception error) when (IsBrowserDraftFailure(error))
        {
            Logger.LogWarning("Could not copy the browser map draft to {DraftKey}. ({FailureType})", key, error.GetType().Name);
            if (version == routeVersion)
                browserDraftNotice = "The trip was saved, but the browser draft could not be copied to its new link.";
        }
    }

    /** Confirms catalogue references independently of saving the itinerary. */
    async Task SaveCatalogueEntriesAsync()
    {
        if (busy || savingCatalogue || !HasPendingCatalogueEntries)
            return;

        var (request, problems) = draft.Build();
        errors = problems;
        actionFailed = false;
        if (request is null)
            return;

        busy = true;
        savingCatalogue = true;
        var version = routeVersion;
        var token = closed.Token;
        try
        {
            await ResolveCatalogueAsync(draft, version, token);
        }
        catch (ApiError error) when (version == routeVersion)
        {
            Logger.LogWarning("Trip request failed as {Kind} (status {Status})", error.Kind, error.Status);
            errors = [error.Message];
            actionFailed = true;
        }
        catch (ApiError error) when (version != routeVersion)
        {
            Logger.LogInformation("Ignored a superseded trip request that failed as {Kind} (status {Status})", error.Kind, error.Status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // the editor closed while the request was running
        }
        finally
        {
            savingCatalogue = false;
            if (version == routeVersion)
                busy = false;
        }
    }

    /**
     * Resolves temporary references and retains confirmed IDs for catalogue retries.
     * @param savingDraft The itinerary being prepared.
     * @param version The planner route version at the start of the operation.
     * @param token Cancels pending work.
     */
    async Task ResolveCatalogueAsync(TripPlannerDraft savingDraft, int version, CancellationToken token)
    {
        if (!await ResolveModesAsync(savingDraft, version, token))
            return;

        var pendingPlaces = savingDraft.Stops.Where(stop => stop.Place.PlaceId == Guid.Empty)
            .GroupBy(stop => PlaceDetails(stop.Place));
        foreach (var group in pendingPlaces)
        {
            var place = await ResolvePlaceAsync(group.Key, version, token);
            if (place is null)
                return;
            foreach (var stop in group)
                stop.Place = place;

            // older snapshots contain temporary IDs for the now-persisted locations.
            if (ReferenceEquals(draft, savingDraft))
                undoHistory.Clear();
            if (version != routeVersion)
                return;
        }
    }

    /**
     * Creates a place once or looks for its confirmed record after an ambiguous response.
     * @param place New location with normalized fields and an empty ID.
     * @param version The planner route version at the start of the operation.
     * @param token Cancels pending work.
     * @return A confirmed location, or null if navigation superseded the lookup.
     */
    async Task<TripPlaceDto?> ResolvePlaceAsync(TripPlaceDto place, int version, CancellationToken token)
    {
        // search by a single token so normalizing whitespace between words doesn't hide the saved record.
        var searchName = place.Name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var entries = await PlaceCatalogue.SearchAsync(place.Type, searchName, token);
        var normalizedName = searchName.Normalize();
        if (version == routeVersion && normalizedName != searchName)
            entries = entries.Concat(await PlaceCatalogue.SearchAsync(place.Type, normalizedName, token)).ToArray();
        if (version != routeVersion)
            return null;

        if (pendingPlaceCreates.TryGetValue(place, out var existingIds))
        {
            var recovered = entries.Where(entry => entry.PlaceId != Guid.Empty && !existingIds.Contains(entry.PlaceId) &&
                MatchesCreatedPlace(place, entry)).DistinctBy(entry => entry.PlaceId).Take(2).ToArray();
            if (recovered.Length == 0)
            {
                pendingPlaceCreates.Remove(place);
                throw new ApiError(FailureKind.Unexpected, $"No saved record matches {place.Name}. The earlier save may not have applied, so save the trip again to retry.");
            }
            if (recovered.Length > 1)
                throw UnconfirmedCatalogueEntry(place.Name);
            pendingPlaceCreates.Remove(place);
            return recovered[0];
        }

        if (restoredPlaces.Contains(place))
        {
            var matches = entries.Where(entry => entry.PlaceId != Guid.Empty && MatchesCreatedPlace(place, entry))
                .DistinctBy(entry => entry.PlaceId).Take(2).ToArray();
            if (matches.Length > 1)
                throw new ApiError(FailureKind.Validation,
                    $"Several catalogue entries match {place.Name}. Select the intended entry before saving.");
            if (matches.Length == 1)
                return matches[0];
        }

        // an existing identical record cannot confirm the outcome of this POST.
        pendingPlaceCreates.Add(place, entries.Select(entry => entry.PlaceId).ToHashSet());
        try
        {
            var created = await PlaceCatalogue.CreateAsync(place, token);
            if (created.PlaceId == Guid.Empty)
                throw UnconfirmedCatalogueEntry(place.Name);
            pendingPlaceCreates.Remove(place);
            return created;
        }
        catch (ApiError error) when (CatalogueWriteRejected(error))
        {
            pendingPlaceCreates.Remove(place);
            throw;
        }
    }

    /**
     * Resolves draft modes against the shared catalogue before saving any new places.
     * @param savingDraft The itinerary being prepared.
     * @param version The planner route version at the start of the operation.
     * @param token Cancels pending work.
     * @return Whether the draft modes were confirmed for the current route.
     */
    async Task<bool> ResolveModesAsync(TripPlannerDraft savingDraft, int version, CancellationToken token)
    {
        var pending = Enumerable.Range(1, Math.Max(0, savingDraft.Stops.Count - 1)).Select(savingDraft.LegTo)
            .Where(leg => leg.Mode is { TransportModeId: var id } && id == Guid.Empty).ToArray();
        if (pending.Length == 0)
            return true;

        var entries = await Transport.SearchTransportAsync("", "", token);
        if (version != routeVersion)
            return false;

        var saved = entries.Where(entry => entry.TransportModeId != Guid.Empty)
            .ToLookup(entry => entry.Code, StringComparer.OrdinalIgnoreCase);
        availableModeCodes = Modes.Select(option => option.Code).Where(code => saved.Contains(code))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = pending.Select(leg => leg.Mode!).Where(mode => !saved.Contains(mode.Code))
            .DistinctBy(mode => mode.Code).Select(mode => mode.Name).ToArray();
        if (missing.Length > 0)
        {
            var nextStep = availableModeCodes.Count == 0
                ? "Ask an administrator to add a transport mode, then check the catalogue again."
                : "Go back to the affected connections and choose a saved mode, or ask an administrator to add the missing modes.";
            errors = [$"Transport modes unavailable in the catalogue: {string.Join(", ", missing)}. {nextStep}"];
            return false;
        }

        foreach (var leg in pending)
        {
            var mode = saved[leg.Mode!.Code].First();
            leg.Mode = new(mode.TransportModeId, mode.Code, mode.Name);
        }
        undoHistory.Clear();
        return true;
    }

    static TripPlaceDto PlaceDetails(TripPlaceDto place) =>
        place with { PlaceId = Guid.Empty, Name = place.Name?.Trim() ?? "", Address = place.Address?.Trim() ?? "" };

    /** Matches a catalogue echo after text normalization or coordinate rounding to five decimal places. */
    static bool MatchesCreatedPlace(TripPlaceDto submitted, TripPlaceDto stored) =>
        submitted.Type == stored.Type &&
        string.Equals(NormalizePlaceText(submitted.Name), NormalizePlaceText(stored.Name), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(NormalizePlaceText(submitted.Address), NormalizePlaceText(stored.Address), StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(submitted.Lat - stored.Lat) <= 0.000005m && Math.Abs(submitted.Lon - stored.Lon) <= 0.000005m;

    static string NormalizePlaceText(string? value) =>
        string.Join(' ', (value ?? "").Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static bool CatalogueWriteRejected(ApiError error) => error.Status is >= 400 and < 500 and not (408 or 409 or 429);

    static ApiError UnconfirmedCatalogueEntry(string name) =>
        new(FailureKind.Unexpected, $"The catalogue save for {name} could not be confirmed. Check the catalogue before retrying.");

    void UpdateLink(Guid tripId)
    {
        routeId = tripId;
        NavigateToPlanner(showMap, tripId, replace: true);
    }

    /** Keeps the URL and navigation links aligned with the displayed editor. */
    void NavigateToPlanner(bool map, Guid? tripId, bool replace = false)
    {
        var path = map ? "map" : editorPath;
        if (tripId is { } id)
            path += $"/{id:D}";

        if (Navigation.ToBaseRelativePath(Navigation.Uri) == path)
            return;

        observedPath = path;
        Navigation.NavigateTo(path, replace: replace);
    }

    /** Rewrites the server's leg wording to the editor's connection wording, keeping the original capitalization. */
    static string ConnectionWord(string leg)
    {
        var word = leg.Equals("legs", StringComparison.OrdinalIgnoreCase) ? "connections" : "connection";
        return char.IsUpper(leg[0]) ? char.ToUpperInvariant(word[0]) + word[1..] : word;
    }

    static string MarkerLabel(string type) => Markers.FirstOrDefault(option => option.Code == type).Label ?? type;

    /** Groups adjacent itinerary entries at identical coordinates into a single display row. */
    IEnumerable<(int First, int End)> ItineraryRows()
    {
        for (var first = 0; first < draft.Stops.Count;)
        {
            var place = draft.Stops[first].Place;
            var end = first + 1;
            while (end < draft.Stops.Count && (draft.Stops[end].Place.Lat, draft.Stops[end].Place.Lon) == (place.Lat, place.Lon))
                end++;

            yield return (first, end);
            first = end;
        }
    }

    DateTime? StopTime(int index) =>
        (index > 0 ? draft.ArrivalFor(draft.LegTo(index)) : null)
        ?? (index + 1 < draft.Stops.Count ? draft.LegTo(index + 1).Departure : null);

    static string TimeLabel(DateTime? value) => value?.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture) ?? "Time unset";
}
