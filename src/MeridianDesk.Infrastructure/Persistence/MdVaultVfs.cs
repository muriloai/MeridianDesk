using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.Infrastructure.Persistence;

/// <summary>
/// Registers a native-ABI SQLite VFS ("mdvault") on the loaded e_sqlcipher library
/// that transparently offsets SQLITE_OPEN_MAIN_DB I/O by 4096 bytes so SQLCipher operates
/// in-place right after the 4 KB dual-slot MdVaultHeader without extracting temp files.
/// </summary>
internal static unsafe class MdVaultVfs
{
    public const string VfsName = "mdvault";
    private const int SqliteOk = 0;
    private const int SqliteError = 1;
    private const int SqliteOpenMainDb = 0x00000100;
    private const int SqliteFcntlSizeHint = 5;
    private const int InnerFileOffset = 16;

    private static NativeVfs* _vfs;
    private static NativeIoMethods* _ioMethods;
    private static nint _vfsNamePtr;
    private static NativeVfs* _innerVfs;
    private static int _registered;

    private static delegate* unmanaged[Cdecl]<byte*, nint> _sqlite3VfsFind;
    private static delegate* unmanaged[Cdecl]<nint, int, int> _sqlite3VfsRegister;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIoMethods
    {
        public int iVersion;
        public delegate* unmanaged[Cdecl]<nint, int> xClose;
        public delegate* unmanaged[Cdecl]<nint, nint, int, long, int> xRead;
        public delegate* unmanaged[Cdecl]<nint, nint, int, long, int> xWrite;
        public delegate* unmanaged[Cdecl]<nint, long, int> xTruncate;
        public delegate* unmanaged[Cdecl]<nint, int, int> xSync;
        public delegate* unmanaged[Cdecl]<nint, long*, int> xFileSize;
        public delegate* unmanaged[Cdecl]<nint, int, int> xLock;
        public delegate* unmanaged[Cdecl]<nint, int, int> xUnlock;
        public delegate* unmanaged[Cdecl]<nint, int*, int> xCheckReservedLock;
        public delegate* unmanaged[Cdecl]<nint, int, nint, int> xFileControl;
        public delegate* unmanaged[Cdecl]<nint, int> xSectorSize;
        public delegate* unmanaged[Cdecl]<nint, int> xDeviceCharacteristics;
        public delegate* unmanaged[Cdecl]<nint, int, int, int, nint*, int> xShmMap;
        public delegate* unmanaged[Cdecl]<nint, int, int, int, int> xShmLock;
        public delegate* unmanaged[Cdecl]<nint, void> xShmBarrier;
        public delegate* unmanaged[Cdecl]<nint, int, int> xShmUnmap;
        public nint xFetch;
        public nint xUnfetch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeVfs
    {
        public int iVersion;
        public int szOsFile;
        public int mxPathname;
        public nint pNext;
        public nint zName;
        public nint pAppData;
        public delegate* unmanaged[Cdecl]<nint, nint, nint, int, int*, int> xOpen;
        public delegate* unmanaged[Cdecl]<nint, nint, int, int> xDelete;
        public delegate* unmanaged[Cdecl]<nint, nint, int, int*, int> xAccess;
        public delegate* unmanaged[Cdecl]<nint, nint, int, nint, int> xFullPathname;
        public delegate* unmanaged[Cdecl]<nint, nint, nint> xDlOpen;
        public delegate* unmanaged[Cdecl]<nint, int, nint, void> xDlError;
        public delegate* unmanaged[Cdecl]<nint, nint, nint, nint> xDlSym;
        public delegate* unmanaged[Cdecl]<nint, nint, void> xDlClose;
        public delegate* unmanaged[Cdecl]<nint, int, nint, int> xRandomness;
        public delegate* unmanaged[Cdecl]<nint, int, int> xSleep;
        public delegate* unmanaged[Cdecl]<nint, double*, int> xCurrentTime;
        public delegate* unmanaged[Cdecl]<nint, int, nint, int> xGetLastError;
        public delegate* unmanaged[Cdecl]<nint, long*, int> xCurrentTimeInt64;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WrapperFile
    {
        public NativeIoMethods* pMethods;
        public nint reserved;
    }

    public static void Register(nint nativeLibraryHandle)
    {
        if (Volatile.Read(ref _registered) == 1)
            return;

        _sqlite3VfsFind = (delegate* unmanaged[Cdecl]<byte*, nint>)NativeLibrary.GetExport(nativeLibraryHandle, "sqlite3_vfs_find");
        _sqlite3VfsRegister = (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(nativeLibraryHandle, "sqlite3_vfs_register");

        var probePtr = Marshal.StringToHGlobalAnsi(VfsName);
        nint existing;
        try
        {
            existing = _sqlite3VfsFind((byte*)probePtr);
        }
        finally
        {
            Marshal.FreeHGlobal(probePtr);
        }
        if (existing != nint.Zero)
        {
            Volatile.Write(ref _registered, 1);
            return;
        }

        var defaultVfsPtr = _sqlite3VfsFind(null);
        if (defaultVfsPtr == nint.Zero)
            throw new InvalidOperationException("Default SQLite VFS not found in e_sqlcipher.");

        _innerVfs = (NativeVfs*)defaultVfsPtr;
        _vfsNamePtr = Marshal.StringToHGlobalAnsi(VfsName);

        _ioMethods = (NativeIoMethods*)NativeMemory.AllocZeroed((nuint)sizeof(NativeIoMethods));
        _ioMethods->iVersion = Math.Min(2, _innerVfs->iVersion);
        _ioMethods->xClose = &IoClose;
        _ioMethods->xRead = &IoRead;
        _ioMethods->xWrite = &IoWrite;
        _ioMethods->xTruncate = &IoTruncate;
        _ioMethods->xSync = &IoSync;
        _ioMethods->xFileSize = &IoFileSize;
        _ioMethods->xLock = &IoLock;
        _ioMethods->xUnlock = &IoUnlock;
        _ioMethods->xCheckReservedLock = &IoCheckReservedLock;
        _ioMethods->xFileControl = &IoFileControl;
        _ioMethods->xSectorSize = &IoSectorSize;
        _ioMethods->xDeviceCharacteristics = &IoDeviceCharacteristics;
        _ioMethods->xShmMap = &IoShmMap;
        _ioMethods->xShmLock = &IoShmLock;
        _ioMethods->xShmBarrier = &IoShmBarrier;
        _ioMethods->xShmUnmap = &IoShmUnmap;

        _vfs = (NativeVfs*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVfs));
        _vfs->iVersion = Math.Min(2, _innerVfs->iVersion);
        _vfs->szOsFile = InnerFileOffset + _innerVfs->szOsFile;
        _vfs->mxPathname = _innerVfs->mxPathname;
        _vfs->zName = _vfsNamePtr;
        _vfs->pAppData = defaultVfsPtr;
        _vfs->xOpen = &VfsOpen;
        _vfs->xDelete = &VfsDelete;
        _vfs->xAccess = &VfsAccess;
        _vfs->xFullPathname = &VfsFullPathname;
        _vfs->xDlOpen = &VfsDlOpen;
        _vfs->xDlError = &VfsDlError;
        _vfs->xDlSym = &VfsDlSym;
        _vfs->xDlClose = &VfsDlClose;
        _vfs->xRandomness = &VfsRandomness;
        _vfs->xSleep = &VfsSleep;
        _vfs->xCurrentTime = &VfsCurrentTime;
        _vfs->xGetLastError = &VfsGetLastError;
        _vfs->xCurrentTimeInt64 = &VfsCurrentTimeInt64;

        var rc = _sqlite3VfsRegister((nint)_vfs, 0);
        if (rc != SqliteOk)
            throw new InvalidOperationException($"Failed to register '{VfsName}' SQLite VFS (rc={rc}).");

        Volatile.Write(ref _registered, 1);
    }

    private static NativeVfs* GetInner(nint pVfs) => (NativeVfs*)((NativeVfs*)pVfs)->pAppData;
    private static WrapperFile* GetInnerFile(nint pFile) => (WrapperFile*)(pFile + InnerFileOffset);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsOpen(nint pVfs, nint zName, nint pFile, int flags, int* pOutFlags)
    {
        var inner = GetInner(pVfs);
        if ((flags & SqliteOpenMainDb) == 0)
        {
            return inner->xOpen((nint)inner, zName, pFile, flags, pOutFlags);
        }

        var outerFile = (WrapperFile*)pFile;
        outerFile->pMethods = null;
        var innerFilePtr = (nint)GetInnerFile(pFile);
        var rc = inner->xOpen((nint)inner, zName, innerFilePtr, flags, pOutFlags);
        var innerFile = (WrapperFile*)innerFilePtr;
        if (innerFile->pMethods != null)
        {
            outerFile->pMethods = _ioMethods;
        }
        return rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsDelete(nint pVfs, nint zName, int syncDir) =>
        GetInner(pVfs)->xDelete((nint)GetInner(pVfs), zName, syncDir);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsAccess(nint pVfs, nint zName, int flags, int* pResOut) =>
        GetInner(pVfs)->xAccess((nint)GetInner(pVfs), zName, flags, pResOut);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsFullPathname(nint pVfs, nint zName, int nOut, nint zOut) =>
        GetInner(pVfs)->xFullPathname((nint)GetInner(pVfs), zName, nOut, zOut);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint VfsDlOpen(nint pVfs, nint zFilename) =>
        GetInner(pVfs)->xDlOpen((nint)GetInner(pVfs), zFilename);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void VfsDlError(nint pVfs, int nByte, nint zErrMsg) =>
        GetInner(pVfs)->xDlError((nint)GetInner(pVfs), nByte, zErrMsg);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint VfsDlSym(nint pVfs, nint pHandle, nint zSymbol) =>
        GetInner(pVfs)->xDlSym((nint)GetInner(pVfs), pHandle, zSymbol);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void VfsDlClose(nint pVfs, nint pHandle) =>
        GetInner(pVfs)->xDlClose((nint)GetInner(pVfs), pHandle);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsRandomness(nint pVfs, int nByte, nint zOut) =>
        GetInner(pVfs)->xRandomness((nint)GetInner(pVfs), nByte, zOut);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsSleep(nint pVfs, int microseconds) =>
        GetInner(pVfs)->xSleep((nint)GetInner(pVfs), microseconds);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsCurrentTime(nint pVfs, double* prNow) =>
        GetInner(pVfs)->xCurrentTime((nint)GetInner(pVfs), prNow);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsGetLastError(nint pVfs, int nBuf, nint zBuf) =>
        GetInner(pVfs)->xGetLastError((nint)GetInner(pVfs), nBuf, zBuf);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VfsCurrentTimeInt64(nint pVfs, long* piNow) =>
        GetInner(pVfs)->xCurrentTimeInt64((nint)GetInner(pVfs), piNow);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoClose(nint pFile)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods != null ? inner->pMethods->xClose((nint)inner) : SqliteOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoRead(nint pFile, nint pBuf, int iAmt, long iOfst)
    {
        if (iOfst < 0)
            return SqliteError;
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xRead((nint)inner, pBuf, iAmt, iOfst + MdVaultHeader.TotalHeaderSize);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoWrite(nint pFile, nint pBuf, int iAmt, long iOfst)
    {
        if (iOfst < 0)
            return SqliteError;
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xWrite((nint)inner, pBuf, iAmt, iOfst + MdVaultHeader.TotalHeaderSize);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoTruncate(nint pFile, long size)
    {
        if (size < 0)
            return SqliteError;
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xTruncate((nint)inner, size + MdVaultHeader.TotalHeaderSize);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoSync(nint pFile, int flags)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xSync((nint)inner, flags);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoFileSize(nint pFile, long* pSize)
    {
        var inner = GetInnerFile(pFile);
        long rawSize = 0;
        var rc = inner->pMethods->xFileSize((nint)inner, &rawSize);
        if (rc == SqliteOk)
        {
            *pSize = rawSize > MdVaultHeader.TotalHeaderSize ? rawSize - MdVaultHeader.TotalHeaderSize : 0L;
        }
        return rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoLock(nint pFile, int lockType)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xLock((nint)inner, lockType);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoUnlock(nint pFile, int lockType)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xUnlock((nint)inner, lockType);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoCheckReservedLock(nint pFile, int* pResOut)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xCheckReservedLock((nint)inner, pResOut);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoFileControl(nint pFile, int op, nint pArg)
    {
        var inner = GetInnerFile(pFile);
        if (op == SqliteFcntlSizeHint && pArg != nint.Zero)
        {
            long adjusted = *(long*)pArg + MdVaultHeader.TotalHeaderSize;
            return inner->pMethods->xFileControl((nint)inner, op, (nint)(&adjusted));
        }
        return inner->pMethods->xFileControl((nint)inner, op, pArg);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoSectorSize(nint pFile)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xSectorSize((nint)inner);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoDeviceCharacteristics(nint pFile)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xDeviceCharacteristics((nint)inner);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoShmMap(nint pFile, int iPg, int pgsz, int isWrite, nint* pp)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xShmMap((nint)inner, iPg, pgsz, isWrite, pp);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoShmLock(nint pFile, int offset, int n, int flags)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xShmLock((nint)inner, offset, n, flags);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void IoShmBarrier(nint pFile)
    {
        var inner = GetInnerFile(pFile);
        inner->pMethods->xShmBarrier((nint)inner);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int IoShmUnmap(nint pFile, int deleteFlag)
    {
        var inner = GetInnerFile(pFile);
        return inner->pMethods->xShmUnmap((nint)inner, deleteFlag);
    }
}
