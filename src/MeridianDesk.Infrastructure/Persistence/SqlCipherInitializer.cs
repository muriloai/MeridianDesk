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

            var handle = LoadNativeLibrary();
            SQLite3Provider_dynamic_cdecl.Setup("e_sqlcipher", new NativeFunctionResolver(handle));
            raw.SetProvider(new SQLite3Provider_dynamic_cdecl());
            MdVaultVfs.Register(handle);

            Volatile.Write(ref _initialized, 1);
        }
    }

    private static IntPtr LoadNativeLibrary()
    {
        if (TryResolveNativeLibraryPath(out var nativePath))
        {
            return System.Runtime.InteropServices.NativeLibrary.Load(nativePath);
        }

        if (System.Runtime.InteropServices.NativeLibrary.TryLoad(
                "e_sqlcipher",
                typeof(SqlCipherInitializer).Assembly,
                null,
                out var bundledHandle))
        {
            return bundledHandle;
        }

        if (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") is string searchDirs)
        {
            foreach (var dir in searchDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), "e_sqlcipher.dll");
                if (File.Exists(candidate))
                {
                    return System.Runtime.InteropServices.NativeLibrary.Load(candidate);
                }
            }
        }

        return System.Runtime.InteropServices.NativeLibrary.Load(ResolveNativeLibraryPath());
    }

    private static bool TryResolveNativeLibraryPath(out string resolvedPath)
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
                resolvedPath = candidate;
                return true;
            }
        }

        resolvedPath = string.Empty;
        return false;
    }

    public static string ResolveNativeLibraryPath()
    {
        if (TryResolveNativeLibraryPath(out var path))
        {
            return path;
        }

        var baseDir = AppContext.BaseDirectory;
        throw new FileNotFoundException(
            $"SQLCipher native library not found. Checked: {Path.Combine(baseDir, "e_sqlcipher.dll")}, {Path.Combine(baseDir, "runtimes", "win-x64", "native", "e_sqlcipher.dll")}");
    }

    private sealed class NativeFunctionResolver(IntPtr handle) : IGetFunctionPointer
    {
        public IntPtr GetFunctionPointer(string name)
            => System.Runtime.InteropServices.NativeLibrary.TryGetExport(handle, name, out var address)
                ? address
                : IntPtr.Zero;
    }
}
