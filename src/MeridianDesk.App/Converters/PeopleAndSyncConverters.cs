using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;

namespace MeridianDesk.App.Converters;

public sealed class OwnerAccountLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var ownerId = values.Length > 0 && values[0] is Guid id ? id : (Guid?)null;
        if (ownerId is null)
            return Strings.Common_Local;
        if (values.Length > 1 && values[1] is IEnumerable<ConnectedAccount> accounts)
        {
            var account = accounts.FirstOrDefault(item => item.Id == ownerId.Value);
            if (account is not null)
                return string.IsNullOrWhiteSpace(account.UserLabel) ? account.Email : account.UserLabel;
        }
        return ownerId.Value.ToString("D");
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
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
            segments.Add(Strings.Format(Strings.Conv_BirthdayShortFormat, p.BirthdayDay.Value, p.BirthdayMonth.Value));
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

public sealed class InitialLetterGroupConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        PhoneNormalizer.GetInitialGroupLetter(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ContactSourceLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            ContactSourceKind.GooglePeople => Strings.Conv_ContactSourceGoogle,
            ContactSourceKind.MetaFacebook => "Facebook",
            ContactSourceKind.MetaInstagram => "Instagram",
            _ => Strings.Common_LocalVault
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ContactSyncStateLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            Core.People.SyncState.Synced => Strings.Conv_SyncStateSynced,
            Core.People.SyncState.NeedsAttention => Strings.Conv_SyncStateConflict,
            _ => Strings.Conv_SyncStatePendingPush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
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
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true)
            return Visibility.Visible;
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
                ? Strings.Conv_PendingTransferLabel : string.Empty;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true)
            return Strings.Conv_PendingTransferLabel;
        return syncState switch
        {
            SyncState.Synced => Strings.Conv_SyncStateSynced,
            SyncState.NeedsAttention => Strings.Conv_SyncStateConflict,
            _ => Strings.Conv_SyncStatePendingPush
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
        if (values.Length >= 2 && values[0] is Guid)
            return TransferBrush;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true)
            return TransferBrush;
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
        if (values.Length >= 2 && values[0] is Guid)
            return TransferBg;
        var syncState = values.Length > 0 && values[0] is SyncState state ? state : SyncState.Synced;
        var recordId = values.Length > 1 && values[1] is Guid id ? id : Guid.Empty;
        var pendingTransfers = values.Length > 2 ? values[2] as IReadOnlySet<Guid> : null;
        if (recordId != Guid.Empty && pendingTransfers?.Contains(recordId) == true)
            return TransferBg;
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

public sealed class MuteBirthdayButtonLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Strings.Conv_UnmuteBirthdayButton : Strings.Conv_MuteBirthdayButton;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PhoneDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not PersonPhone phone)
            return string.Empty;
        return PhoneNormalizer.FormatBrDisplay(phone.NormalizedE164 ?? phone.RawNumber, phone.Label);
    }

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
            SyncOutcomeKind.Success => Strings.Conv_AccountSyncSuccess,
            SyncOutcomeKind.BlockedByConflict => Strings.Conv_AccountSyncBlocked,
            SyncOutcomeKind.Failed => Strings.Conv_AccountSyncFailed,
            _ => Strings.Conv_AccountSyncNever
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
