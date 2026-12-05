using System.Globalization;
using MeridianDesk.Core.Resources;

namespace MeridianDesk.Core.Common;

public static class DomainPrimitives
{
    public static readonly CultureInfo PtBrCulture = CultureInfo.GetCultureInfo("pt-BR");

    public static string FormatBrl(long cents)
    {
        var value = cents / 100m;
        return value.ToString("C2", PtBrCulture);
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
