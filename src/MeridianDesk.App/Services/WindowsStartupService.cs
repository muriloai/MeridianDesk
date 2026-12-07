using Microsoft.Win32;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.App.Services;

public sealed class WindowsStartupService : IStartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "MeridianDesk";
    private readonly IAppDeploymentEnvironment? _deployment;

    public WindowsStartupService(IAppDeploymentEnvironment? deployment = null)
    {
        _deployment = deployment;
    }

    public bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(AppValueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    public void SetEnabled(bool enabled, string executablePath)
    {
        if (enabled && _deployment?.IsZeroResidueActive() == true)
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

        if (enabled)
        {
            key.SetValue(AppValueName, $"\"{executablePath}\" --minimized");
        }
        else
        {
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
    }

    public void RevalidatePathIfRegistered(string executablePath)
    {
        if (_deployment?.IsZeroResidueActive() == true || !IsRegistered())
            return;
        SetEnabled(true, executablePath);
    }
}
