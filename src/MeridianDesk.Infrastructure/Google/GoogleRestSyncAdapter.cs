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
        var url = "https://people.googleapis.com/v1/people/me/connections?personFields=names,nicknames,birthdays,phoneNumbers,emailAddresses,addresses,biographies&pageSize=200";
        if (!string.IsNullOrWhiteSpace(syncToken))
        {
            url += $"&syncToken={Uri.EscapeDataString(syncToken)}";
        }
        else
        {
            url += "&requestSyncToken=true";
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
        var items = new List<RemoteContactPayload>();

        if (root.TryGetProperty("connections", out var conns) && conns.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in conns.EnumerateArray())
            {
                var resourceName = c.TryGetProperty("resourceName", out var rn) ? rn.GetString() ?? "" : "";
                var etag = c.TryGetProperty("etag", out var et) ? et.GetString() ?? "" : "";
                var fullName = c.TryGetProperty("names", out var names) && names.GetArrayLength() > 0
                    ? names[0].TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : ""
                    : "";

                var phones = new List<(string, string)>();
                if (c.TryGetProperty("phoneNumbers", out var pArr))
                {
                    foreach (var p in pArr.EnumerateArray())
                    {
                        var val = p.TryGetProperty("value", out var v) ? v.GetString() : null;
                        var lbl = p.TryGetProperty("type", out var t) ? t.GetString() ?? "Celular" : "Celular";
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

                items.Add(new RemoteContactPayload(resourceName, etag, fullName, null, null, null, null, phones, emails, [], null));
            }
        }

        var nextSync = root.TryGetProperty("nextSyncToken", out var nst) ? nst.GetString() : null;
        return new GoogleSyncPageResult<RemoteContactPayload>(items, nextSync, false);
    }

    public async Task<(string ExternalRecordId, string ETag)> UpsertContactAsync(
        string accessToken,
        string? existingResourceName,
        string? existingETag,
        RemoteContactPayload contact,
        CancellationToken cancellationToken = default)
    {
        var payloadObj = new
        {
            etag = existingETag,
            names = new[] { new { givenName = contact.FullName } },
            phoneNumbers = contact.Phones.Select(p => new { value = p.Number, type = p.Label }).ToArray(),
            emailAddresses = contact.Emails.Select(e => new { value = e.Email, type = e.Label }).ToArray()
        };

        var json = JsonSerializer.Serialize(payloadObj);
        var isUpdate = !string.IsNullOrWhiteSpace(existingResourceName);
        var url = isUpdate
            ? $"https://people.googleapis.com/v1/{existingResourceName}:updateContact?updatePersonFields=names,phoneNumbers,emailAddresses"
            : "https://people.googleapis.com/v1/people:createContact";

        using var req = CreateRequest(isUpdate ? HttpMethod.Patch : HttpMethod.Post, url, accessToken, json);
        using var res = await httpClient.SendAsync(req, cancellationToken);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cancellationToken));
        var rn = doc.RootElement.TryGetProperty("resourceName", out var r) ? r.GetString() ?? "" : existingResourceName ?? "";
        var etag = doc.RootElement.TryGetProperty("etag", out var e) ? e.GetString() ?? "" : "";
        return (rn, etag);
    }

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
                var title = item.TryGetProperty("summary", out var sm) ? sm.GetString() ?? "(Sem titulo)" : "(Sem titulo)";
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

                if (isAllDay && DateOnly.TryParse(sd.GetString(), out var d1))
                {
                    allDayStart = d1;
                    if (endEl.TryGetProperty("date", out var ed) && DateOnly.TryParse(ed.GetString(), out var d2))
                    {
                        allDayEnd = d2;
                    }
                    startUtc = new DateTimeOffset(d1.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    endUtc = new DateTimeOffset((allDayEnd ?? d1.AddDays(1)).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                }
                else if (startEl.TryGetProperty("dateTime", out var sdt) && DateTimeOffset.TryParse(sdt.GetString(), out var parsedStart))
                {
                    startUtc = parsedStart.ToUniversalTime();
                    endUtc = endEl.TryGetProperty("dateTime", out var edt) && DateTimeOffset.TryParse(edt.GetString(), out var parsedEnd)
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
            ? new { date = payload.AllDayStartDate.Value.ToString("yyyy-MM-dd") }
            : new { dateTime = payload.StartAtUtc.ToString("o"), timeZone = payload.TimeZoneId };

        object endObj = payload.IsAllDay && payload.AllDayEndDate.HasValue
            ? new { date = payload.AllDayEndDate.Value.ToString("yyyy-MM-dd") }
            : new { dateTime = payload.EndAtUtc.ToString("o"), timeZone = payload.TimeZoneId };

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
                var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "(Sem titulo)" : "(Sem titulo)";
                var notes = item.TryGetProperty("notes", out var n) ? n.GetString() : null;
                var status = item.TryGetProperty("status", out var s) ? s.GetString() : "needsAction";
                DateOnly? due = null;
                if (item.TryGetProperty("due", out var d) && DateTimeOffset.TryParse(d.GetString(), out var parsedDue))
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
            due = payload.DueDate?.ToString("yyyy-MM-dd'T'00:00:00.000'Z'"),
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
