using System.Globalization;
using System.Windows;

namespace RipperStudio.Wpf;

/// <summary>
/// Interaction logic for App.xaml.
/// Debug launch hook (for screenshots / smoke-driving the UI):
///   RipperStudio.exe --demo &lt;file&gt; &lt;startVaHex&gt; [endpointVaHex ...]
/// loads the file and runs a trace on startup, then leaves the window populated.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Only the async handlers guard themselves. A throw in a synchronous handler — or in a
        // DisasmLine.Text formatted lazily inside a WPF binding — would otherwise tear the
        // process down with no diagnostic at all.
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "Unexpected error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        var win = new MainWindow();
        MainWindow = win;
        win.Show();

        // --demo <file> <startHex> [endpointHex …] [--rva] [--tick]
        var args = e.Args;

        // --openproj [path] : restore a saved project (defaults to the demo temp path).
        if (args.Length >= 1 && args[0] == "--openproj")
        {
            win.OpenProjectFromPath(args.Length >= 2 ? args[1]
                : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "rip_demo.rsproj"));
            return;
        }

        if (args.Length >= 3 && args[0] == "--demo")
        {
            bool rva = args.Contains("--rva");
            bool tick = args.Contains("--tick");
            bool kindTest = args.Contains("--kindtest");
            bool multiTick = args.Contains("--multitick");
            bool checkAsm = args.Contains("--checkasm");
            bool saveProj = args.Contains("--saveproj");
            bool navTest = args.Contains("--navtest");
            bool repoint = args.Contains("--repoint");
            bool repointDlg = args.Contains("--repointdlg");
            bool wide = args.Contains("--wide");
            bool cexport = args.Contains("--cexport");
            bool dataSearch = args.Contains("--datasearch");
            bool verify = args.Contains("--verify");
            bool disasmFilter = args.Contains("--disasmfilter");
            bool disasmNav = args.Contains("--disasmnav");
            var rest = args.Skip(1)
                .Where(a => a is not ("--rva" or "--tick" or "--kindtest" or "--multitick" or "--checkasm"
                    or "--saveproj" or "--navtest" or "--repoint" or "--repointdlg" or "--wide" or "--cexport"
                    or "--datasearch" or "--verify" or "--disasmfilter" or "--disasmnav")).ToArray();
            if (rest.Length >= 2 &&
                ulong.TryParse(rest[1].Replace("0x", ""), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out ulong startValue))
            {
                var endpoints = new List<ulong>();
                for (int i = 2; i < rest.Length; i++)
                    if (ulong.TryParse(rest[i].Replace("0x", ""), NumberStyles.HexNumber,
                            CultureInfo.InvariantCulture, out var ep))
                        endpoints.Add(ep);

                win.RunDemo(rest[0], startValue, endpoints, rva, tick, kindTest, multiTick, checkAsm, saveProj, navTest, repoint, repointDlg, wide, cexport, dataSearch, verify, disasmFilter, disasmNav);
            }
        }
    }
}
