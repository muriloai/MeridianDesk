using MeridianDesk.Core.Common;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.VaultUpgrade;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.Persistence;

public sealed record SchemaMigrationStep(int TargetVersion, string Description, Action<SqliteConnection> Apply);

/// <summary>
/// Compatibility facade delegating schema evolution to the decoupled VaultUpgrade subsystem.
/// </summary>
public static class VaultSchemaMigrator
{
    public const int CurrentSchemaVersion = VaultUpgradeService.CurrentSchemaVersionValue;

    public static Result<VaultMetadata> MigrateIfNeeded(
        VaultPaths paths,
        VaultMetadata metadata,
        byte[] masterKey,
        TimeProvider timeProvider,
        IReadOnlyList<SchemaMigrationStep>? customSteps = null,
        int? targetSchemaVersionOverride = null)
    {
        var targetVersion = targetSchemaVersionOverride ?? CurrentSchemaVersion;
        if (metadata.SchemaVersion == targetVersion)
            return Result<VaultMetadata>.Ok(metadata);

        var adaptedSteps = customSteps?
            .OrderBy(s => s.TargetVersion)
            .Select((s, idx) => (IVaultMigrationStep)new LegacyStepAdapter(
                idx == 0 ? metadata.SchemaVersion : customSteps[idx - 1].TargetVersion,
                s.TargetVersion,
                $"v{s.TargetVersion}.0",
                s.Description,
                s.Apply))
            .ToList();

        var service = new VaultUpgradeService(
            timeProvider,
            adaptedSteps,
            targetSchemaVersionOverride: targetVersion,
            targetSeriesLabelOverride: $"v{targetVersion}.0");

        var inspect = new VaultInspector(targetVersion, $"v{targetVersion}.0").InspectFile(paths.VaultFilePath);
        if (inspect.Status == Core.Ports.VaultInspectionStatus.NewerThanApp)
        {
            return Result<VaultMetadata>.Fail(
                Core.Resources.Strings.Format(
                    Core.Resources.Strings.Vault_SchemaNewerThanApp,
                    paths.GetFolderLabel(),
                    metadata.SchemaVersion,
                    targetVersion));
        }

        // Note: callers should migrate via VaultUpgradeService.UpgradeVaultAsync with user consent.
        return Result<VaultMetadata>.Fail(
            Core.Resources.Strings.Format(
                Core.Resources.Strings.Vault_SchemaIncompatible,
                paths.GetFolderLabel(),
                metadata.SchemaVersion,
                targetVersion));
    }

    private sealed class LegacyStepAdapter(
        int fromVersion,
        int toVersion,
        string seriesLabel,
        string stepKey,
        Action<SqliteConnection> apply) : IVaultMigrationStep
    {
        public int FromVersion => fromVersion;
        public int ToVersion => toVersion;
        public string TargetSeriesLabel => seriesLabel;
        public string StepKey => stepKey;

        public void ApplySql(SqliteConnection connection, SqliteTransaction transaction, VaultMigrationStepContext context) =>
            apply(connection);
    }
}
