using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Today;
namespace MeridianDesk.App.Converters;

public sealed class OwnerAccountLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var ownerId = values.Length > 0 && values[0] is Guid id ? id : (Guid?)null;
        if (ownerId is null) return "Local";
        if (values.Length > 1 && values[1] is IEnumerable<ConnectedAccount> accounts)
        {
            var account = accounts.FirstOrDefault(item => item.Id == ownerId.Value);
            if (account is not null) return string.IsNullOrWhiteSpace(account.UserLabel) ? account.Email : account.UserLabel;
        }
        return ownerId.Value.ToString("D");
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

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

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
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

        return segments.Count > 0 ? string.Join("  •  ", segments) : string.Empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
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

public sealed class PersonHasAddressesVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Person p && p.Addresses.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PersonHasSocialVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Person p && p.SocialProfiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PersonHasExtrasVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Person p && (p.Phones.Count > 0 || p.Emails.Count > 0 || p.Addresses.Count > 0 || p.SocialProfiles.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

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

public sealed class ScheduleEventHourRangeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ScheduleEvent ev)
        {
            return string.Empty;
        }

        if (ev.IsAllDay)
        {
            return "Dia inteiro";
        }

        var startLocal = ev.StartAtUtc.ToLocalTime();
        var endLocal = ev.EndAtUtc.ToLocalTime();
        return $"{startLocal:HH:mm} – {endLocal:HH:mm}";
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

public sealed class AlertKindAccentBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush TaskBrush = BrushFactory.Frozen(37, 99, 235);
    private static readonly SolidColorBrush EventBrush = BrushFactory.Frozen(8, 145, 178);
    private static readonly SolidColorBrush FinanceBrush = BrushFactory.Frozen(5, 150, 105);
    private static readonly SolidColorBrush OverdueBrush = BrushFactory.Frozen(220, 38, 38);
    private static readonly SolidColorBrush SubBrush = BrushFactory.Frozen(124, 58, 237);
    private static readonly SolidColorBrush BirthdayBrush = BrushFactory.Frozen(219, 39, 119);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is TodayAttentionItem item)
        {
            if (item.IsOverdue) return OverdueBrush;
            value = item.SourceKind;
        }

        return value switch
        {
            AlertSourceKind.Task => TaskBrush,
            AlertSourceKind.Event => EventBrush,
            AlertSourceKind.FinanceObligation => FinanceBrush,
            AlertSourceKind.Subscription => SubBrush,
            AlertSourceKind.Birthday => BirthdayBrush,
            _ => TaskBrush
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AlertKindTintBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush TaskTint = BrushFactory.Frozen(239, 246, 255);
    private static readonly SolidColorBrush EventTint = BrushFactory.Frozen(236, 254, 255);
    private static readonly SolidColorBrush FinanceTint = BrushFactory.Frozen(236, 253, 245);
    private static readonly SolidColorBrush OverdueTint = BrushFactory.Frozen(254, 242, 242);
    private static readonly SolidColorBrush SubTint = BrushFactory.Frozen(245, 243, 255);
    private static readonly SolidColorBrush BirthdayTint = BrushFactory.Frozen(253, 242, 248);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is TodayAttentionItem item)
        {
            if (item.IsOverdue) return OverdueTint;
            value = item.SourceKind;
        }

        return value switch
        {
            AlertSourceKind.Task => TaskTint,
            AlertSourceKind.Event => EventTint,
            AlertSourceKind.FinanceObligation => FinanceTint,
            AlertSourceKind.Subscription => SubTint,
            AlertSourceKind.Birthday => BirthdayTint,
            _ => TaskTint
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

file static class BrushFactory
{
    public static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class AlertKindGeometryConverter : IValueConverter
{
    private static readonly Geometry TaskGeom = Geometry.Parse("M9,11 L12,14 L22,4 M21,12 V19 A2,2 0 0,1 19,21 H5 A2,2 0 0,1 3,19 V5 A2,2 0 0,1 5,3 H16");
    private static readonly Geometry EventGeom = Geometry.Parse("M19,4 H5 A2,2 0 0,0 3,6 V20 A2,2 0 0,0 5,22 H19 A2,2 0 0,0 21,20 V6 A2,2 0 0,0 19,4 Z M16,2 V6 M8,2 V6 M3,10 H21");
    private static readonly Geometry FinanceGeom = Geometry.Parse("M21,12 V7 A2,2 0 0,0 19,5 H5 A2,2 0 0,0 3,7 V17 A2,2 0 0,0 5,19 H19 A2,2 0 0,0 21,17 V12 Z M16,12 H21 V15 H16 A1.5,1.5 0 0,1 16,12 Z");
    private static readonly Geometry SubGeom = Geometry.Parse("M17,2 L21,6 L17,10 M3,11 V9 A4,4 0 0,1 7,5 H21 M7,22 L3,18 L7,14 M21,13 V15 A4,4 0 0,1 17,19 H3");
    private static readonly Geometry BirthdayGeom = Geometry.Parse("M20,12 V22 H4 V12 M22,7 H2 V12 H22 V7 Z M12,22 V7 M12,7 H7.5 A2.5,2.5 0 0,1 7.5,2 C11,2 12,7 12,7 Z M12,7 H16.5 A2.5,2.5 0 0,0 16.5,2 C13,2 12,7 12,7 Z");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is TodayAttentionItem item)
        {
            value = item.SourceKind;
        }

        return value switch
        {
            AlertSourceKind.Task => TaskGeom,
            AlertSourceKind.Event => EventGeom,
            AlertSourceKind.FinanceObligation => FinanceGeom,
            AlertSourceKind.Subscription => SubGeom,
            AlertSourceKind.Birthday => BirthdayGeom,
            _ => TaskGeom
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class InitialLetterGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        PhoneNormalizer.GetInitialGroupLetter(value as string);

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

public sealed class SubscriptionModalityLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub) return "Mensal";

        return (sub.PeriodUnit, Math.Max(1, sub.PeriodInterval)) switch
        {
            (RecurrenceUnit.Days, 7) => "Semanal",
            (RecurrenceUnit.Days, 15) => "Quinzenal",
            (RecurrenceUnit.Days, 1) => "Diária",
            (RecurrenceUnit.Days, var d) => $"A cada {d} dias",
            (RecurrenceUnit.Months, 1) => "Mensal",
            (RecurrenceUnit.Months, 2) => "Bimestral",
            (RecurrenceUnit.Months, 3) => "Trimestral",
            (RecurrenceUnit.Months, 6) => "Semestral",
            (RecurrenceUnit.Months, 12) => "Anual",
            (RecurrenceUnit.Months, var m) => $"A cada {m} meses",
            (RecurrenceUnit.Years, 1) => "Anual",
            (RecurrenceUnit.Years, var y) => $"A cada {y} anos",
            _ => "Mensal"
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SubscriptionPayerTooltipConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not SubscriptionItem sub) return string.Empty;
        return sub.IsPaidBySelf
            ? "Pago por mim (Eu)"
            : $"Pago por terceiro: {sub.PaidBy}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ContactSourceLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            ContactSourceKind.GooglePeople => "Google Contatos",
            ContactSourceKind.MetaFacebook => "Facebook",
            ContactSourceKind.MetaInstagram => "Instagram",
            _ => "Cofre local"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ContactSyncStateLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            Core.People.SyncState.Synced => "Sincronizado",
            Core.People.SyncState.NeedsAttention => "Conflito / Atenção",
            _ => "Pendente de envio"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PendingSyncVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Core.People.SyncState.Pending or Core.People.SyncState.NeedsAttention ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class PendingRecordStatusVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is Guid idOnly)
            return idOnly != Guid.Empty && values[1] is IReadOnlySet<Guid> setOnly && setOnly.Contains(idOnly)
                ? Visibility.Visible : Visibility.Collapsed;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true) return Visibility.Visible;
        return syncState is SyncState.Pending or SyncState.NeedsAttention ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PendingRecordStatusLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is Guid idOnly)
            return idOnly != Guid.Empty && values[1] is IReadOnlySet<Guid> setOnly && setOnly.Contains(idOnly)
                ? "Transferência pendente" : string.Empty;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true) return "Transferência pendente";
        return syncState switch
        {
            SyncState.Synced => "Sincronizado",
            SyncState.NeedsAttention => "Conflito / Atenção",
            _ => "Pendente de envio"
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PendingRecordStatusBrushConverter : IMultiValueConverter
{
    private static readonly SolidColorBrush TransferBrush = BrushFactory.Frozen(180, 83, 9);
    private static readonly SolidColorBrush SyncedBrush = BrushFactory.Frozen(5, 150, 105);
    private static readonly SolidColorBrush PendingBrush = BrushFactory.Frozen(180, 83, 9);
    private static readonly SolidColorBrush AttentionBrush = BrushFactory.Frozen(220, 38, 38);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is Guid) return TransferBrush;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true) return TransferBrush;
        return syncState switch
        {
            SyncState.Synced => SyncedBrush,
            SyncState.NeedsAttention => AttentionBrush,
            _ => PendingBrush
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class PendingRecordStatusBgBrushConverter : IMultiValueConverter
{
    private static readonly SolidColorBrush TransferBg = BrushFactory.Frozen(255, 251, 235);
    private static readonly SolidColorBrush SyncedBg = BrushFactory.Frozen(236, 253, 245);
    private static readonly SolidColorBrush PendingBg = BrushFactory.Frozen(255, 251, 235);
    private static readonly SolidColorBrush AttentionBg = BrushFactory.Frozen(254, 242, 242);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length >= 2 && values[0] is Guid) return TransferBg;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true) return TransferBg;
        return syncState switch
        {
            SyncState.Synced => SyncedBg,
            SyncState.NeedsAttention => AttentionBg,
            _ => PendingBg
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class ContactSyncStateBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBrush = BrushFactory.Frozen(5, 150, 105);
    private static readonly SolidColorBrush PendingBrush = BrushFactory.Frozen(180, 83, 9);
    private static readonly SolidColorBrush AttentionBrush = BrushFactory.Frozen(220, 38, 38);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            Core.People.SyncState.Synced => SyncedBrush,
            Core.People.SyncState.NeedsAttention => AttentionBrush,
            _ => PendingBrush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ContactSyncStateBgBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBg = BrushFactory.Frozen(236, 253, 245);
    private static readonly SolidColorBrush PendingBg = BrushFactory.Frozen(255, 251, 235);
    private static readonly SolidColorBrush AttentionBg = BrushFactory.Frozen(254, 242, 242);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            Core.People.SyncState.Synced => SyncedBg,
            Core.People.SyncState.NeedsAttention => AttentionBg,
            _ => PendingBg
        };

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

public sealed class FilterMatchesConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class EnumToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class NullToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IdsEqualConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not Guid a || values[1] is not Guid b)
        {
            return false;
        }

        return a == b;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class TaskMetaSummaryConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not TodoTask task)
        {
            return string.Empty;
        }

        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(task.ListName))
        {
            parts.Add(task.ListName);
        }

        if (task.DueDate.HasValue)
        {
            var dateStr = task.DueDate.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            if (task.LocalReminderTime.HasValue)
            {
                dateStr += $" às {task.LocalReminderTime.Value:HH:mm}";
            }
            parts.Add(dateStr);
        }
        else
        {
            parts.Add("Sem prazo");
        }

        if (task.Recurrence != TaskRecurrenceKind.None)
        {
            parts.Add($"↻ {TodoTaskHelper.FormatRecurrenceLabel(task.Recurrence)}");
        }

        var subtasks = TodoTaskHelper.ParseSubtasks(task.SubtasksJson);
        if (subtasks.Count > 0)
        {
            var done = subtasks.Count(s => s.IsDone);
            parts.Add($"{done}/{subtasks.Count} subtarefas");
        }

        return string.Join("  ·  ", parts);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class MuteBirthdayButtonLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? "Reativar aniversário" : "Silenciar aniversário";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class IsNotNullToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PhoneDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not PersonPhone phone) return string.Empty;
        return PhoneNormalizer.FormatBrDisplay(phone.NormalizedE164 ?? phone.RawNumber, phone.Label);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class GoogleSyncStatusBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBrush = BrushFactory.Frozen(5, 150, 105);
    private static readonly SolidColorBrush PendingBrush = BrushFactory.Frozen(180, 83, 9);
    private static readonly SolidColorBrush ConflictBrush = BrushFactory.Frozen(220, 38, 38);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            GoogleContactSyncStatus.Synced => SyncedBrush,
            GoogleContactSyncStatus.Conflict => ConflictBrush,
            _ => PendingBrush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class GoogleSyncStatusBgBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBg = BrushFactory.Frozen(236, 253, 245);
    private static readonly SolidColorBrush PendingBg = BrushFactory.Frozen(255, 251, 235);
    private static readonly SolidColorBrush ConflictBg = BrushFactory.Frozen(254, 242, 242);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            GoogleContactSyncStatus.Synced => SyncedBg,
            GoogleContactSyncStatus.Conflict => ConflictBg,
            _ => PendingBg
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SyncAuditStateBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBrush = BrushFactory.Frozen(5, 150, 105);
    private static readonly SolidColorBrush PendingBrush = BrushFactory.Frozen(180, 83, 9);
    private static readonly SolidColorBrush CreateBrush = BrushFactory.Frozen(37, 99, 235);
    private static readonly SolidColorBrush ConflictBrush = BrushFactory.Frozen(220, 38, 38);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            SyncAuditItemState.Synced => SyncedBrush,
            SyncAuditItemState.Conflict => ConflictBrush,
            SyncAuditItemState.PendingCreate => CreateBrush,
            _ => PendingBrush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SyncAuditStateBgBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush SyncedBg = BrushFactory.Frozen(236, 253, 245);
    private static readonly SolidColorBrush PendingBg = BrushFactory.Frozen(255, 251, 235);
    private static readonly SolidColorBrush CreateBg = BrushFactory.Frozen(239, 246, 255);
    private static readonly SolidColorBrush ConflictBg = BrushFactory.Frozen(254, 242, 242);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            SyncAuditItemState.Synced => SyncedBg,
            SyncAuditItemState.Conflict => ConflictBg,
            SyncAuditItemState.PendingCreate => CreateBg,
            _ => PendingBg
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AccountSyncOutcomeLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            SyncOutcomeKind.Success => "Sincronizado OK",
            SyncOutcomeKind.BlockedByConflict => "Bloqueado por conflito",
            SyncOutcomeKind.Failed => "Falha na sincronização",
            _ => "Aguardando sync manual"
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AccountSyncOutcomeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush OkBrush = BrushFactory.Frozen(5, 150, 105);
    private static readonly SolidColorBrush WarnBrush = BrushFactory.Frozen(180, 83, 9);
    private static readonly SolidColorBrush ErrBrush = BrushFactory.Frozen(220, 38, 38);
    private static readonly SolidColorBrush MutedBrush = BrushFactory.Frozen(71, 85, 105);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            SyncOutcomeKind.Success => OkBrush,
            SyncOutcomeKind.BlockedByConflict => WarnBrush,
            SyncOutcomeKind.Failed => ErrBrush,
            _ => MutedBrush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AccountSyncOutcomeBgBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush OkBg = BrushFactory.Frozen(236, 253, 245);
    private static readonly SolidColorBrush WarnBg = BrushFactory.Frozen(255, 251, 235);
    private static readonly SolidColorBrush ErrBg = BrushFactory.Frozen(254, 242, 242);
    private static readonly SolidColorBrush MutedBg = BrushFactory.Frozen(241, 245, 249);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            SyncOutcomeKind.Success => OkBg,
            SyncOutcomeKind.BlockedByConflict => WarnBg,
            SyncOutcomeKind.Failed => ErrBg,
            _ => MutedBg
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ContactOriginGeometryConverter : IValueConverter
{
    private static readonly Geometry OriginGoogle = Geometry.Parse("M20,12 H12 V15 H16.8 C16.2,17.5 14.3,19 12,19 A7,7 0 1,1 16.6,6.8");
    private static readonly Geometry OriginMeta = Geometry.Parse("M8.5,8 C5.5,8 3.5,10.2 3.5,12 C3.5,13.8 5.5,16 8.5,16 C11.5,16 12.5,8 15.5,8 C18.5,8 20.5,10.2 20.5,12 C20.5,13.8 18.5,16 15.5,16 C12.5,16 11.5,8 8.5,8 Z");
    private static readonly Geometry OriginVault = Geometry.Parse("M4,6 C4,3.8 7.6,2 12,2 C16.4,2 20,3.8 20,6 V18 C20,20.2 16.4,22 12,22 C7.6,22 4,20.2 4,18 Z M4,11 C4,13.2 7.6,15 12,15 C16.4,15 20,13.2 20,11");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            ContactSourceKind.GooglePeople => OriginGoogle,
            ContactSourceKind.MetaFacebook or ContactSourceKind.MetaInstagram => OriginMeta,
            _ => OriginVault
        };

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
        if (value is not SubscriptionItem sub) return MonthlyBrush;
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
        if (value is not SubscriptionItem sub) return MonthlyBg;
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
        if (value is not SubscriptionItem sub) return string.Empty;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var diff = sub.NextRenewalDate.DayNumber - today.DayNumber;
        return diff switch
        {
            < 0 => $"Vencida há {-diff}d",
            0 => "Renova hoje",
            1 => "Renova amanhã",
            <= 7 => $"Em {diff} dias",
            <= 30 => $"Em {diff}d",
            _ => string.Empty
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
