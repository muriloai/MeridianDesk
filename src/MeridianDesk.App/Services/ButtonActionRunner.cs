using System.Windows.Controls;
using MeridianDesk.Core.Common;

namespace MeridianDesk.App.Services;

internal static class ButtonActionRunner
{
    public static Task RunAsync(ActionExecutionGate gate, object? sender, string actionKey, Func<Task> action) =>
        gate.TryRunAsync(actionKey, async () =>
        {
            var control = sender as Control;
            var wasEnabled = control?.IsEnabled ?? false;
            if (control is not null)
                control.IsEnabled = false;
            try
            {
                await action();
            }
            finally
            {
                if (control is not null)
                    control.IsEnabled = wasEnabled;
            }
        });
}
