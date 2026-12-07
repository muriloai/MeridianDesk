using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Subscriptions;

namespace MeridianDesk.App.Converters;

public sealed class CentsToBrlConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var cents = value switch
        {
            long l => l,
            int i => i,
            _ => 0L
        };
        return DomainPrimitives.FormatCurrency(cents);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AccountKindLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            PaymentAccountKind.CreditCard => Strings.Conv_AccountKindCreditCard,
            PaymentAccountKind.CompanyDirect => Strings.Conv_AccountKindCompanyDirect,
            PaymentAccountKind.StandaloneAccount => Strings.Conv_AccountKindStandalone,
            _ => Strings.Conv_AccountKindDefault
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ObligationMetaConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not FinancialObligation ob)
        {
            return string.Empty;
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(ob.VendorName))
        {
            parts.Add(ob.VendorName);
        }

        parts.Add(ob.TotalInstallments > 1
            ? Strings.Format(Strings.Conv_InstallmentOfFormat, ob.InstallmentNumber, ob.TotalInstallments)
            : Strings.Conv_SingleInstallment);

        parts.Add(Strings.Format(Strings.Conv_DueDatePrefixFormat, ob.DueDate));
        return string.Join("  •  ", parts);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionPayerGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Strings.Conv_SubGroupPaidBySelf : Strings.Conv_SubGroupPaidByThirdParty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionModalityLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub)
            return Strings.Conv_SubCycleMonthly;

        return (sub.PeriodUnit, Math.Max(1, sub.PeriodInterval)) switch
        {
            (RecurrenceUnit.Days, 7) => Strings.Conv_SubCycleWeekly,
            (RecurrenceUnit.Days, 15) => Strings.Conv_SubCycleBiweekly,
            (RecurrenceUnit.Days, 1) => Strings.Conv_SubCycleDaily,
            (RecurrenceUnit.Days, var d) => Strings.Format(Strings.Conv_SubCycleEveryNDays, d),
            (RecurrenceUnit.Months, 1) => Strings.Conv_SubCycleMonthly,
            (RecurrenceUnit.Months, 2) => Strings.Conv_SubCycleBimonthly,
            (RecurrenceUnit.Months, 3) => Strings.Conv_SubCycleQuarterly,
            (RecurrenceUnit.Months, 6) => Strings.Conv_SubCycleSemiannual,
            (RecurrenceUnit.Months, 12) => Strings.Conv_SubCycleAnnual,
            (RecurrenceUnit.Months, var m) => Strings.Format(Strings.Conv_SubCycleEveryNMonths, m),
            (RecurrenceUnit.Years, 1) => Strings.Conv_SubCycleAnnual,
            (RecurrenceUnit.Years, var y) => Strings.Format(Strings.Conv_SubCycleEveryNYears, y),
            _ => Strings.Conv_SubCycleMonthly
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionPayerTooltipConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub)
            return string.Empty;
        return sub.IsPaidBySelf
            ? Strings.Conv_SubTooltipSelf
            : Strings.Format(Strings.Conv_SubTooltipThirdParty, sub.PaidBy);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionModalityBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush AnnualBrush = BrushFactory.Frozen(109, 40, 217);
    private static readonly SolidColorBrush MultiMonthBrush = BrushFactory.Frozen(14, 116, 144);
    private static readonly SolidColorBrush MonthlyBrush = BrushFactory.Frozen(29, 78, 216);
    private static readonly SolidColorBrush ShortCycleBrush = BrushFactory.Frozen(4, 120, 87);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub)
            return MonthlyBrush;
        var interval = Math.Max(1, sub.PeriodInterval);
        if (sub.PeriodUnit == RecurrenceUnit.Years || (sub.PeriodUnit == RecurrenceUnit.Months && interval >= 12))
            return AnnualBrush;
        if (sub.PeriodUnit == RecurrenceUnit.Months && interval > 1)
            return MultiMonthBrush;
        if (sub.PeriodUnit == RecurrenceUnit.Days)
            return ShortCycleBrush;
        return MonthlyBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionModalityBgBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush AnnualBg = BrushFactory.Frozen(245, 243, 255);
    private static readonly SolidColorBrush MultiMonthBg = BrushFactory.Frozen(236, 254, 255);
    private static readonly SolidColorBrush MonthlyBg = BrushFactory.Frozen(239, 246, 255);
    private static readonly SolidColorBrush ShortCycleBg = BrushFactory.Frozen(236, 253, 245);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub)
            return MonthlyBg;
        var interval = Math.Max(1, sub.PeriodInterval);
        if (sub.PeriodUnit == RecurrenceUnit.Years || (sub.PeriodUnit == RecurrenceUnit.Months && interval >= 12))
            return AnnualBg;
        if (sub.PeriodUnit == RecurrenceUnit.Months && interval > 1)
            return MultiMonthBg;
        if (sub.PeriodUnit == RecurrenceUnit.Days)
            return ShortCycleBg;
        return MonthlyBg;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionRenewalBadgeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub)
            return string.Empty;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var diff = sub.NextRenewalDate.DayNumber - today.DayNumber;
        return diff switch
        {
            < 0 => Strings.Format(Strings.Conv_SubOverdueDaysFormat, -diff),
            0 => Strings.Conv_SubRenewsToday,
            1 => Strings.Conv_SubRenewsTomorrow,
            <= 7 => Strings.Format(Strings.Conv_SubInNDaysLongFormat, diff),
            <= 30 => Strings.Format(Strings.Conv_SubInNDaysShortFormat, diff),
            _ => string.Empty
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
