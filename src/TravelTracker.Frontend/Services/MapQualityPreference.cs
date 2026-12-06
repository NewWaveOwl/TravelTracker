using System.Security.Cryptography;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.JSInterop;
using TravelTracker.Frontend.Features.Trips;

namespace TravelTracker.Frontend.Services;

/**
 * Remembers the device's map quality choice independently of the user's session.
 * @param browser Reads and writes the browser's local storage.
 * @param legacyStorage Reads choices saved by releases that used protected storage.
 * @param logger Records failed reads and writes.
 */
public sealed class MapQualityPreference(IJSRuntime browser, ProtectedLocalStorage legacyStorage, ILogger<MapQualityPreference> logger)
{
    const string Key = "traveltracker-map-quality-v2";
    const string LegacyKey = "traveltracker-map-quality-v1";

    /**
     * reads the saved choice for this browser.
     * @return The saved choice, or automatic when none is saved or the read fails; failures are logged.
     */
    public async Task<string> GetAsync() => (await ReadAsync()).Choice;

    /**
     * Reads the device preference and checks whether Map View should offer a first-use choice.
     * @return The current choice and whether the browser has yet to save one.
     */
    public async Task<(string Choice, bool NeedsChoice)> ReadAsync()
    {
        try
        {
            var saved = await browser.InvokeAsync<string?>("localStorage.getItem", Key);
            if (saved is not null && MapQuality.Choices.Contains(saved)) return (saved, false);

            var legacy = await legacyStorage.GetAsync<string>(LegacyKey);
            if (legacy.Success && legacy.Value is { } choice && MapQuality.Choices.Contains(choice))
            {
                await SetAsync(choice);
                return (choice, false);
            }

            return (MapQuality.Automatic, true);
        }
        catch (JSDisconnectedException)
        {
            logger.LogDebug("Map quality not read because the browser connection closed");
            return (MapQuality.Automatic, false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JSException or CryptographicException)
        {
            logger.LogWarning(exception, "Map quality could not be read from this browser; automatic applies");
            return (MapQuality.Automatic, false);
        }
    }

    /**
     * saves the choice in this browser.
     * @param choice Automatic, standard or low.
     * @return True when the choice was stored; false when the browser refused it, which is logged.
     */
    public async Task<bool> SetAsync(string choice)
    {
        if (!MapQuality.Choices.Contains(choice)) throw new ArgumentOutOfRangeException(nameof(choice), choice, "Unknown map quality.");
        try
        {
            await browser.InvokeVoidAsync("localStorage.setItem", Key, choice);
            return true;
        }
        catch (Exception exception) when (exception is JSDisconnectedException or InvalidOperationException or JSException)
        {
            logger.LogWarning(exception, "Map quality could not be saved in this browser");
            return false;
        }
    }
}
