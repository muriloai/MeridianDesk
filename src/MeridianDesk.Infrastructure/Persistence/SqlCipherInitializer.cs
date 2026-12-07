using SQLitePCL;

namespace MeridianDesk.Infrastructure.Persistence;

public static class SqlCipherInitializer
{
    private static int _initialized;
    private static readonly object Sync = new();

    public static void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized) == 1)
        {
            return;
        }

        lock (Sync)
        {
            if (_initialized == 1)
            {
                return;
            }

            var nativePath = ResolveNativeLibraryPath();
            var handle = System.Runtime.InteropServices.NativeLibrary.Load(nativePath);
            SQLite3Provider_dynamic_cdecl.Setup("e_sqlcipher", new NativeFunctionResolver(handle));
            raw.SetProvider(new SQLite3Provider_dynamic_cdecl());
            MdVaultVfs.Register(handle);

            Volatile.Write(ref _initialized, 1);
        }
    }

    public static string ResolveNativeLibraryPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "e_sqlcipher.dll"),
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "e_sqlcipher.dll")
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            $"SQLCipher native library not found. Checked: {string.Join(", ", candidates)}");
    }

    private sealed class NativeFunctionResolver(IntPtr handle) : IGetFunctionPointer
    {
        public IntPtr GetFunctionPointer(string name)
            => System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, name, out var address)
                ? address
                : IntPtr.Zero;
    }
}
