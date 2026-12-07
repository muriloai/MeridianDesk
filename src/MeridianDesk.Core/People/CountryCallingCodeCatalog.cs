namespace MeridianDesk.Core.People;

public sealed record CountryCallingCode(
    string IsoCode,
    string CountryName,
    string DialCode)
{
    public string DisplayLabel => $"{CountryName} ({DialCode})";

    public override string ToString() => DisplayLabel;
}

/// <summary>
/// International country calling code catalog (English country names) with seamless search
/// by country name, ISO-2 code, or numeric dial code (with or without '+').
/// </summary>
public static class CountryCallingCodeCatalog
{
    public const string DefaultDialCode = "+1";

    public static IReadOnlyList<CountryCallingCode> All { get; } =
    [
        new("AF", "Afghanistan", "+93"),
        new("AL", "Albania", "+355"),
        new("DZ", "Algeria", "+213"),
        new("AD", "Andorra", "+376"),
        new("AO", "Angola", "+244"),
        new("AR", "Argentina", "+54"),
        new("AM", "Armenia", "+374"),
        new("AU", "Australia", "+61"),
        new("AT", "Austria", "+43"),
        new("AZ", "Azerbaijan", "+994"),
        new("BS", "Bahamas", "+1242"),
        new("BH", "Bahrain", "+973"),
        new("BD", "Bangladesh", "+880"),
        new("BY", "Belarus", "+375"),
        new("BE", "Belgium", "+32"),
        new("BZ", "Belize", "+501"),
        new("BO", "Bolivia", "+591"),
        new("BA", "Bosnia and Herzegovina", "+387"),
        new("BR", "Brazil", "+55"),
        new("BG", "Bulgaria", "+359"),
        new("KH", "Cambodia", "+855"),
        new("CM", "Cameroon", "+237"),
        new("CA", "Canada", "+1"),
        new("CV", "Cape Verde", "+238"),
        new("CL", "Chile", "+56"),
        new("CN", "China", "+86"),
        new("CO", "Colombia", "+57"),
        new("CR", "Costa Rica", "+506"),
        new("HR", "Croatia", "+385"),
        new("CU", "Cuba", "+53"),
        new("CY", "Cyprus", "+357"),
        new("CZ", "Czech Republic", "+420"),
        new("DK", "Denmark", "+45"),
        new("DO", "Dominican Republic", "+1809"),
        new("EC", "Ecuador", "+593"),
        new("EG", "Egypt", "+20"),
        new("SV", "El Salvador", "+503"),
        new("EE", "Estonia", "+372"),
        new("ET", "Ethiopia", "+251"),
        new("FI", "Finland", "+358"),
        new("FR", "France", "+33"),
        new("GE", "Georgia", "+995"),
        new("DE", "Germany", "+49"),
        new("GH", "Ghana", "+233"),
        new("GR", "Greece", "+30"),
        new("GT", "Guatemala", "+502"),
        new("HN", "Honduras", "+504"),
        new("HK", "Hong Kong", "+852"),
        new("HU", "Hungary", "+36"),
        new("IS", "Iceland", "+354"),
        new("IN", "India", "+91"),
        new("ID", "Indonesia", "+62"),
        new("IR", "Iran", "+98"),
        new("IQ", "Iraq", "+964"),
        new("IE", "Ireland", "+353"),
        new("IL", "Israel", "+972"),
        new("IT", "Italy", "+39"),
        new("JM", "Jamaica", "+1876"),
        new("JP", "Japan", "+81"),
        new("JO", "Jordan", "+962"),
        new("KZ", "Kazakhstan", "+7"),
        new("KE", "Kenya", "+254"),
        new("KW", "Kuwait", "+965"),
        new("LV", "Latvia", "+371"),
        new("LB", "Lebanon", "+961"),
        new("LT", "Lithuania", "+370"),
        new("LU", "Luxembourg", "+352"),
        new("MO", "Macau", "+853"),
        new("MY", "Malaysia", "+60"),
        new("MT", "Malta", "+356"),
        new("MX", "Mexico", "+52"),
        new("MD", "Moldova", "+373"),
        new("MC", "Monaco", "+377"),
        new("MA", "Morocco", "+212"),
        new("MZ", "Mozambique", "+258"),
        new("NL", "Netherlands", "+31"),
        new("NZ", "New Zealand", "+64"),
        new("NI", "Nicaragua", "+505"),
        new("NG", "Nigeria", "+234"),
        new("NO", "Norway", "+47"),
        new("OM", "Oman", "+968"),
        new("PK", "Pakistan", "+92"),
        new("PA", "Panama", "+507"),
        new("PY", "Paraguay", "+595"),
        new("PE", "Peru", "+51"),
        new("PH", "Philippines", "+63"),
        new("PL", "Poland", "+48"),
        new("PT", "Portugal", "+351"),
        new("PR", "Puerto Rico", "+1787"),
        new("QA", "Qatar", "+974"),
        new("RO", "Romania", "+40"),
        new("RU", "Russia", "+7"),
        new("SA", "Saudi Arabia", "+966"),
        new("RS", "Serbia", "+381"),
        new("SG", "Singapore", "+65"),
        new("SK", "Slovakia", "+421"),
        new("SI", "Slovenia", "+386"),
        new("ZA", "South Africa", "+27"),
        new("KR", "South Korea", "+82"),
        new("ES", "Spain", "+34"),
        new("LK", "Sri Lanka", "+94"),
        new("SE", "Sweden", "+46"),
        new("CH", "Switzerland", "+41"),
        new("TW", "Taiwan", "+886"),
        new("TH", "Thailand", "+66"),
        new("TN", "Tunisia", "+216"),
        new("TR", "Turkey", "+90"),
        new("UA", "Ukraine", "+380"),
        new("AE", "United Arab Emirates", "+971"),
        new("GB", "United Kingdom", "+44"),
        new("US", "United States", "+1"),
        new("UY", "Uruguay", "+598"),
        new("UZ", "Uzbekistan", "+998"),
        new("VE", "Venezuela", "+58"),
        new("VN", "Vietnam", "+84")
    ];

    public static string NormalizeDialCode(string? dialCode)
    {
        if (string.IsNullOrWhiteSpace(dialCode))
            return DefaultDialCode;

        var digits = PhoneNormalizer.ExtractDigits(dialCode);
        if (digits.Length is < 1 or > 4)
            return DefaultDialCode;

        return $"+{digits}";
    }

    public static CountryCallingCode FindByDialCode(string? dialCode)
    {
        var normalized = NormalizeDialCode(dialCode);
        if (string.Equals(normalized, "+1", StringComparison.Ordinal))
        {
            return All.First(c => c.IsoCode == "US");
        }

        return All.FirstOrDefault(c => string.Equals(c.DialCode, normalized, StringComparison.Ordinal))
            ?? All.First(c => c.IsoCode == "US");
    }

    public static IReadOnlyList<CountryCallingCode> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return All;

        var trimmed = query.Trim();
        var queryDigits = PhoneNormalizer.ExtractDigits(trimmed);
        var normalizedName = PhoneNormalizer.NormalizeNameForComparison(trimmed);

        var matches = All.Where(country =>
        {
            if (!string.IsNullOrEmpty(normalizedName))
            {
                if (country.IsoCode.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (PhoneNormalizer.NormalizeNameForComparison(country.CountryName).Contains(normalizedName, StringComparison.Ordinal))
                    return true;
            }

            if (!string.IsNullOrEmpty(queryDigits))
            {
                var dialDigits = country.DialCode.TrimStart('+');
                if (dialDigits.StartsWith(queryDigits, StringComparison.Ordinal) ||
                    country.DialCode.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }).ToList();

        return matches;
    }
}
