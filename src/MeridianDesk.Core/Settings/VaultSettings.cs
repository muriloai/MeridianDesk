namespace MeridianDesk.Core.Settings;

public sealed class VaultSettings
{
    public int Id { get; set; } = 1;
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool ShowDockOnAllVirtualDesktops { get; set; } = true;
    public int IdleLockMinutes { get; set; } = 5;
    public bool LockOnWindowsSessionLock { get; set; } = true;
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;
    public DayOfWeek FirstDayOfWeek { get; set; } = DayOfWeek.Monday;
    public TimeOnly DailySummaryTime { get; set; } = new(8, 0);
    public int BirthdayLeadDays { get; set; } = 7;
    public int EventLeadMinutes { get; set; } = 30;
    public int SubscriptionLeadDays { get; set; } = 7;
    public int FinanceLeadDays { get; set; } = 5;
    public bool WindowsNotificationsEnabled { get; set; } = true;
    public bool GenericExternalNotifications { get; set; } = true;
    public bool FloatingBannerEnabled { get; set; } = true;
    public int TodayHorizonDays { get; set; } = 7;
    public string? BackupDirectory { get; set; }
    public bool AllowLocalContext { get; set; } = true;
    /// <summary>
    /// Null means the Local context.
    /// </summary>
    public Guid? DefaultOwnerAccountId { get; set; }
    public string UiLanguage { get; set; } = "en";
    public string CurrencyCode { get; set; } = Common.DomainPrimitives.DefaultCurrencyCode;
    public int RotatingBackupLimit { get; set; } = 3;

    public TimeZoneInfo ResolveTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Local;
        }
    }
}
