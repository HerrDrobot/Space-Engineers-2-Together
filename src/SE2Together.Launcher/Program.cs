using System;
using System.Windows.Forms;
using SE2Together.Distribution;

namespace SE2Together.Launcher;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], ExternalUpdateHelper.ApplyUpdateFlag, StringComparison.OrdinalIgnoreCase))
        {
            return ExternalUpdateHelper.RunApplyUpdateWorker(args);
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new LauncherForm());
        return 0;
    }
}
