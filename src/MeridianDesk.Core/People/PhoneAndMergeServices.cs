using System.Globalization;
using System.Text;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Sync;

namespace MeridianDesk.Core.People;

public static class PhoneNormalizer
{
    private static string _activeDefaultCountryCallingCode = CountryCallingCodeCatalog.DefaultDialCode;

    public static string ActiveDefaultCountryCallingCode => _activeDefaultCountryCallingCode;

    public static void SetDefaultCountryCallingCode(string? dialCode)
    {
        _activeDefaultCountryCallingCode = CountryCallingCodeCatalog.NormalizeDialCode(dialCode);
    }

    public static (string? NormalizedE164, bool NeedsRegionCorrection) Normalize(
        string rawNumber,
        string? defaultCountryCallingCode = null)
    {
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            return (null, true);
        }

        var trimmed = rawNumber.Trim();
        var hasPlus = trimmed.StartsWith('+');
        var digits = ExtractDigits(trimmed);

        if (digits.Length < 10)
        {
            return (null, true);
        }

        if (hasPlus)
        {
            return digits.Length is >= 10 and <= 15
                ? ($"+{digits}", false)
                : (null, true);
        }

        var fallbackDial = CountryCallingCodeCatalog.NormalizeDialCode(
            defaultCountryCallingCode ?? _activeDefaultCountryCallingCode);
        var fallbackDigits = fallbackDial.TrimStart('+');

        // Numbers already prefixed with Brazil 55 (12-13 digits) or valid NANP 1 + [2-9]XXXXXXXXX (11 digits) without '+'
        if (digits.StartsWith("55", StringComparison.Ordinal) && digits.Length is 12 or 13)
        {
            return ($"+{digits}", false);
        }

        if (fallbackDigits == "1" && digits.Length == 11 && digits[0] == '1' && digits[1] is >= '2' and <= '9')
        {
            return ($"+{digits}", false);
        }

        if (fallbackDigits.Length >= 2 &&
            digits.StartsWith(fallbackDigits, StringComparison.Ordinal) &&
            digits.Length is >= 12 and <= 15)
        {
            return ($"+{digits}", false);
        }

        // Local number (10 or 11 digits) lacks explicit country code
        if (digits.Length is 10 or 11)
        {
            return ($"{fallbackDial}{digits}", true);
        }

        return (null, true);
    }

    public static string ExtractDigits(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsDigit(ch))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    public static string NormalizeNameForComparison(string name)
    {
        var decomposed = (name ?? string.Empty).Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark &&
                (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch)))
            {
                sb.Append(ch);
            }
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static string GetInitialGroupLetter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "#";
        }

        var trimmed = value.Trim();
        var firstCluster = trimmed[0].ToString().Normalize(NormalizationForm.FormD);
        foreach (var ch in firstCluster)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                var upper = char.ToUpperInvariant(ch);
                return upper is >= 'A' and <= 'Z' ? upper.ToString() : "#";
            }
        }

        return "#";
    }

    public static bool MatchesContactSearch(
        Person person,
        string? rawQuery,
        ContactSearchMatchMode mode = ContactSearchMatchMode.Contains)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return true;
        }

        var normQuery = NormalizeNameForComparison(rawQuery);
        if (string.IsNullOrWhiteSpace(normQuery))
        {
            return true;
        }

        var normName = NormalizeNameForComparison(person.FullName);
        var normNick = NormalizeNameForComparison(person.Nickname ?? string.Empty);

        return mode switch
        {
            ContactSearchMatchMode.StartsWith =>
                normName.StartsWith(normQuery, StringComparison.Ordinal) ||
                (normNick.Length > 0 && normNick.StartsWith(normQuery, StringComparison.Ordinal)),

            ContactSearchMatchMode.EndsWith =>
                normName.EndsWith(normQuery, StringComparison.Ordinal) ||
                (normNick.Length > 0 && normNick.EndsWith(normQuery, StringComparison.Ordinal)),

            _ => MatchesAllTermsAnywhere(person, normName, normNick, normQuery)
        };
    }

    private static bool MatchesAllTermsAnywhere(
        Person person,
        string normName,
        string normNick,
        string normQuery)
    {
        var terms = normQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var term in terms)
        {
            var matched =
                normName.Contains(term, StringComparison.Ordinal) ||
                (normNick.Length > 0 && normNick.Contains(term, StringComparison.Ordinal)) ||
                person.Emails.Any(e => NormalizeEmail(e.Email).Contains(term, StringComparison.Ordinal)) ||
                person.Phones.Any(p => ExtractDigits(p.NormalizedE164 ?? p.RawNumber).Contains(term, StringComparison.Ordinal));

            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsMobileLabel(string? label) =>
        string.Equals(label, "Celular", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(label, "Mobile", StringComparison.OrdinalIgnoreCase);

    public static bool IsLandlineLabel(string? label) =>
        string.Equals(label, "Fixo", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(label, "Landline", StringComparison.OrdinalIgnoreCase);

    public static Result<Uri> TryBuildWhatsAppUri(PersonPhone phone)
    {
        if (!phone.IsWhatsApp)
        {
            return Result<Uri>.Fail(MeridianDesk.Core.Resources.Strings.Core_WhatsAppNotEnabled);
        }

        if (phone.NeedsRegionCorrection || string.IsNullOrWhiteSpace(phone.NormalizedE164))
        {
            return Result<Uri>.Fail(MeridianDesk.Core.Resources.Strings.Core_WhatsAppMissingRegion);
        }

        var digits = ExtractDigits(phone.NormalizedE164);
        if (digits.Length < 10)
        {
            return Result<Uri>.Fail(MeridianDesk.Core.Resources.Strings.Core_WhatsAppIncompleteIntl);
        }

        return Result<Uri>.Ok(new Uri($"https://wa.me/{digits}"));
    }

    public static string FormatBrDisplay(string rawNumber, string? label = null)
    {
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            return string.Empty;
        }

        var trimmed = rawNumber.Trim();
        var digits = ExtractDigits(trimmed);
        if (IsLandlineLabel(label))
        {
            if (digits.Length == 10)
            {
                return $"({digits[..2]}) {digits.Substring(2, 4)}-{digits[6..]}";
            }
            return trimmed;
        }

        if (digits.Length == 11)
        {
            return $"({digits[..2]}) {digits.Substring(2, 5)}-{digits[7..]}";
        }
        if (digits.Length == 10)
        {
            return $"({digits[..2]}) {digits.Substring(2, 4)}-{digits[6..]}";
        }
        if (digits.StartsWith("55", StringComparison.Ordinal) && digits.Length == 13)
        {
            return $"+55 ({digits.Substring(2, 2)}) {digits.Substring(4, 5)}-{digits[9..]}";
        }
        if (digits.StartsWith("55", StringComparison.Ordinal) && digits.Length == 12)
        {
            return $"+55 ({digits.Substring(2, 2)}) {digits.Substring(4, 4)}-{digits[8..]}";
        }
        if (digits.StartsWith("1", StringComparison.Ordinal) && digits.Length == 11)
        {
            return $"+1 ({digits.Substring(1, 3)}) {digits.Substring(4, 3)}-{digits[7..]}";
        }

        return trimmed;
    }

    public static string FormatDisplay(string? rawNumber, string? label = null) =>
        FormatBrDisplay(rawNumber ?? string.Empty, label);
}

public sealed record ImportedContactCandidate(
    ContactSourceKind SourceKind,
    string ExternalAccountId,
    string ExternalRecordId,
    string? ETag,
    string FullName,
    string? Nickname,
    int? BirthdayMonth,
    int? BirthdayDay,
    int? BirthdayYear,
    IReadOnlyList<(string Number, string Label)> Phones,
    IReadOnlyList<(string Email, string Label)> Emails,
    IReadOnlyList<(string Address, string Label)> Addresses,
    IReadOnlyList<(string Platform, string HandleOrUrl, string? ExternalId)> SocialProfiles,
    string? Notes);

public enum FieldMergeChoice
{
    KeepLocal = 0,
    UseImported = 1
}

public sealed record ContactMergeRequest(
    FieldMergeChoice NameChoice,
    FieldMergeChoice NicknameChoice,
    FieldMergeChoice BirthdayChoice,
    IReadOnlySet<string> SelectedPhoneDigits,
    IReadOnlySet<string> SelectedNormalizedEmails,
    IReadOnlySet<string> SelectedAddresses,
    IReadOnlySet<string> SelectedSocialHandles,
    bool AppendImportedNotes,
    bool QueuePushToGoogle);

public static class ContactMergeRules
{
    public static void ApplyMerge(
        Person target,
        ImportedContactCandidate imported,
        ContactMergeRequest request,
        DateTimeOffset nowUtc)
    {
        if (request.NameChoice == FieldMergeChoice.UseImported && !string.IsNullOrWhiteSpace(imported.FullName))
        {
            target.FullName = imported.FullName.Trim();
        }

        if (request.NicknameChoice == FieldMergeChoice.UseImported)
        {
            target.Nickname = string.IsNullOrWhiteSpace(imported.Nickname) ? target.Nickname : imported.Nickname.Trim();
        }

        if (request.BirthdayChoice == FieldMergeChoice.UseImported && imported.BirthdayMonth.HasValue && imported.BirthdayDay.HasValue)
        {
            target.BirthdayMonth = imported.BirthdayMonth;
            target.BirthdayDay = imported.BirthdayDay;
            target.BirthdayYear = imported.BirthdayYear;
        }

        // Multivalued fields: union filtered by user selection
        foreach (var (number, label) in imported.Phones)
        {
            var (normalized, needsFix) = PhoneNormalizer.Normalize(number);
            var key = PhoneNormalizer.ExtractDigits(normalized ?? number);
            if (!request.SelectedPhoneDigits.Contains(key))
            {
                continue;
            }

            var exists = target.Phones.Any(p =>
                PhoneNormalizer.ExtractDigits(p.NormalizedE164 ?? p.RawNumber) == key);
            if (!exists)
            {
                target.Phones.Add(new PersonPhone
                {
                    PersonId = target.Id,
                    RawNumber = number.Trim(),
                    NormalizedE164 = normalized,
                    Label = string.IsNullOrWhiteSpace(label) ? "Importado" : label,
                    NeedsRegionCorrection = needsFix
                });
            }
        }

        foreach (var (email, label) in imported.Emails)
        {
            var norm = PhoneNormalizer.NormalizeEmail(email);
            if (!request.SelectedNormalizedEmails.Contains(norm))
            {
                continue;
            }

            if (!target.Emails.Any(e => e.NormalizedEmail == norm))
            {
                target.Emails.Add(new PersonEmail
                {
                    PersonId = target.Id,
                    Email = email.Trim(),
                    NormalizedEmail = norm,
                    Label = string.IsNullOrWhiteSpace(label) ? "Importado" : label
                });
            }
        }

        foreach (var (address, label) in imported.Addresses)
        {
            var trimmed = address.Trim();
            if (!request.SelectedAddresses.Contains(trimmed))
            {
                continue;
            }

            if (!target.Addresses.Any(a => string.Equals(a.AddressText, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                target.Addresses.Add(new PersonAddress
                {
                    PersonId = target.Id,
                    AddressText = trimmed,
                    Label = string.IsNullOrWhiteSpace(label) ? "Importado" : label
                });
            }
        }

        foreach (var (platform, handle, extId) in imported.SocialProfiles)
        {
            var trimmed = handle.Trim();
            if (!request.SelectedSocialHandles.Contains(trimmed))
            {
                continue;
            }

            if (!target.SocialProfiles.Any(s =>
                string.Equals(s.Platform, platform, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.HandleOrUrl, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                target.SocialProfiles.Add(new PersonSocialProfile
                {
                    PersonId = target.Id,
                    Platform = platform,
                    HandleOrUrl = trimmed,
                    ExternalId = extId
                });
            }
        }

        if (request.AppendImportedNotes && !string.IsNullOrWhiteSpace(imported.Notes))
        {
            target.Notes = string.IsNullOrWhiteSpace(target.Notes)
                ? imported.Notes.Trim()
                : $"{target.Notes.Trim()}\n\n{imported.Notes.Trim()}";
        }

        var provenance = target.Provenances.FirstOrDefault(p =>
            p.SourceKind == imported.SourceKind &&
            p.ExternalAccountId == imported.ExternalAccountId &&
            p.ExternalRecordId == imported.ExternalRecordId);

        if (provenance is null)
        {
            target.Provenances.Add(new PersonProvenance
            {
                PersonId = target.Id,
                SourceKind = imported.SourceKind,
                ExternalAccountId = imported.ExternalAccountId,
                ExternalRecordId = imported.ExternalRecordId,
                RemoteETag = imported.ETag,
                SyncState = request.QueuePushToGoogle ? SyncState.Pending : SyncState.Synced,
                LastSyncedAtUtc = nowUtc
            });
        }
        else
        {
            provenance.RemoteETag = imported.ETag ?? provenance.RemoteETag;
            provenance.LastSyncedAtUtc = nowUtc;
            if (request.QueuePushToGoogle)
            {
                provenance.SyncState = SyncState.Pending;
            }
        }

        target.UpdatedAtUtc = nowUtc;
    }
}
