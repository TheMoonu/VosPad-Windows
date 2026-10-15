using System;
using System.Windows.Forms;
using VosPad.Localization;

namespace PadCraft.DriverSetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            L10n.Init();
            if (args.Length == 3 && args[1] == "--language")
            {
                if (!L10n.Valid(args[2])) return 2;
                L10n.Use(args[2]);
                args = args[..1];
            }
            if (args.Length == 1 && args[0] == "--inspect")
            {
                Setup.Verify(AppContext.BaseDirectory);
                Console.WriteLine("Driver installer payload verified; no SDK methods or system changes executed.");
                return 0;
            }
            if (args.Length == 1)
            {
                if (args[0] == "--install") { Setup.Install(consent: true); return 0; }
                if (args[0] == "--uninstall") { Setup.Uninstall(); return 0; }
                if (args[0] == "--rollback") { Setup.Rollback(); return 0; }
                if (args[0] == "--commit") { Setup.Commit(); return 0; }
            }
            if (args.Length > 0 && !(args.Length == 1 && args[0] == "--preview")) return 2;
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var window = new SetupForm(args.Length == 1);
            Application.Run(window);
            return 0;
        }
        catch (Exception error)
        {
            try { if (args.Length == 1) Details.Save(args[0], error); } catch (Exception) { }
            if (args.Length > 0) { Console.Error.WriteLine(error.Message); return 1; }
            MessageBox.Show(error.Message, L10n.Text("VosPad 驱动向导"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
