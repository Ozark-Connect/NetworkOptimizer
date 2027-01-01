using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.UniFi.Models;

namespace NetworkOptimizer.UniFi;

public partial class UniFiApiClient
{
    private const int WifiEventPageSize = 200;

    /// <summary>A stop for a console that never ends its pages: 20,000 connection attempts.</summary>
    private const int MaxWifiEventPages = 100;

    /// <summary>GET rest/wlanconf: every Wi-Fi network, without its password. Throws when it cannot be read.</summary>
    public Task<List<UniFiWlanConfig>> GetWlansOrThrowAsync(CancellationToken cancellationToken = default) =>
        ReadListOrThrowAsync<UniFiWlanConfig>("rest/wlanconf", cancellationToken);

    /// <summary>GET rest/wlanconf with each network's password, for a page that shows it. Throws when it cannot be read.</summary>
    public Task<List<UniFiWlanWithPassword>> GetWlansWithPasswordsAsync(CancellationToken cancellationToken = default) =>
        ReadListOrThrowAsync<UniFiWlanWithPassword>("rest/wlanconf", cancellationToken);

    /// <summary>GET stat/sta: the clients online now, named as the app names them. Throws when they cannot be read.</summary>
    public async Task<List<UniFiClientResponse>> GetOnlineClientsOrThrowAsync(CancellationToken cancellationToken = default)
    {
        var clients = await ReadListOrThrowAsync<UniFiClientResponse>("stat/sta", cancellationToken);
        await AttachDisplayNamesAsync(clients, cancellationToken);
        return clients;
    }

    /// <summary>The landing page setting, or null on a console that has none. Throws when it cannot be read.</summary>
    public async Task<UniFiGuestAccess?> GetGuestAccessAsync(CancellationToken cancellationToken = default)
    {
        using var doc = JsonDocument.Parse(await ReadOrThrowAsync("rest/setting", cancellationToken));
        return doc.RootElement.UnwrapDataArray()
            .Where(s => s.ValueKind == JsonValueKind.Object && s.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.String && key.GetString() == "guest_access")
            .Select(s => s.Deserialize<UniFiGuestAccess>())
            .FirstOrDefault();
    }

    /// <summary>GET stat/guest: landing page sign-ins in the last <paramref name="hours"/>. Throws when they cannot be read.</summary>
    public Task<List<UniFiGuestAuthorization>> GetGuestAuthorizationsAsync(int hours, CancellationToken cancellationToken = default) =>
        ReadListOrThrowAsync<UniFiGuestAuthorization>($"stat/guest?within={hours}", cancellationToken);

    /// <summary>
    /// POST wifi-connectivity/events: every connection attempt on these Wi-Fi networks, failed ones included. The console
    /// keeps about two days of them, whatever range is asked for. Throws an <see cref="HttpRequestException"/> with the
    /// status when they cannot be read; an older console that lacks the API answers 404.
    /// </summary>
    public async Task<List<UniFiWifiEvent>> GetWifiConnectionEventsAsync(
        IReadOnlyCollection<string> wlanIds, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var events = new List<UniFiWifiEvent>();
        if (wlanIds.Count == 0) return events;
        long? cursor = null;
        for (var page = 0; page < MaxWifiEventPages; page++)
        {
            var body = JsonSerializer.Serialize(new
            {
                timestampFrom = new DateTimeOffset(DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                timestampTo = new DateTimeOffset(DateTime.SpecifyKind(toUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
                // The cursor is what pages. The console ignores pageNumber: asking by it returns the first page again.
                pageNumber = 0,
                pageSize = WifiEventPageSize,
                lastEventCursor = cursor,
                wlanIds,
                eventTypes = new[] { UniFiWifiEvent.SuccessType, UniFiWifiEvent.FailedType },
            }, WifiEventRequestJson);
            var response = await SendRawAsync(UniFiApiScope.SiteV2, HttpMethod.Post, "wifi-connectivity/events", body, cancellationToken);
            ThrowUnlessSuccess(response, "wifi-connectivity/events");
            var read = JsonSerializer.Deserialize<UniFiWifiEventPage>(response.Body);
            if (read?.Data is not { Count: > 0 } rows) return events;
            events.AddRange(rows);
            // The cursor must move back in time, or the same page would be read until the cap.
            if (!read.HasNext || read.LastEventCursor is not { } next || next >= (cursor ?? long.MaxValue)) return events;
            cursor = next;
        }
        _logger.LogWarning("Wi-Fi connection events: stopped after {Count}; older ones in this range were not read", events.Count);
        return events;
    }

    /// <summary>An image uploaded for the landing page, by the ID its setting holds. Null when there is none.</summary>
    [NetworkOptimizer.Core.VendorSpecific("UniFi", "file/s/{site}/portalfile/{id}")]
    public async Task<byte[]?> GetPortalImageAsync(string fileId, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await GetRawBytesAsync(UniFiApiScope.NetworkApp,
            $"file/s/{_site}/portalfile/{Uri.EscapeDataString(fileId)}", cancellationToken);
        return status == (int)HttpStatusCode.OK && bytes.Length > 0 ? bytes : null;
    }

    private static readonly JsonSerializerOptions WifiEventRequestJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private async Task<List<T>> ReadListOrThrowAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var doc = JsonDocument.Parse(await ReadOrThrowAsync(path, cancellationToken));
        return doc.RootElement.UnwrapDataArray().Select(r => r.Deserialize<T>()).OfType<T>().ToList();
    }

    private async Task<string> ReadOrThrowAsync(string path, CancellationToken cancellationToken)
    {
        var response = await SendRawAsync(UniFiApiScope.SiteV1, HttpMethod.Get, path, cancellationToken: cancellationToken);
        ThrowUnlessSuccess(response, path);
        return response.Body;
    }

    private static void ThrowUnlessSuccess(UniFiRawResponse response, string path)
    {
        // Never the body in the message: rest/wlanconf and rest/setting answer with passwords in them.
        if (!response.IsSuccess)
            throw new HttpRequestException($"UniFi Console returned {response.Status} for {path}", null,
                response.Status == 0 ? null : (HttpStatusCode)response.Status);
    }
}
