using CodexReset.Core;
using System.Security.Principal;

namespace CodexReset.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var instance = new Mutex(false, $@"Global\CodexReset.App.{identity.User!.Value}", out var firstInstance);
        if (!firstInstance) return;

        ApplicationConfiguration.Initialize();
        using var window = new MainForm(CodexEnvironment.ResolveHome());
        Application.Run(window);
        Task.Run(window.StopAsync).GetAwaiter().GetResult();
    }
}
