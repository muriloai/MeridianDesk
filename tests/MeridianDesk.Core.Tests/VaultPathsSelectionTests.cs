using MeridianDesk.Core.Vault;

namespace MeridianDesk.Core.Tests;

[TestClass]
public sealed class VaultPathsSelectionTests
{
    [TestMethod]
    public void MultipleVaultsDoNotChoosePrincipalByLastWriteTime()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_paths_selection_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var first = Path.Combine(root, "alpha.v1.0.mdvault");
            var later = Path.Combine(root, "beta.v1.0.mdvault");
            File.WriteAllBytes(first, [1]);
            File.WriteAllBytes(later, [2]);
            File.SetLastWriteTimeUtc(first, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(later, new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

            var selected = VaultPaths.CreateDefault(root);

            Assert.AreEqual(
                Path.GetFullPath(Path.Combine(root, "vault.v1.0.mdvault")),
                selected.VaultFilePath,
                "With multiple files present, the default path is the creation slot; the user chooses the principal from discovery.");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
