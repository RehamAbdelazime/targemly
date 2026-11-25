// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.InteropServices;

namespace Targemly.App;

public static class Program
{
    // Explicit Windows taskbar identity: Targemly stays separate from the older Lite EXE.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [STAThread]
    public static void Main(string[] args)
    {
        try { _ = SetCurrentProcessExplicitAppUserModelID("Targemly.Desktop"); }
        catch (DllNotFoundException) { } // Non-Windows never launches the WPF app.
        catch (EntryPointNotFoundException) { }
        // OBS server chooses a free port; Targemly can run beside the original app.
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
