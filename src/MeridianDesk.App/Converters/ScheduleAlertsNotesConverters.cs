using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Infrastructure.Today;

namespace MeridianDesk.App.Converters;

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
            return Strings.Format(Strings.Conv_EventAllDayFormat, ev.AllDayStartDate.Value);
        }

        var startLocal = ev.StartAtUtc.ToLocalTime();
        var endLocal = ev.EndAtUtc.ToLocalTime();
        return Strings.Format(Strings.Conv_EventTimeRangeFormat, startLocal, endLocal);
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
            return Strings.Core_AllDayParen.Trim('(', ')');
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
            AlertSourceKind.Birthday => Strings.Conv_AlertKindBirthday,
            AlertSourceKind.Event => Strings.Conv_AlertKindEvent,
            AlertSourceKind.Task => Strings.Conv_AlertKindTask,
            AlertSourceKind.FinanceObligation => Strings.Conv_AlertKindFinance,
            AlertSourceKind.Subscription => Strings.Conv_AlertKindSubscription,
            _ => Strings.Conv_AlertKindGeneral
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
            if (item.IsOverdue)
                return OverdueBrush;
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
            if (item.IsOverdue)
                return OverdueTint;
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

public sealed class TaskStatusGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Strings.Conv_TaskGroupCompleted : Strings.Conv_TaskGroupPending;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class TaskToggleLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Strings.Conv_TaskToggleReopen : Strings.Conv_TaskToggleComplete;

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
            var uiCulture = Strings.Culture ?? CultureInfo.CurrentUICulture;
            var dayName = uiCulture.DateTimeFormat.GetDayName(localDate.DayOfWeek);
            if (!string.IsNullOrEmpty(dayName))
            {
                dayName = char.ToUpper(dayName[0], uiCulture) + dayName[1..];
            }

            return Strings.Format(Strings.Conv_EventDateGroupFormat, localDate, dayName);
        }

        return Strings.Conv_EventGroupFallback;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AlertSourceGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            AlertSourceKind.FinanceObligation => Strings.Conv_AlertGroupFinance,
            AlertSourceKind.Birthday => Strings.Conv_AlertGroupBirthdays,
            AlertSourceKind.Event or AlertSourceKind.Task => Strings.Conv_AlertGroupScheduleTasks,
            AlertSourceKind.Subscription => Strings.Conv_AlertGroupSubscriptions,
            _ => Strings.Conv_AlertGroupOther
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

        return Strings.Conv_NoteGroupDefault;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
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
                dateStr += Strings.Format(Strings.Conv_TaskAtTimeFormat, task.LocalReminderTime.Value);
            }
            parts.Add(dateStr);
        }
        else
        {
            parts.Add(Strings.Conv_TaskNoDueDate);
        }

        if (task.Recurrence != TaskRecurrenceKind.None)
        {
            parts.Add($"↻ {TodoTaskHelper.FormatRecurrenceLabel(task.Recurrence)}");
        }

        var subtasks = TodoTaskHelper.ParseSubtasks(task.SubtasksJson);
        if (subtasks.Count > 0)
        {
            var done = subtasks.Count(s => s.IsDone);
            parts.Add(Strings.Format(Strings.Conv_TaskSubtasksCountFormat, done, subtasks.Count));
        }

        return string.Join("  ·  ", parts);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
