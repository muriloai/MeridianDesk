using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.Integrations.Google;

public sealed class GoogleRestSyncAdapter(HttpClient httpClient) : IGoogleSyncPort, IGooglePrivateVaultDrivePort
{
    public async Task<GoogleAppDataFile?> FindAsync(string accessToken, string name, CancellationToken cancellationToken = default)
    {
        var escapedName = name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        var query = Uri.EscapeDataString($"name = '{escapedName}' and trashed = false");
        using var req = CreateRequest(HttpMethod.Get,
            $"https://www.googleapis.com/drive/v3/files?spaces=appDataFolder&q={query}&pageSize=10&orderBy=modifiedTime%20desc&fields=files(id,name,modifiedTime,headRevisionId)", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() == 0)
        {
            return null;
        }
        return ParseAppDataFile(files[0]);
    }

    public async Task<IReadOnlyList<GoogleAppDataFile>> FindAllAsync(string accessToken, string namePrefix, CancellationToken cancellationToken = default)
    {
        var escapedPrefix = namePrefix.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        var query = Uri.EscapeDataString($"name contains '{escapedPrefix}' and trashed = false");
        var files = new List<GoogleAppDataFile>();
        string? pageToken = null;
        do
        {
            var tokenQuery = string.IsNullOrWhiteSpace(pageToken) ? string.Empty : $"&pageToken={Uri.EscapeDataString(pageToken)}";
            using var req = CreateRequest(HttpMethod.Get,
                $"https://www.googleapis.com/drive/v3/files?spaces=appDataFolder&q={query}&pageSize=1000&orderBy=modifiedTime%20desc&fields=nextPageToken,files(id,name,modifiedTime,headRevisionId){tokenQuery}", accessToken);
            using var res = await httpClient.SendAsync(req, cancellationToken);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
            if (doc.RootElement.TryGetProperty("files", out var page) && page.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in page.EnumerateArray())
                    files.Add(ParseAppDataFile(item));
            }
            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrWhiteSpace(pageToken));
        return files;
    }

    public async Task<byte[]> DownloadAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Get,
            $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}?alt=media", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<GoogleAppDataFile> UploadAsync(
        string accessToken,
        string name,
        string? existingFileId,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        HttpRequestMessage request;
        if (!string.IsNullOrWhiteSpace(existingFileId))
        {
            request = new HttpRequestMessage(HttpMethod.Patch,
                $"https://www.googleapis.com/upload/drive/v3/files/{Uri.EscapeDataString(existingFileId)}?uploadType=media&fields=id,name,modifiedTime,headRevisionId")
            {
                Content = new ByteArrayContent(content)
            };
        }
        else
        {
            var boundary = "meridian_" + Guid.NewGuid().ToString("N");
            var multipart = new MultipartContent("related", boundary);
            multipart.Add(new StringContent(JsonSerializer.Serialize(new { name, parents = new[] { "appDataFolder" } }), Encoding.UTF8, "application/json"));
            multipart.Add(new ByteArrayContent(content));
            request = new HttpRequestMessage(HttpMethod.Post,
                "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id,name,modifiedTime,headRevisionId")
            {
                Content = multipart
            };
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using (request)
        using (var res = await httpClient.SendAsync(request, cancellationToken))
        {
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
            return ParseAppDataFile(doc.RootElement);
        }
    }

    public async Task DeleteAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Delete,
            $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(fileId)}", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
    }

    private static GoogleAppDataFile ParseAppDataFile(JsonElement element)
    {
        var id = element.TryGetProperty("id", out var idValue) ? idValue.GetString() ?? "" : "";
        var name = element.TryGetProperty("name", out var nameValue) ? nameValue.GetString() ?? "" : "";
        var revision = element.TryGetProperty("headRevisionId", out var revisionValue) ? revisionValue.GetString() : null;
        DateTimeOffset? modified = null;
        if (element.TryGetProperty("modifiedTime", out var modifiedValue) && modifiedValue.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(modifiedValue.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            modified = parsed;
        }
        if (string.IsNullOrWhiteSpace(id))
            throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.GoogleRest_AppDataNoFileId);
        return new GoogleAppDataFile(id, name, revision, modified);
    }

    public async Task<GoogleSyncPageResult<RemoteContactPayload>> FetchContactsAsync(
        string accessToken,
        string? syncToken,
        CancellationToken cancellationToken = default)
    {
        var items = new List<RemoteContactPayload>();
        string? pageToken = null;
        string? nextSyncToken = null;

        do
        {
            var url = "https://people.googleapis.com/v1/people/me/connections?personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies,clientData,organizations,urls,relations,userDefined,externalIds,memberships,genders,events,imClients,photos,skills,locales,locations,occupations&pageSize=200";
            if (!string.IsNullOrWhiteSpace(syncToken))
            {
                url += $"&syncToken={Uri.EscapeDataString(syncToken)}";
            }
            else
            {
                url += "&requestSyncToken=true";
            }

            if (!string.IsNullOrWhiteSpace(pageToken))
            {
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            }

            using var req = CreateRequest(HttpMethod.Get, url, accessToken);
            using var res = await httpClient.SendAsync(req, cancellationToken);
            if (res.StatusCode == HttpStatusCode.Gone)
            {
                return new GoogleSyncPageResult<RemoteContactPayload>([], null, SyncTokenExpired: true);
            }

            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
            var root = doc.RootElement;

            if (root.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in conns.EnumerateArray())
                {
                    var resourceName = c.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? "" : "";
                    var etag = c.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
                    var isDeleted = c.TryGetProperty("metadata", out var meta) &&
                        meta.TryGetProperty("deleted", out var del) && del.ValueKind == JsonValueKind.True;
                    if (isDeleted)
                    {
                        items.Add(new RemoteContactPayload(resourceName, etag, string.Empty, null, null, null, null,
                            [], [], [], null, IsDeleted: true));
                        continue;
                    }
                    var fullName = c.TryGetProperty("names", out var names) && names.GetArrayLength() > 0
                        ? names[0].TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : ""
                        : "";

                    var nickname = c.TryGetProperty("nicknames", out var nicks) && nicks.GetArrayLength() > 0
                        ? nicks[0].TryGetProperty("value", out var nv) ? nv.GetString() : null
                        : null;

                    int? bMonth = null;
                    int? bDay = null;
                    int? bYear = null;
                    if (c.TryGetProperty("birthdays", out var bdays) && bdays.GetArrayLength() > 0 &&
                        bdays[0].TryGetProperty("date", out var bDate))
                    {
                        if (bDate.TryGetProperty("month", out var bm) && bm.TryGetInt32(out var mVal))
                            bMonth = mVal;
                        if (bDate.TryGetProperty("day", out var bd) && bd.TryGetInt32(out var dVal))
                            bDay = dVal;
                        if (bDate.TryGetProperty("year", out var by) && by.TryGetInt32(out var yVal))
                            bYear = yVal;
                    }

                    var phones = new List<(string, string)>();
                    if (c.TryGetProperty("phoneNumbers", out var pArr))
                    {
                        foreach (var p in pArr.EnumerateArray())
                        {
                            var val = p.TryGetProperty("value", out var v) ? v.GetString() : null;
                            var rawType = p.TryGetProperty("type", out var t) ? t.GetString() : null;
                            var lbl = MapGooglePhoneTypeToLocal(rawType);
                            if (!string.IsNullOrWhiteSpace(val))
                                phones.Add((val, lbl));
                        }
                    }

                    var emails = new List<(string, string)>();
                    if (c.TryGetProperty("emailAddresses", out var eArr))
                    {
                        foreach (var e in eArr.EnumerateArray())
                        {
                            var val = e.TryGetProperty("value", out var v) ? v.GetString() : null;
                            var lbl = e.TryGetProperty("type", out var t) ? t.GetString() ?? MeridianDesk.Core.Resources.Strings.Core_DefaultEmailPersonal : MeridianDesk.Core.Resources.Strings.Core_DefaultEmailPersonal;
                            if (!string.IsNullOrWhiteSpace(val))
                                emails.Add((val, lbl));
                        }
                    }

                    var addresses = new List<(string, string)>();
                    if (c.TryGetProperty("addresses", out var aArr))
                    {
                        foreach (var a in aArr.EnumerateArray())
                        {
                            var val = a.TryGetProperty("formattedValue", out var fv) ? fv.GetString() : null;
                            var lbl = a.TryGetProperty("type", out var t) ? t.GetString() ?? MeridianDesk.Core.Resources.Strings.Core_DefaultAddressHome : MeridianDesk.Core.Resources.Strings.Core_DefaultAddressHome;
                            if (!string.IsNullOrWhiteSpace(val))
                                addresses.Add((val, lbl));
                        }
                    }

                    var notes = c.TryGetProperty("biographies", out var bios) && bios.GetArrayLength() > 0
                        ? bios[0].TryGetProperty("value", out var bv) ? bv.GetString() : null
                        : null;

                    var unsupportedFields = new[] { "organizations", "urls", "relations", "userDefined", "externalIds", "memberships", "genders", "events", "imClients", "photos", "skills", "locales", "locations", "occupations" };
                    var hasUnmodeledFields = unsupportedFields.Any(field => c.TryGetProperty(field, out var values) &&
                        values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > 0);
                    var clientData = new List<(string Key, string Value)>();
                    if (c.TryGetProperty("clientData", out var clientDataArray) && clientDataArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var entry in clientDataArray.EnumerateArray())
                        {
                            var key = entry.TryGetProperty("key", out var k) ? k.GetString() : null;
                            var value = entry.TryGetProperty("value", out var v) ? v.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(key) && value is not null)
                                clientData.Add((key, value));
                        }
                    }

                    items.Add(new RemoteContactPayload(
                        resourceName, etag, fullName, nickname,
                        bMonth, bDay, bYear,
                        phones, emails, addresses, notes, hasUnmodeledFields,
                        clientData.Select(x => x.Key).ToArray(), clientData));
                }
            }

            pageToken = root.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
            if (root.TryGetProperty("nextSyncToken", out var nst))
            {
                nextSyncToken = nst.GetString();
            }
        }
        while (!string.IsNullOrWhiteSpace(pageToken));

        return new GoogleSyncPageResult<RemoteContactPayload>(items, nextSyncToken, false);
    }

    public async Task<(string ExternalRecordId, string ETag)> UpsertContactAsync(
        string accessToken,
        string? existingResourceName,
        string? existingETag,
        RemoteContactPayload contact,
        CancellationToken cancellationToken = default)
    {
        var nameParts = (contact.FullName ?? string.Empty).Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var givenName = nameParts.Length > 0 ? nameParts[0] : contact.FullName;
        var familyName = nameParts.Length > 1 ? nameParts[1] : null;

        var payloadDict = new Dictionary<string, object?>
        {
            ["names"] = new[]
            {
                familyName is null
                    ? (object)new { givenName }
                    : new { givenName, familyName }
            },
            ["phoneNumbers"] = contact.Phones.Select(p => new { value = p.Number, type = MapLocalPhoneTypeToGoogle(p.Label) }).ToArray(),
            ["emailAddresses"] = contact.Emails.Select(e => new { value = e.Email, type = e.Label }).ToArray(),
            ["clientData"] = (contact.ClientData ?? []).Select(entry => new { key = entry.Key, value = entry.Value }).ToArray()
        };

        if (!string.IsNullOrWhiteSpace(existingETag))
        {
            payloadDict["etag"] = existingETag;
        }
        if (!string.IsNullOrWhiteSpace(contact.Nickname))
        {
            payloadDict["nicknames"] = new[] { new { value = contact.Nickname } };
        }
        if (contact.BirthdayMonth.HasValue && contact.BirthdayDay.HasValue)
        {
            payloadDict["birthdays"] = new[]
            {
                new
                {
                    date = contact.BirthdayYear.HasValue
                        ? (object)new { year = contact.BirthdayYear.Value, month = contact.BirthdayMonth.Value, day = contact.BirthdayDay.Value }
                        : new { month = contact.BirthdayMonth.Value, day = contact.BirthdayDay.Value }
                }
            };
        }
        if (contact.Addresses.Count > 0)
        {
            payloadDict["addresses"] = contact.Addresses.Select(a => new { formattedValue = a.Address, type = a.Label }).ToArray();
        }
        if (!string.IsNullOrWhiteSpace(contact.Notes))
        {
            payloadDict["biographies"] = new[] { new { value = contact.Notes, contentType = "TEXT_PLAIN" } };
        }

        var json = JsonSerializer.Serialize(payloadDict);
        var isUpdate = !string.IsNullOrWhiteSpace(existingResourceName);
        var url = isUpdate
            ? $"https://people.googleapis.com/v1/{existingResourceName}:updateContact?updatePersonFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies,clientData&personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies,clientData"
            : "https://people.googleapis.com/v1/people:createContact?personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies,clientData";

        using var req = CreateRequest(isUpdate ? HttpMethod.Patch : HttpMethod.Post, url, accessToken, json);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var rn = doc.RootElement.TryGetProperty("resourceName", out var r) ? r.GetString() ?? "" : existingResourceName ?? "";
        var etag = doc.RootElement.TryGetProperty("etag", out var e) ? e.GetString() ?? "" : "";
        return (rn, etag);
    }

    public async Task DeleteContactAsync(string accessToken, string resourceName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resourceName) || !resourceName.StartsWith("people/", StringComparison.Ordinal))
            throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.GoogleRest_InvalidContactResourceName);
        using var req = CreateRequest(HttpMethod.Delete,
            $"https://people.googleapis.com/v1/people/{Uri.EscapeDataString(resourceName["people/".Length..])}:deleteContact", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        if (res.StatusCode != HttpStatusCode.NotFound && res.StatusCode != HttpStatusCode.Gone)
            res.EnsureSuccessStatusCode();
    }

    private static string MapGooglePhoneTypeToLocal(string? googleType) =>
        googleType?.Trim().ToLowerInvariant() switch
        {
            "mobile" or "cell" or "celular" => MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneMobile,
            "home" or "homefax" or "fixo" or "residencial" or "landline" => MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneLandline,
            "work" or "workmobile" or "trabalho" or "comercial" => MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneWork,
            _ => MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneMobile
        };

    private static string MapLocalPhoneTypeToGoogle(string? localLabel) =>
        localLabel?.Trim().ToLowerInvariant() switch
        {
            "fixo" or "landline" => "home",
            "trabalho" or "comercial" or "work" => "work",
            "outro" or "other" => "other",
            _ => "mobile"
        };

    public async Task<IReadOnlyList<RemoteCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "https://www.googleapis.com/calendar/v3/users/me/calendarList", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var list = new List<RemoteCalendarInfo>();

        if (doc.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? "";
                var summary = item.TryGetProperty("summary", out var s) ? s.GetString() ?? id : id;
                var color = item.TryGetProperty("backgroundColor", out var bg) ? bg.GetString() ?? "#2563EB" : "#2563EB";
                var role = item.TryGetProperty("accessRole", out var ar) ? ar.GetString() ?? "unknown" : "unknown";
                var writable = role is "owner" or "writer" or "writerWithoutPrivateAccess";
                var dataOwner = item.TryGetProperty("dataOwner", out var owner) ? owner.GetString() : null;
                var primary = item.TryGetProperty("primary", out var primaryValue) && primaryValue.ValueKind == JsonValueKind.True;
                list.Add(new RemoteCalendarInfo(id, summary, color, !writable, role, dataOwner, primary));
            }
        }
        return list;
    }

    public async Task<GoogleSyncPageResult<RemoteEventPayload>> FetchEventsAsync(
        string accessToken,
        string externalCalendarId,
        string? syncToken,
        CancellationToken cancellationToken = default)
    {
        var calEscaped = Uri.EscapeDataString(externalCalendarId);
        var list = new List<RemoteEventPayload>();
        string? pageToken = null;
        string? nextSync = null;
        do
        {
            var url = $"https://www.googleapis.com/calendar/v3/calendars/{calEscaped}/events?singleEvents=false&maxResults=2500";
            if (!string.IsNullOrWhiteSpace(syncToken))
                url += $"&syncToken={Uri.EscapeDataString(syncToken)}";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            using var req = CreateRequest(HttpMethod.Get, url, accessToken);
            using var res = await httpClient.SendAsync(req, cancellationToken);
            if (res.StatusCode == HttpStatusCode.Gone)
                return new GoogleSyncPageResult<RemoteEventPayload>([], null, true);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));

            if (doc.RootElement.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    var id = item.GetProperty("id").GetString() ?? "";
                    var etag = item.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
                    var status = item.TryGetProperty("status", out var st) ? st.GetString() : "confirmed";
                    var title = item.TryGetProperty("summary", out var sm) ? sm.GetString() ?? MeridianDesk.Core.Resources.Strings.Common_Untitled : MeridianDesk.Core.Resources.Strings.Common_Untitled;
                    var desc = item.TryGetProperty("description", out var ds) ? ds.GetString() : null;
                    var loc = item.TryGetProperty("location", out var lc) ? lc.GetString() : null;
                    var recId = item.TryGetProperty("recurringEventId", out var rc) ? rc.GetString() : null;
                    var hasAttendees = item.TryGetProperty("attendees", out var attendees) && attendees.ValueKind == JsonValueKind.Array && attendees.GetArrayLength() > 0;
                    var hasRecurrence = item.TryGetProperty("recurrence", out var recurrence) && recurrence.ValueKind == JsonValueKind.Array && recurrence.GetArrayLength() > 0;
                    var hasAttachments = item.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array && attachments.GetArrayLength() > 0;

                    if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(new RemoteEventPayload(id, recId, etag, title, desc, loc, DateTimeOffset.MinValue,
                            DateTimeOffset.MinValue, "UTC", false, null, null, true, hasAttendees, hasRecurrence, hasAttachments));
                        continue;
                    }

                    var startEl = item.GetProperty("start");
                    var endEl = item.GetProperty("end");
                    var isAllDay = startEl.TryGetProperty("date", out var sd);

                    DateTimeOffset startUtc = DateTimeOffset.UtcNow;
                    DateTimeOffset endUtc = startUtc.AddHours(1);
                    DateOnly? allDayStart = null;
                    DateOnly? allDayEnd = null;
                    var tz = TimeZoneInfo.Local.Id;

                    if (isAllDay && DateOnly.TryParse(sd.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d1))
                    {
                        allDayStart = d1;
                        if (endEl.TryGetProperty("date", out var ed) && DateOnly.TryParse(ed.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d2))
                        {
                            allDayEnd = d2;
                        }
                        startUtc = new DateTimeOffset(d1.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                        endUtc = new DateTimeOffset((allDayEnd ?? d1.AddDays(1)).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    }
                    else if (startEl.TryGetProperty("dateTime", out var sdt) && DateTimeOffset.TryParse(sdt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedStart))
                    {
                        startUtc = parsedStart.ToUniversalTime();
                        endUtc = endEl.TryGetProperty("dateTime", out var edt) && DateTimeOffset.TryParse(edt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedEnd)
                            ? parsedEnd.ToUniversalTime()
                            : startUtc.AddHours(1);
                        if (startEl.TryGetProperty("timeZone", out var tzEl))
                            tz = tzEl.GetString() ?? tz;
                    }

                    list.Add(new RemoteEventPayload(id, recId, etag, title, desc, loc, startUtc, endUtc, tz,
                        isAllDay, allDayStart, allDayEnd, false, hasAttendees, hasRecurrence, hasAttachments));
                }
            }

            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
            if (doc.RootElement.TryGetProperty("nextSyncToken", out var nst))
                nextSync = nst.GetString();
        } while (!string.IsNullOrWhiteSpace(pageToken));

        return new GoogleSyncPageResult<RemoteEventPayload>(list, nextSync, false);
    }

    public async Task<(string ExternalEventId, string ETag)> UpsertEventAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken = default)
        => await UpsertEventCoreAsync(accessToken, externalCalendarId, existingEventId, null, payload, cancellationToken);

    public async Task<(string ExternalEventId, string ETag)> UpsertTransferEventAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        string idempotentEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken = default)
        => await UpsertEventCoreAsync(accessToken, externalCalendarId, existingEventId, idempotentEventId, payload, cancellationToken);

    private async Task<(string ExternalEventId, string ETag)> UpsertEventCoreAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        string? idempotentEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken)
    {
        var calEscaped = Uri.EscapeDataString(externalCalendarId);
        var isUpdate = !string.IsNullOrWhiteSpace(existingEventId);
        var url = isUpdate
            ? $"https://www.googleapis.com/calendar/v3/calendars/{calEscaped}/events/{Uri.EscapeDataString(existingEventId!)}"
            : $"https://www.googleapis.com/calendar/v3/calendars/{calEscaped}/events";

        object startObj = payload.IsAllDay && payload.AllDayStartDate.HasValue
            ? new { date = payload.AllDayStartDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
            : new { dateTime = payload.StartAtUtc.ToString("o", CultureInfo.InvariantCulture), timeZone = payload.TimeZoneId };

        object endObj = payload.IsAllDay && payload.AllDayEndDate.HasValue
            ? new { date = payload.AllDayEndDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
            : new { dateTime = payload.EndAtUtc.ToString("o", CultureInfo.InvariantCulture), timeZone = payload.TimeZoneId };

        var requestData = new Dictionary<string, object?>
        {
            ["summary"] = payload.Title,
            ["description"] = payload.Description,
            ["location"] = payload.Location,
            ["start"] = startObj,
            ["end"] = endObj
        };
        if (!isUpdate && !string.IsNullOrWhiteSpace(idempotentEventId))
            requestData["id"] = idempotentEventId;
        var json = JsonSerializer.Serialize(requestData);

        using var req = CreateRequest(isUpdate ? HttpMethod.Patch : HttpMethod.Post, url, accessToken, json);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var id = doc.RootElement.GetProperty("id").GetString() ?? "";
        var etag = doc.RootElement.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
        return (id, etag);
    }

    public async Task DeleteEventAsync(
        string accessToken,
        string externalCalendarId,
        string externalEventId,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(externalCalendarId)}/events/{Uri.EscapeDataString(externalEventId)}";
        using var req = CreateRequest(HttpMethod.Delete, url, accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        if (res.StatusCode != HttpStatusCode.NotFound && res.StatusCode != HttpStatusCode.Gone)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    public async Task DeleteEventIfMatchAsync(string accessToken, string externalCalendarId, string externalEventId, string expectedETag,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(expectedETag))
            throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.GoogleRest_MissingEventETag);
        var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(externalCalendarId)}/events/{Uri.EscapeDataString(externalEventId)}";
        using var req = CreateRequest(HttpMethod.Delete, url, accessToken);
        req.Headers.TryAddWithoutValidation("If-Match", expectedETag);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        if (res.StatusCode != HttpStatusCode.NotFound && res.StatusCode != HttpStatusCode.Gone)
            res.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<RemoteTaskListInfo>> ListTaskListsAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "https://tasks.googleapis.com/tasks/v1/users/@me/lists", accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var list = new List<RemoteTaskListInfo>();
        if (doc.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                list.Add(new RemoteTaskListInfo(
                    item.GetProperty("id").GetString() ?? "",
                    item.TryGetProperty("title", out var t) ? t.GetString() ?? MeridianDesk.Core.Resources.Strings.Schedule_TabTasks : MeridianDesk.Core.Resources.Strings.Schedule_TabTasks));
            }
        }
        return list;
    }

    public async Task<IReadOnlyList<RemoteTaskPayload>> FetchTasksAsync(
        string accessToken,
        string externalTaskListId,
        CancellationToken cancellationToken = default)
    {
        var list = new List<RemoteTaskPayload>();
        string? pageToken = null;
        do
        {
            var url = $"https://tasks.googleapis.com/tasks/v1/lists/{Uri.EscapeDataString(externalTaskListId)}/tasks?showCompleted=true&showHidden=true&maxResults=100";
            if (!string.IsNullOrWhiteSpace(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
            using var req = CreateRequest(HttpMethod.Get, url, accessToken);
            using var res = await httpClient.SendAsync(req, cancellationToken);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
            if (doc.RootElement.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    var id = item.GetProperty("id").GetString() ?? "";
                    var etag = item.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? MeridianDesk.Core.Resources.Strings.Common_Untitled : MeridianDesk.Core.Resources.Strings.Common_Untitled;
                    var notes = item.TryGetProperty("notes", out var n) ? n.GetString() : null;
                    var status = item.TryGetProperty("status", out var s) ? s.GetString() : "needsAction";
                    DateOnly? due = null;
                    if (item.TryGetProperty("due", out var d) && DateTimeOffset.TryParse(d.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDue))
                    {
                        due = DateOnly.FromDateTime(parsedDue.UtcDateTime);
                    }
                    list.Add(new RemoteTaskPayload(id, etag, title, notes, due, status == "completed", null));
                }
            }
            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (!string.IsNullOrWhiteSpace(pageToken));
        return list;
    }

    public async Task<(string ExternalTaskId, string ETag)> UpsertTaskAsync(
        string accessToken,
        string externalTaskListId,
        string? existingTaskId,
        RemoteTaskPayload payload,
        CancellationToken cancellationToken = default)
    {
        var listEsc = Uri.EscapeDataString(externalTaskListId);
        var isUpdate = !string.IsNullOrWhiteSpace(existingTaskId);
        var url = isUpdate
            ? $"https://tasks.googleapis.com/tasks/v1/lists/{listEsc}/tasks/{Uri.EscapeDataString(existingTaskId!)}"
            : $"https://tasks.googleapis.com/tasks/v1/lists/{listEsc}/tasks";

        var json = JsonSerializer.Serialize(new
        {
            title = payload.Title,
            notes = payload.Notes,
            due = payload.DueDate is { } d ? $"{d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}T00:00:00.000Z" : null,
            status = payload.IsCompleted ? "completed" : "needsAction"
        });

        using var req = CreateRequest(isUpdate ? HttpMethod.Patch : HttpMethod.Post, url, accessToken, json);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        return (doc.RootElement.GetProperty("id").GetString() ?? "", doc.RootElement.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "");
    }

    public async Task DeleteTaskAsync(
        string accessToken,
        string externalTaskListId,
        string externalTaskId,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://tasks.googleapis.com/tasks/v1/lists/{Uri.EscapeDataString(externalTaskListId)}/tasks/{Uri.EscapeDataString(externalTaskId)}";
        using var req = CreateRequest(HttpMethod.Delete, url, accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        if (res.StatusCode != HttpStatusCode.NotFound && res.StatusCode != HttpStatusCode.Gone)
        {
            res.EnsureSuccessStatusCode();
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string accessToken, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return req;
    }
}
