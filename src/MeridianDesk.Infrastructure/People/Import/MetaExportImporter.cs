using System.IO.Compression;
using System.Text.Json;
using MeridianDesk.Core.People;

namespace MeridianDesk.Infrastructure.People.Import;

public sealed record MetaParseResult(
    string FormatName,
    IReadOnlyList<string> RecognizedFields,
    IReadOnlyList<string> IncompatibleSections,
    IReadOnlyList<ImportedContactCandidate> Candidates);

public static class MetaExportImporter
{
    public static MetaParseResult ParseFile(string path, string externalAccountId = "meta-local")
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(MeridianDesk.Core.Resources.Strings.Import_MetaFileNotFound, path);
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".zip")
        {
            return ParseZip(path, externalAccountId);
        }

        if (ext == ".json")
        {
            var json = File.ReadAllText(path);
            return ParseJsonContent(Path.GetFileName(path), json, externalAccountId);
        }

        return new MetaParseResult(
            MeridianDesk.Core.Resources.Strings.Import_UnsupportedFormat,
            [],
            [Path.GetFileName(path)],
            []);
    }

    private static MetaParseResult ParseZip(string zipPath, string externalAccountId)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var recognizedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incompatible = new List<string>();
        var candidates = new List<ImportedContactCandidate>();

        foreach (var entry in archive.Entries)
        {
            if (entry.Length == 0 || !entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            var parsed = ParseJsonContent(entry.FullName, json, externalAccountId);

            foreach (var f in parsed.RecognizedFields)
                recognizedFields.Add(f);
            incompatible.AddRange(parsed.IncompatibleSections);
            candidates.AddRange(parsed.Candidates);
        }

        return new MetaParseResult(
            MeridianDesk.Core.Resources.Strings.Import_MetaZip,
            recognizedFields.OrderBy(x => x).ToList(),
            incompatible,
            candidates);
    }

    public static MetaParseResult ParseJsonContent(string entryName, string json, string externalAccountId = "meta-local")
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var incompatible = new List<string>();
        var candidates = new List<ImportedContactCandidate>();
        var format = MeridianDesk.Core.Resources.Strings.Import_MetaJson;

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("friends_v2", out var friendsEl) && friendsEl.ValueKind == JsonValueKind.Array)
            {
                format = MeridianDesk.Core.Resources.Strings.Import_FacebookFriends;
                fields.Add(MeridianDesk.Core.Resources.Strings.Core_FieldName);
                fields.Add(MeridianDesk.Core.Resources.Strings.Import_FacebookProfile);
                foreach (var item in friendsEl.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    var ts = item.TryGetProperty("timestamp", out var t) ? t.ToString() : name;
                    candidates.Add(new ImportedContactCandidate(
                        ContactSourceKind.MetaFacebook,
                        externalAccountId,
                        $"fb:friend:{name}:{ts}",
                        null,
                        name,
                        null,
                        null, null, null,
                        [], [], [],
                        [("Facebook", name, $"fb:{name}")],
                        null));
                }
            }
            else if (root.TryGetProperty("address_book_v2", out var abEl) || root.TryGetProperty("address_book", out abEl))
            {
                format = MeridianDesk.Core.Resources.Strings.Import_MetaAddressBook;
                if (abEl.TryGetProperty("address_book", out var inner))
                    abEl = inner;
                if (abEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in abEl.EnumerateArray())
                    {
                        var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (string.IsNullOrWhiteSpace(name))
                            continue;
                        fields.Add(MeridianDesk.Core.Resources.Strings.Core_FieldName);

                        var phones = new List<(string, string)>();
                        var emails = new List<(string, string)>();
                        if (item.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var d in details.EnumerateArray())
                            {
                                var contactPoint = d.TryGetProperty("contact_point", out var cp) ? cp.GetString() : null;
                                if (string.IsNullOrWhiteSpace(contactPoint))
                                    continue;
                                if (contactPoint.Contains('@'))
                                {
                                    fields.Add("E-mail");
                                    emails.Add((contactPoint, "Meta"));
                                }
                                else
                                {
                                    fields.Add("Telefone");
                                    phones.Add((contactPoint, "Meta"));
                                }
                            }
                        }

                        candidates.Add(new ImportedContactCandidate(
                            ContactSourceKind.MetaFacebook,
                            externalAccountId,
                            $"meta:ab:{name}:{phones.FirstOrDefault().Item1 ?? emails.FirstOrDefault().Item1}",
                            null,
                            name,
                            null,
                            null, null, null,
                            phones, emails, [], [], null));
                    }
                }
            }
            else if (root.TryGetProperty("relationships_following", out var igFollowing) ||
                     root.TryGetProperty("relationships_followers", out igFollowing))
            {
                format = MeridianDesk.Core.Resources.Strings.Import_InstagramConnections;
                ParseInstagramList(igFollowing, externalAccountId, fields, candidates);
            }
            else
            {
                incompatible.Add(entryName);
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            format = MeridianDesk.Core.Resources.Strings.Import_InstagramList;
            ParseInstagramList(root, externalAccountId, fields, candidates);
            if (candidates.Count == 0)
            {
                incompatible.Add(entryName);
            }
        }
        else
        {
            incompatible.Add(entryName);
        }

        return new MetaParseResult(format, fields.OrderBy(x => x).ToList(), incompatible, candidates);
    }

    private static void ParseInstagramList(
        JsonElement arrayEl,
        string externalAccountId,
        HashSet<string> fields,
        List<ImportedContactCandidate> candidates)
    {
        if (arrayEl.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in arrayEl.EnumerateArray())
        {
            if (!item.TryGetProperty("string_list_data", out var listData) || listData.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var entry in listData.EnumerateArray())
            {
                var handle = entry.TryGetProperty("value", out var v) ? v.GetString() : null;
                var href = entry.TryGetProperty("href", out var h) ? h.GetString() : null;
                var name = string.IsNullOrWhiteSpace(handle) ? href : handle;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                fields.Add(MeridianDesk.Core.Resources.Strings.Core_FieldName);
                fields.Add(MeridianDesk.Core.Resources.Strings.Import_InstagramProfile);
                candidates.Add(new ImportedContactCandidate(
                    ContactSourceKind.MetaInstagram,
                    externalAccountId,
                    $"ig:{name}",
                    null,
                    name,
                    handle,
                    null, null, null,
                    [], [], [],
                    [("Instagram", href ?? $"@{handle}", $"ig:{name}")],
                    null));
            }
        }
    }
}
