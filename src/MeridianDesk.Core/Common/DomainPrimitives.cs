using System.Globalization;
using MeridianDesk.Core.Resources;

namespace MeridianDesk.Core.Common;

public sealed record CurrencyOption(
    string Code,
    string Symbol,
    string CultureName,
    string DisplayName)
{
    public override string ToString() => DisplayName;
}

public static class DomainPrimitives
{
    public const string DefaultCurrencyCode = "USD";

    public static readonly CultureInfo PtBrCulture = CultureInfo.GetCultureInfo("pt-BR");
    public static readonly CultureInfo EnUsCulture = CultureInfo.GetCultureInfo("en-US");

    public static IReadOnlyList<CurrencyOption> SupportedCurrencies { get; } =
    [
        new("USD", "$", "en-US", "USD ($)"),
        new("EUR", "€", "de-DE", "EUR (€)"),
        new("GBP", "£", "en-GB", "GBP (£)"),
        new("BRL", "R$", "pt-BR", "BRL (R$)"),
        new("CAD", "CA$", "en-CA", "CAD ($)"),
        new("AUD", "A$", "en-AU", "AUD ($)"),
        new("CHF", "CHF", "de-CH", "CHF"),
        new("JPY", "¥", "ja-JP", "JPY (¥)"),
        new("MXN", "MX$", "es-MX", "MXN ($)"),
        new("ARS", "ARS", "es-AR", "ARS ($)"),
        new("CLP", "CLP", "es-CL", "CLP ($)"),
        new("COP", "COP", "es-CO", "COP ($)"),
        new("INR", "₹", "en-IN", "INR (₹)")
    ];

    private static string _activeCurrencyCode = DefaultCurrencyCode;

    public static string ActiveCurrencyCode => _activeCurrencyCode;

    public static string NormalizeCurrencyCode(string? currencyCode)
    {
        if (string.IsNullOrWhiteSpace(currencyCode))
            return DefaultCurrencyCode;

        var trimmed = currencyCode.Trim().ToUpperInvariant();
        foreach (var opt in SupportedCurrencies)
        {
            if (string.Equals(opt.Code, trimmed, StringComparison.OrdinalIgnoreCase))
                return opt.Code;
        }
        return DefaultCurrencyCode;
    }

    public static void SetActiveCurrency(string? currencyCode)
    {
        _activeCurrencyCode = NormalizeCurrencyCode(currencyCode);
    }

    public static CultureInfo GetCurrencyCulture(string? currencyCode = null)
    {
        var code = NormalizeCurrencyCode(currencyCode ?? _activeCurrencyCode);
        foreach (var opt in SupportedCurrencies)
        {
            if (string.Equals(opt.Code, code, StringComparison.OrdinalIgnoreCase))
                return CultureInfo.GetCultureInfo(opt.CultureName);
        }
        return EnUsCulture;
    }

    public static string FormatCurrency(long cents, string? currencyCode = null)
    {
        var value = cents / 100m;
        var culture = GetCurrencyCulture(currencyCode);
        return value.ToString("C2", culture);
    }

    public static string FormatBrl(long cents)
    {
        var value = cents / 100m;
        return value.ToString("C2", PtBrCulture);
    }

    public static bool TryParseCurrencyToCents(string? input, out long cents)
    {
        cents = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var clean = input.Trim();
        foreach (var token in new[] { "R$", "CA$", "US$", "MX$", "A$", "USD", "BRL", "EUR", "GBP", "CAD", "AUD", "CHF", "JPY", "MXN", "ARS", "CLP", "COP", "INR", "$", "€", "£", "¥", "₹" })
        {
            clean = clean.Replace(token, string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        clean = clean.Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return false;

        var hasComma = clean.Contains(',');
        var hasDot = clean.Contains('.');

        if (hasComma && hasDot)
        {
            var lastComma = clean.LastIndexOf(',');
            var lastDot = clean.LastIndexOf('.');
            var culture = lastComma > lastDot ? PtBrCulture : CultureInfo.InvariantCulture;
            if (decimal.TryParse(clean, NumberStyles.Number, culture, out var mixedVal))
            {
                cents = (long)Math.Round(mixedVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        if (hasComma)
        {
            var commaIndex = clean.LastIndexOf(',');
            var digitsAfterComma = clean.Length - commaIndex - 1;
            var culture = digitsAfterComma is 1 or 2 ? PtBrCulture : CultureInfo.InvariantCulture;
            if (decimal.TryParse(clean, NumberStyles.Number, culture, out var commaVal))
            {
                cents = (long)Math.Round(commaVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        if (hasDot)
        {
            var dotIndex = clean.LastIndexOf('.');
            var digitsAfterDot = clean.Length - dotIndex - 1;
            var culture = digitsAfterDot is 1 or 2 ? CultureInfo.InvariantCulture : PtBrCulture;
            if (decimal.TryParse(clean, NumberStyles.Number, culture, out var dotVal))
            {
                cents = (long)Math.Round(dotVal * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
            return false;
        }

        if (decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out var intVal))
        {
            cents = (long)Math.Round(intVal * 100m, MidpointRounding.AwayFromZero);
            return true;
        }

        return false;
    }

    public static IReadOnlyList<long> SplitInstallments(long totalCents, int installmentCount)
    {
        if (installmentCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(installmentCount), Strings.Core_InstallmentCountPositive);
        }

        var baseCents = totalCents / installmentCount;
        var remainder = totalCents % installmentCount;
        var sign = remainder < 0 ? -1 : 1;
        var absRemainder = Math.Abs(remainder);

        var result = new long[installmentCount];
        for (var i = 0; i < installmentCount; i++)
        {
            result[i] = baseCents + (i < absRemainder ? sign : 0);
        }

        return result;
    }

    public static DateOnly ResolveBirthdayForYear(int month, int day, int year)
    {
        if (month == 2 && day == 29 && !DateTime.IsLeapYear(year))
        {
            return new DateOnly(year, 2, 28);
        }

        var daysInMonth = DateTime.DaysInMonth(year, month);
        return new DateOnly(year, month, Math.Min(day, daysInMonth));
    }

    public static DateOnly ResolveDayInMonth(int year, int month, int desiredDay)
    {
        var daysInMonth = DateTime.DaysInMonth(year, month);
        return new DateOnly(year, month, Math.Clamp(desiredDay, 1, daysInMonth));
    }

    public static DateOnly GetStartOfWeek(DateOnly date, DayOfWeek weekStart = DayOfWeek.Monday)
    {
        var diff = (7 + (date.DayOfWeek - weekStart)) % 7;
        return date.AddDays(-diff);
    }
}

public readonly record struct Result(bool IsSuccess, string? ErrorMessage)
{
    public static Result Ok() => new(true, null);
    public static Result Fail(string errorMessage) => new(false, errorMessage);
}

public readonly record struct Result<T>(bool IsSuccess, T? Value, string? ErrorMessage)
{
    public static Result<T> Ok(T value) => new(true, value, null);
    public static Result<T> Fail(string errorMessage) => new(false, default, errorMessage);
}
