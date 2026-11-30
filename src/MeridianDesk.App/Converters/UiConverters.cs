using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;

namespace MeridianDesk.App.Converters;

public static class InputAssist
{
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached(
            "Placeholder",
            typeof(string),
            typeof(InputAssist),
            new FrameworkPropertyMetadata(string.Empty));

    public static string GetPlaceholder(DependencyObject obj) => (string)obj.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject obj, string value) => obj.SetValue(PlaceholderProperty, value);
}

public static class NavAssist
{
    public static readonly DependencyProperty IconDataProperty =
        DependencyProperty.RegisterAttached(
            "IconData",
            typeof(Geometry),
            typeof(NavAssist),
            new FrameworkPropertyMetadata(null));

    public static Geometry? GetIconData(DependencyObject obj) => (Geometry?)obj.GetValue(IconDataProperty);
    public static void SetIconData(DependencyObject obj, Geometry? value) => obj.SetValue(IconDataProperty, value);

    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.RegisterAttached(
            "IsActive",
            typeof(bool),
            typeof(NavAssist),
            new FrameworkPropertyMetadata(false));

    public static bool GetIsActive(DependencyObject obj) => (bool)obj.GetValue(IsActiveProperty);
    public static void SetIsActive(DependencyObject obj, bool value) => obj.SetValue(IsActiveProperty, value);

    public static readonly DependencyProperty BadgeTextProperty =
        DependencyProperty.RegisterAttached(
            "BadgeText",
            typeof(string),
            typeof(NavAssist),
            new FrameworkPropertyMetadata(string.Empty));

    public static string GetBadgeText(DependencyObject obj) => (string)obj.GetValue(BadgeTextProperty);
    public static void SetBadgeText(DependencyObject obj, string value) => obj.SetValue(BadgeTextProperty, value);
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            _ => true
        };

        if (Invert)
        {
            hasValue = !hasValue;
        }

        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ZeroCountToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var count = value is int c ? c : 0;
        var isZero = count <= 0;
        if (Invert)
        {
            isZero = !isZero;
        }

        return isZero ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SectionActiveConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is AppSection current && parameter is string targetName &&
            Enum.TryParse<AppSection>(targetName, ignoreCase: true, out var target))
        {
            return current == target;
        }

        return false;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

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
        return DomainPrimitives.FormatBrl(cents);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InitialsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string s || string.IsNullOrWhiteSpace(s))
        {
            return "?";
        }

        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 1)
        {
            return char.ToUpperInvariant(parts[0][0]).ToString();
        }

        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PersonSummaryConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Person p)
        {
            return string.Empty;
        }

        var segments = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(p.Nickname))
        {
            segments.Add(p.Nickname);
        }

        var phone = p.Phones.FirstOrDefault()?.NormalizedE164 ?? p.Phones.FirstOrDefault()?.RawNumber;
        if (!string.IsNullOrWhiteSpace(phone))
        {
            segments.Add(phone);
        }

        if (p.BirthdayDay.HasValue && p.BirthdayMonth.HasValue)
        {
            segments.Add($"Aniv. {p.BirthdayDay.Value:D2}/{p.BirthdayMonth.Value:D2}");
        }

        return segments.Count > 0 ? string.Join("  •  ", segments) : "Registro local";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AccountKindLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            PaymentAccountKind.CreditCard => "Cartão de Crédito",
            PaymentAccountKind.CompanyDirect => "Cobrança Direta",
            PaymentAccountKind.StandaloneAccount => "Conta Avulsa",
            _ => "Conta"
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
            ? $"Parcela {ob.InstallmentNumber}/{ob.TotalInstallments}"
            : "Cota única");

        parts.Add($"Vencimento {ob.DueDate:dd/MM/yyyy}");
        return string.Join("  •  ", parts);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ScheduleEventTimeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ScheduleEvent ev)
        {
            return string.Empty;
        }

        if (ev.IsAllDay && ev.AllDayStartDate.HasValue)
        {
            return $"{ev.AllDayStartDate.Value:dd/MM/yyyy}  •  Dia inteiro";
        }

        var startLocal = ev.StartAtUtc.ToLocalTime();
        var endLocal = ev.EndAtUtc.ToLocalTime();
        return $"{startLocal:dd/MM/yyyy}  •  {startLocal:HH:mm} às {endLocal:HH:mm}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AlertSourceBadgeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            AlertSourceKind.Birthday => "Aniversário",
            AlertSourceKind.Event => "Compromisso",
            AlertSourceKind.Task => "Tarefa",
            AlertSourceKind.FinanceObligation => "Financeiro",
            AlertSourceKind.Subscription => "Assinatura",
            _ => "Geral"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InitialLetterGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string s && !string.IsNullOrWhiteSpace(s))
        {
            var c = char.ToUpperInvariant(s.Trim()[0]);
            return char.IsLetter(c) ? c.ToString() : "#";
        }

        return "#";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class TaskStatusGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "Concluídas" : "Pendentes";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class TaskToggleLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "Reabrir" : "Concluir";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
}

public sealed class PersonHasPhonesVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Person p && p.Phones.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PersonHasOriginVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Person p && (p.Emails.Count > 0 || p.Provenances.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PersonHasExtrasVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Person p && (p.Phones.Count > 0 || p.Emails.Count > 0 || p.Provenances.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EventDateGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is DateTimeOffset dto)
        {
            var localDate = dto.ToLocalTime().Date;
            var dayName = DomainPrimitives.PtBrCulture.DateTimeFormat.GetDayName(localDate.DayOfWeek);
            if (!string.IsNullOrEmpty(dayName))
            {
                dayName = char.ToUpper(dayName[0], DomainPrimitives.PtBrCulture) + dayName[1..];
            }

            return $"{localDate:dd/MM/yyyy}  •  {dayName}";
        }

        return "Agenda";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionPayerGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "Pagas por mim" : "Pagas por terceiros";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AlertSourceGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            AlertSourceKind.FinanceObligation => "Financeiro",
            AlertSourceKind.Birthday => "Aniversários",
            AlertSourceKind.Event or AlertSourceKind.Task => "Agenda e Tarefas",
            AlertSourceKind.Subscription => "Assinaturas",
            _ => "Outros"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class NoteGroupTitleConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<Guid, string> GroupNames = new();

    public static void RegisterGroups(IEnumerable<NoteGroup> groups)
    {
        foreach (var g in groups)
        {
            GroupNames[g.Id] = g.Name;
        }
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is Guid id && GroupNames.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return "Gerais";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
