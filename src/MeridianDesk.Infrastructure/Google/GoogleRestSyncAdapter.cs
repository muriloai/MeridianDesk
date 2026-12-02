using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.Infrastructure.Google;

public sealed class GoogleRestSyncAdapter(HttpClient httpClient) : IGoogleSyncPort
{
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
            var url = "https://people.googleapis.com/v1/people/me/connections?personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies&pageSize=200";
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
                    if (c.TryGetProperty("metadata", out var meta) &&
                        meta.TryGetProperty("deleted", out var del) &&
                        del.ValueKind == JsonValueKind.True)
                    {
                        continue;
                    }

                    var resourceName = c.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? "" : "";
                    var etag = c.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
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
                        if (bDate.TryGetProperty("month", out var bm) && bm.TryGetInt32(out var mVal)) bMonth = mVal;
                        if (bDate.TryGetProperty("day", out var bd) && bd.TryGetInt32(out var dVal)) bDay = dVal;
                        if (bDate.TryGetProperty("year", out var by) && by.TryGetInt32(out var yVal)) bYear = yVal;
                    }

                    var phones = new List<(string, string)>();
                    if (c.TryGetProperty("phoneNumbers", out var pArr))
                    {
                        foreach (var p in pArr.EnumerateArray())
                        {
                            var val = p.TryGetProperty("value", out var v) ? v.GetString() : null;
                            var rawType = p.TryGetProperty("type", out var t) ? t.GetString() : null;
                            var lbl = MapGooglePhoneTypeToLocal(rawType);
                            if (!string.IsNullOrWhiteSpace(val)) phones.Add((val, lbl));
                        }
                    }

                    var emails = new List<(string, string)>();
                    if (c.TryGetProperty("emailAddresses", out var eArr))
                    {
                        foreach (var e in eArr.EnumerateArray())
                        {
                            var val = e.TryGetProperty("value", out var v) ? v.GetString() : null;
                            var lbl = e.TryGetProperty("type", out var t) ? t.GetString() ?? "Pessoal" : "Pessoal";
                            if (!string.IsNullOrWhiteSpace(val)) emails.Add((val, lbl));
                        }
                    }

                    var addresses = new List<(string, string)>();
                    if (c.TryGetProperty("addresses", out var aArr))
                    {
                        foreach (var a in aArr.EnumerateArray())
                        {
                            var val = a.TryGetProperty("formattedValue", out var fv) ? fv.GetString() : null;
                            var lbl = a.TryGetProperty("type", out var t) ? t.GetString() ?? "Casa" : "Casa";
                            if (!string.IsNullOrWhiteSpace(val)) addresses.Add((val, lbl));
                        }
                    }

                    var notes = c.TryGetProperty("biographies", out var bios) && bios.GetArrayLength() > 0
                        ? bios[0].TryGetProperty("value", out var bv) ? bv.GetString() : null
                        : null;

                    items.Add(new RemoteContactPayload(
                        resourceName, etag, fullName, nickname,
                        bMonth, bDay, bYear,
                        phones, emails, addresses, notes));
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
            ["emailAddresses"] = contact.Emails.Select(e => new { value = e.Email, type = e.Label }).ToArray()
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
            ? $"https://people.googleapis.com/v1/{existingResourceName}:updateContact?updatePersonFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies&personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies"
            : "https://people.googleapis.com/v1/people:createContact?personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies";

        using var req = CreateRequest(isUpdate ? HttpMethod.Patch : HttpMethod.Post, url, accessToken, json);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var rn = doc.RootElement.TryGetProperty("resourceName", out var r) ? r.GetString() ?? "" : existingResourceName ?? "";
        var etag = doc.RootElement.TryGetProperty("etag", out var e) ? e.GetString() ?? "" : "";
        return (rn, etag);
    }

    private static string MapGooglePhoneTypeToLocal(string? googleType) =>
        googleType?.Trim().ToLowerInvariant() switch
        {
            "mobile" or "cell" or "celular" => "Celular",
            "home" or "homefax" or "fixo" or "residencial" => "Fixo",
            "work" or "workmobile" or "trabalho" or "comercial" => "Trabalho",
            _ => "Celular"
        };

    private static string MapLocalPhoneTypeToGoogle(string? localLabel) =>
        localLabel?.Trim().ToLowerInvariant() switch
        {
            "fixo" => "home",
            "trabalho" or "comercial" => "work",
            "outro" => "other",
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
                var role = item.TryGetProperty("accessRole", out var ar) ? ar.GetString() ?? "reader" : "reader";
                var readOnly = role is "reader" or "freeBusyReader";
                list.Add(new RemoteCalendarInfo(id, summary, color, readOnly));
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
        var url = $"https://www.googleapis.com/calendar/v3/calendars/{calEscaped}/events?singleEvents=false";
        if (!string.IsNullOrWhiteSpace(syncToken))
        {
            url += $"&syncToken={Uri.EscapeDataString(syncToken)}";
        }

        using var req = CreateRequest(HttpMethod.Get, url, accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        if (res.StatusCode == HttpStatusCode.Gone)
        {
            return new GoogleSyncPageResult<RemoteEventPayload>([], null, true);
        }

        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var list = new List<RemoteEventPayload>();

        if (doc.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? "";
                var etag = item.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
                var status = item.TryGetProperty("status", out var st) ? st.GetString() : "confirmed";
                var title = item.TryGetProperty("summary", out var sm) ? sm.GetString() ?? "(Sem título)" : "(Sem título)";
                var desc = item.TryGetProperty("description", out var ds) ? ds.GetString() : null;
                var loc = item.TryGetProperty("location", out var lc) ? lc.GetString() : null;
                var recId = item.TryGetProperty("recurringEventId", out var rc) ? rc.GetString() : null;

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
                    if (startEl.TryGetProperty("timeZone", out var tzEl)) tz = tzEl.GetString() ?? tz;
                }

                list.Add(new RemoteEventPayload(
                    id, recId, etag, title, desc, loc, startUtc, endUtc, tz, isAllDay, allDayStart, allDayEnd,
                    string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)));
            }
        }

        var nextSync = doc.RootElement.TryGetProperty("nextSyncToken", out var nst) ? nst.GetString() : null;
        return new GoogleSyncPageResult<RemoteEventPayload>(list, nextSync, false);
    }

    public async Task<(string ExternalEventId, string ETag)> UpsertEventAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken = default)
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

        var json = JsonSerializer.Serialize(new
        {
            summary = payload.Title,
            description = payload.Description,
            location = payload.Location,
            start = startObj,
            end = endObj
        });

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
                    item.TryGetProperty("title", out var t) ? t.GetString() ?? "Tarefas" : "Tarefas"));
            }
        }
        return list;
    }

    public async Task<IReadOnlyList<RemoteTaskPayload>> FetchTasksAsync(
        string accessToken,
        string externalTaskListId,
        CancellationToken cancellationToken = default)
    {
        var url = $"https://tasks.googleapis.com/tasks/v1/lists/{Uri.EscapeDataString(externalTaskListId)}/tasks?showCompleted=true&showHidden=true";
        using var req = CreateRequest(HttpMethod.Get, url, accessToken);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var list = new List<RemoteTaskPayload>();
        if (doc.RootElement.TryGetProperty("items", out var items))
        {
            foreach (var item in items.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? "";
                var etag = item.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
                var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "(Sem título)" : "(Sem título)";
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
