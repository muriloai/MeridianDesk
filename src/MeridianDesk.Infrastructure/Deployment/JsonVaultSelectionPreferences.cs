using System.Text.Json;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.Infrastructure.Deployment;

public sealed class JsonVaultSelectionPreferences(IAppDeploymentEnvironment deploymentEnvironment)
    : IVaultSelectionPreferences
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly object _sync = new();
    private readonly string _filePath = Path.GetFullPath(deploymentEnvironment.GetVaultSelectionPreferencesPath());

    public VaultSelectionReference? GetSelectedVault()
    {
        lock (_sync)
            return ReadDocument().SelectedVault;
    }

    public IReadOnlyList<VaultSelectionReference> GetPinnedVaults()
    {
        lock (_sync)
            return ReadDocument().PinnedVaults.ToArray();
    }

    public IReadOnlyList<VaultSelectionReference> GetRecentVaults()
    {
        lock (_sync)
            return ReadDocument().RecentVaults.ToArray();
    }

    public bool RemoveRecentVault(VaultSelectionReference reference)
    {
        lock (_sync)
        {
            var document = ReadDocument();
            var remaining = document.RecentVaults.Where(item => !SameReference(item, reference)).ToArray();
            if (remaining.Length == document.RecentVaults.Count)
                return false;

            var selected = document.SelectedVault is { } current && SameReference(current, reference)
                ? remaining.FirstOrDefault()
                : document.SelectedVault;
            WriteDocument(document with { SelectedVault = selected, RecentVaults = remaining });
            return true;
        }
    }

    public void SetSelectedVault(VaultSelectionReference reference)
    {
        var normalized = Normalize(reference);
        lock (_sync)
        {
            var document = ReadDocument();
            var recent = document.RecentVaults.Where(item => !SamePath(item.FilePath, normalized.FilePath));
            WriteDocument(document with { SelectedVault = normalized, RecentVaults = [normalized, .. recent.Take(9)] });
        }
    }

    public void PinVault(VaultSelectionReference reference)
    {
        var normalized = Normalize(reference);
        lock (_sync)
        {
            var document = ReadDocument();
            var existing = document.PinnedVaults.FirstOrDefault(item => SamePath(item.FilePath, normalized.FilePath));
            if (existing is not null && existing.ExpectedVaultId != normalized.ExpectedVaultId)
                throw new InvalidOperationException("A pinned path already belongs to a different vault identity.");

            if (existing is not null)
                return;

            WriteDocument(document with { PinnedVaults = [.. document.PinnedVaults, normalized] });
        }
    }

    public bool UnpinVault(VaultSelectionReference reference)
    {
        var normalized = Normalize(reference);
        lock (_sync)
        {
            var document = ReadDocument();
            var remaining = document.PinnedVaults
                .Where(item => !SameReference(item, normalized))
                .ToArray();
            if (remaining.Length == document.PinnedVaults.Count)
                return false;

            WriteDocument(document with { PinnedVaults = remaining });
            return true;
        }
    }

    public bool ReplacePinnedVault(VaultSelectionReference previous, VaultSelectionReference replacement)
    {
        var normalizedPrevious = Normalize(previous);
        var normalizedReplacement = Normalize(replacement);
        lock (_sync)
        {
            var document = ReadDocument();
            var existingPins = document.PinnedVaults.ToList();
            var index = existingPins.FindIndex(item => SameReference(item, normalizedPrevious));
            if (index < 0)
                return false;

            var collision = existingPins.FirstOrDefault(item =>
                SamePath(item.FilePath, normalizedReplacement.FilePath) && !SameReference(item, normalizedPrevious));
            if (collision is not null && collision.ExpectedVaultId != normalizedReplacement.ExpectedVaultId)
                throw new InvalidOperationException("The replacement path is already pinned to a different vault identity.");

            var pins = existingPins.Where((_, itemIndex) => itemIndex != index).ToList();
            if (!pins.Any(item => SameReference(item, normalizedReplacement)))
                pins.Insert(index, normalizedReplacement);

            var selected = document.SelectedVault is not null && SameReference(document.SelectedVault, normalizedPrevious)
                ? normalizedReplacement
                : document.SelectedVault;
            var recent = document.RecentVaults
                .Select(item => SameReference(item, normalizedPrevious) ? normalizedReplacement : item)
                .DistinctBy(item => item.FilePath, StringComparer.OrdinalIgnoreCase).ToArray();
            WriteDocument(document with { SelectedVault = selected, PinnedVaults = pins, RecentVaults = recent });
            return true;
        }
    }

    private PreferencesDocument ReadDocument()
    {
        if (!File.Exists(_filePath))
            return PreferencesDocument.Empty;

        try
        {
            var json = File.ReadAllText(_filePath);
            var parsed = JsonSerializer.Deserialize<PreferencesDocument>(json, JsonOptions);
            if (parsed is null || parsed.Version != 1)
                return PreferencesDocument.Empty;

            var pins = (parsed.PinnedVaults ?? [])
                .Select(TryNormalize)
                .Where(reference => reference is not null)
                .Select(reference => reference!)
                .DistinctBy(reference => reference.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var selected = parsed.SelectedVault is null ? null : TryNormalize(parsed.SelectedVault);
            var recent = (parsed.RecentVaults ?? [])
                .Select(TryNormalize)
                .OfType<VaultSelectionReference>()
                .DistinctBy(item => item.FilePath, StringComparer.OrdinalIgnoreCase)
                .Take(10).ToArray();
            if (recent.Length == 0 && selected is not null)
                recent = [selected];
            return new PreferencesDocument { SelectedVault = selected, PinnedVaults = pins, RecentVaults = recent };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return PreferencesDocument.Empty;
        }
    }

    private void WriteDocument(PreferencesDocument document)
    {
        var directory = Path.GetDirectoryName(_filePath)
            ?? throw new IOException("The vault preference path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private static VaultSelectionReference Normalize(VaultSelectionReference reference) =>
        TryNormalize(reference) ?? throw new ArgumentException("Vault selection must contain an absolute .mdvault path and a non-empty VaultId.", nameof(reference));

    private static VaultSelectionReference? TryNormalize(VaultSelectionReference? reference)
    {
        if (reference is null || reference.ExpectedVaultId == Guid.Empty || string.IsNullOrWhiteSpace(reference.FilePath))
            return null;
        try
        {
            var fullPath = Path.GetFullPath(reference.FilePath);
            return string.Equals(Path.GetExtension(fullPath), ".mdvault", StringComparison.OrdinalIgnoreCase)
                ? reference with { FilePath = fullPath }
                : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool SameReference(VaultSelectionReference left, VaultSelectionReference right) =>
        left.ExpectedVaultId == right.ExpectedVaultId && SamePath(left.FilePath, right.FilePath);

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private sealed record PreferencesDocument
    {
        public PreferencesDocument() { }

        public int Version { get; init; } = 1;
        public VaultSelectionReference? SelectedVault { get; init; }
        public IReadOnlyList<VaultSelectionReference> RecentVaults { get; init; } = [];
        public IReadOnlyList<VaultSelectionReference> PinnedVaults { get; init; } = [];

        public static PreferencesDocument Empty { get; } = new();
    }
}
