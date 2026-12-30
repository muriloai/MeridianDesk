namespace MeridianDesk.Core.People;

using MeridianDesk.Core.Contexts;
using System.ComponentModel.DataAnnotations.Schema;

public enum ContactSourceKind
{
    Local = 0,
    GooglePeople = 1,
    MetaFacebook = 2,
    MetaInstagram = 3
}

public enum SyncState
{
    Synced = 0,
    Pending = 1,
    NeedsAttention = 2
}

public enum ImportDecisionKind
{
    Merged = 0,
    KeepSeparate = 1
}

public sealed class Person : IOwnedRecord, ISyncExcludableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public string? Nickname { get; set; }
    public int? BirthdayMonth { get; set; }
    public int? BirthdayDay { get; set; }
    public int? BirthdayYear { get; set; }
    public bool MuteBirthdays { get; set; }
    public bool ExcludeFromGoogleSync { get; set; }
    public string? Notes { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    [NotMapped]
    public SyncState SyncState
    {
        get
        {
            var provenance = OwnerAccountId is Guid owner
                ? Provenances.FirstOrDefault(item => item.SourceKind == ContactSourceKind.GooglePeople && item.ExternalAccountId == owner.ToString())
                : null;
            return provenance?.SyncState ?? (OwnerAccountId.HasValue
                ? MeridianDesk.Core.People.SyncState.Pending
                : MeridianDesk.Core.People.SyncState.Synced);
        }
    }

    public List<PersonPhone> Phones { get; set; } = [];
    public List<PersonEmail> Emails { get; set; } = [];
    public List<PersonAddress> Addresses { get; set; } = [];
    public List<PersonSocialProfile> SocialProfiles { get; set; } = [];
    public List<PersonProvenance> Provenances { get; set; } = [];
}

public sealed class PersonPhone
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public string RawNumber { get; set; } = string.Empty;
    public string? NormalizedE164 { get; set; }
    public string Label { get; set; } = MeridianDesk.Core.Resources.Strings.Core_DefaultPhoneMobile;
    public bool IsWhatsApp { get; set; }
    public bool NeedsRegionCorrection { get; set; }
}

public sealed class PersonEmail
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public string Email { get; set; } = string.Empty;
    public string NormalizedEmail { get; set; } = string.Empty;
    public string Label { get; set; } = MeridianDesk.Core.Resources.Strings.Core_DefaultEmailPersonal;
}

public sealed class PersonAddress
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public string AddressText { get; set; } = string.Empty;
    public string Label { get; set; } = MeridianDesk.Core.Resources.Strings.Core_DefaultAddressHome;
}

public sealed class PersonSocialProfile
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string HandleOrUrl { get; set; } = string.Empty;
    public string? ExternalId { get; set; }
}

public sealed class PersonProvenance
{
    public Guid Id { get; set; }
    public Guid PersonId { get; set; }
    public ContactSourceKind SourceKind { get; set; }
    public string ExternalAccountId { get; set; } = string.Empty;
    public string ExternalRecordId { get; set; } = string.Empty;
    public string? RemoteETag { get; set; }
    public SyncState SyncState { get; set; } = SyncState.Synced;
    public string? ConflictSummary { get; set; }
    public string? BaseSnapshotJson { get; set; }
    public string? RemoteConflictSnapshotJson { get; set; }
    public string? RemoteConflictETag { get; set; }
    public DateTimeOffset LastSyncedAtUtc { get; set; }
}

public sealed class ImportDecision : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public ContactSourceKind SourceKind { get; set; }
    public string ExternalAccountId { get; set; } = string.Empty;
    public string ExternalKey { get; set; } = string.Empty;
    public Guid? TargetPersonId { get; set; }
    public ImportDecisionKind DecisionKind { get; set; }
    public DateTimeOffset DecidedAtUtc { get; set; }
}
