using System.Runtime.InteropServices;
using MeridianDesk.Core.Resources;
using MeridianDesk.Infrastructure.Sync;

namespace MeridianDesk.App.Services;

/// <summary>
/// Pins only the dock window, not every window owned by Meridian Desk.
/// Windows does not expose window pinning in IVirtualDesktopManager; this Shell
/// interface is undocumented and must be checked each time the HWND is created.
/// </summary>
internal sealed class VirtualDesktopWindowScope
{
    private static readonly Guid ImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid PinnedAppsService = new("B5A399E7-1C87-46B8-88E9-FC5747B171BD");

    public bool TrySetVisibleOnAllDesktops(nint hwnd, bool visibleOnAllDesktops, out string? error)
    {
        error = null;
        if (hwnd == 0)
        {
            error = Strings.VDesktop_DockNotCreated;
            return false;
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        {
            error = Strings.VDesktop_WindowsVersionUnsupported;
            return false;
        }

        object? shellObject = null;
        object? viewCollectionObject = null;
        object? pinnedAppsObject = null;
        IApplicationView? view = null;
        try
        {
            var shellType = Type.GetTypeFromCLSID(ImmersiveShell, throwOnError: true)!;
            shellObject = Activator.CreateInstance(shellType)!;
            var shell = (IShellServiceProvider)shellObject;

            var collectionId = typeof(IApplicationViewCollection).GUID;
            Marshal.ThrowExceptionForHR(shell.QueryService(ref collectionId, ref collectionId, out viewCollectionObject));
            var collection = (IApplicationViewCollection)viewCollectionObject;
            Marshal.ThrowExceptionForHR(collection.GetViewForHwnd(hwnd, out view));
            if (view is null)
            {
                error = Strings.VDesktop_NotRecognizedAsAppWindow;
                return false;
            }

            var pinnedId = typeof(IVirtualDesktopPinnedApps).GUID;
            var serviceId = PinnedAppsService;
            Marshal.ThrowExceptionForHR(shell.QueryService(ref serviceId, ref pinnedId, out pinnedAppsObject));
            var pinnedApps = (IVirtualDesktopPinnedApps)pinnedAppsObject;
            Marshal.ThrowExceptionForHR(pinnedApps.IsViewPinned(view, out var isPinned));
            if ((isPinned != 0) != visibleOnAllDesktops)
            {
                Marshal.ThrowExceptionForHR(visibleOnAllDesktops
                    ? pinnedApps.PinView(view)
                    : pinnedApps.UnpinView(view));
            }

            Marshal.ThrowExceptionForHR(pinnedApps.IsViewPinned(view, out isPinned));
            if ((isPinned != 0) == visibleOnAllDesktops)
                return true;

            error = Strings.VDesktop_ChangeNotConfirmed;
            return false;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidCastException or PlatformNotSupportedException or TypeLoadException)
        {
            AppDiagnosticLog.Default.RecordException("VirtualDesktop", "TrySetVisibleOnAllDesktops", ex);
            error = Strings.Error_VirtualDesktopSetupFailed;
            return false;
        }
        finally
        {
            Release(view);
            Release(pinnedAppsObject);
            Release(viewCollectionObject);
            Release(shellObject);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object value);
    }

    // The view is passed through as an opaque COM interface. .NET's built-in
    // marshaller cannot project InterfaceIsIInspectable here.
    [ComImport, Guid("372E1D3B-38D3-42E4-A15B-8AB2B178F513"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationView;

    [ComImport, Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationViewCollection
    {
        [PreserveSig] int GetViews(out nint views);
        [PreserveSig] int GetViewsByZOrder(out nint views);
        [PreserveSig] int GetViewsByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out nint views);
        [PreserveSig] int GetViewForHwnd(nint hwnd, out IApplicationView view);
    }

    [ComImport, Guid("4CE81583-1E4C-4632-A621-07A53543148F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopPinnedApps
    {
        [PreserveSig] int IsAppIdPinned([MarshalAs(UnmanagedType.LPWStr)] string appId, out int pinned);
        [PreserveSig] int PinAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int UnpinAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int IsViewPinned(IApplicationView view, out int pinned);
        [PreserveSig] int PinView(IApplicationView view);
        [PreserveSig] int UnpinView(IApplicationView view);
    }
}
