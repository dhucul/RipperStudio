using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RipperStudio.Core.Ripping;

namespace RipperStudio.Wpf;

/// <summary>
/// Interaction logic for MainWindow.xaml — drives the rip workflow:
/// Browse → set start VA + identifier → add endpoints → Start trace →
/// classify data references → Save to .asm.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ObservableCollection<Endpoint> _endpoints = [];
    // Inclusive "stop after" boundaries. Reuses the Endpoint record purely as a VA+Display
    // holder; unlike an endpoint, the trace DECODES these but doesn't follow their successors.
    private readonly ObservableCollection<Endpoint> _stopAfter = [];
    private readonly ObservableCollection<DataReference> _dataRefs = [];
    // Rebuilt wholesale each trace and assigned to the ListBox as one reset (not an
    // ObservableCollection added to item-by-item), so a large rip doesn't fire N notifications.
    private List<DisasmLine> _disasm = [];
    private readonly ObservableCollection<CallSiteVm> _callSites = [];

    /// <summary>Call-instruction VAs the user has ticked to follow (Selected mode).</summary>
    private readonly HashSet<ulong> _followedCallSites = [];
    private CallFollowMode _callMode = CallFollowMode.Recursive;

    /// <summary>
    /// User data-reference classifications, keyed by VA, so they survive the
    /// re-traces that rebuild the data-ref list (e.g. live call-follow re-traces).
    /// </summary>
    private readonly Dictionary<ulong, DataRefKind> _dataKindOverrides = [];

    /// <summary>Repoints (external stub VA -> chosen name), survive re-traces like the kind overrides.</summary>
    private readonly Dictionary<ulong, string> _symbolRenames = [];

    // Live-re-trace debounce: coalesce a burst of toggles into one trace.
    private bool _retracePending;
    private ulong? _retraceKeepSite;
    private int _traceCount;
    private long _sessionGeneration;
    private readonly OperationTracker _operations = new();
    private readonly CancellationTokenSource _closingCts = new();
    private bool _closeApproved;
    private bool _closing;

    private RipSession? _session;
    private RipResult? _rip;
    private Dictionary<ulong, RippedInstruction> _instrByVa = [];
    private bool _suppressKindEvent;
    private readonly Dictionary<ulong, string> _dataSearchText = [];
    private DispatcherTimer? _disasmFilterTimer;
    private DispatcherTimer? _dataFilterTimer;

    // Disassembly navigation: VA -> the line to scroll to, reverse xrefs (target -> sources),
    // and a back/forward history of visited VAs.
    private DisasmRenderer? _disasmRenderer; // formats lines on demand (lazy); also used for the file view
    private readonly Dictionary<ulong, DisasmLine> _lineByVa = [];
    private readonly Dictionary<ulong, List<ulong>> _xrefsTo = [];
    private readonly Stack<ulong> _navBack = new();
    private readonly Stack<ulong> _navForward = new();

    /// <summary>How addresses typed into the input fields are interpreted.</summary>
    private enum AddrMode { Va, Rva }
    private AddrMode _addrMode = AddrMode.Va;

    public MainWindow()
    {
        InitializeComponent();
        EndpointList.ItemsSource = _endpoints;
        StopAfterList.ItemsSource = _stopAfter;
        DataRefList.ItemsSource = _dataRefs;
        DisasmList.ItemsSource = _disasm;
        CallList.ItemsSource = _callSites;

        // A filtered view over the data refs, driven by the Filter box.
        _dataRefsView = CollectionViewSource.GetDefaultView(_dataRefs);
        _dataRefsView.Filter = DataRefFilter;

        _disasmFilterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _disasmFilterTimer.Tick += (_, _) =>
        {
            _disasmFilterTimer.Stop();
            _disasmView?.Refresh();
        };
        _dataFilterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _dataFilterTimer.Tick += (_, _) =>
        {
            _dataFilterTimer.Stop();
            _dataRefsView.Refresh();
        };
    }

    private readonly ICollectionView _dataRefsView;

    // A filtered view over the disassembly, driven by the disassembly Filter box. Unlike the
    // data refs (a stable ObservableCollection), the line list is rebuilt and reassigned every
    // trace, so the view is (re)acquired and re-filtered in RenderDisassembly each time.
    private ICollectionView? _disasmView;

    private void OnDataSearchChanged(object sender, TextChangedEventArgs e)
    {
        _dataFilterTimer?.Stop();
        _dataFilterTimer?.Start();
    }

    private List<string> _disasmTerms = [];

    private void OnDisasmFilterChanged(object sender, TextChangedEventArgs e)
    {
        _disasmTerms = ParseFilterTerms(((TextBox)sender).Text);
        _disasmFilterTimer?.Stop();
        _disasmFilterTimer?.Start();
    }

    /// <summary>The All-terms (AND/OR) toggle changed — re-apply the filter under the new mode.</summary>
    private void OnDisasmFilterModeChanged(object sender, RoutedEventArgs e) => _disasmView?.Refresh();

    /// <summary>
    /// Flush a pending filter debounce so the view reflects the Filter box's current text right
    /// now. Setting <c>DisasmFilterBox.Text</c> only starts the 250 ms timer, so a caller that
    /// sets the text and reads the resulting line count in the same synchronous block would
    /// otherwise measure the *previous* (unfiltered) view. Used by the scripted demo checks.
    /// </summary>
    private void ApplyDisasmFilterNow()
    {
        _disasmFilterTimer?.Stop();
        _disasmView?.Refresh();
    }

    /// <summary>Reset button: clear the filter so the whole listing shows again.</summary>
    private void OnDisasmFilterReset(object sender, RoutedEventArgs e) => DisasmFilterBox.Clear();

    /// <summary>
    /// Clear an active disassembly filter when navigating to a line, so a jump/sync target
    /// that the filter would otherwise hide is always revealed. Clearing refreshes the view
    /// synchronously, so the subsequent ScrollIntoView lands on the now-visible line.
    /// </summary>
    private void ClearDisasmFilterForNav()
    {
        if (DisasmFilterBox.Text.Length == 0) return;
        _disasmFilterTimer?.Stop();
        DisasmFilterBox.Clear();
        _disasmFilterTimer?.Stop(); // Clear() raises TextChanged and starts it again.
        _disasmView?.Refresh();
    }

    /// <summary>Match a disassembly line against the Filter box. The query is tokenised into
    /// terms (see <see cref="ParseFilterTerms"/>); by default a line matches if it contains
    /// <em>any</em> term (OR), so "cmp mov" shows every cmp and every mov. With the "All terms"
    /// box ticked a line must contain <em>every</em> term (AND), e.g. "mov eax" finds only movs
    /// touching eax. Wrap a term in double quotes to match a literal phrase including its spaces,
    /// e.g. "cmp eax,5". All matching is case-insensitive. Empty filter (or one with no real
    /// terms) shows everything.</summary>
    private bool DisasmFilter(object item)
    {
        var terms = _disasmTerms;
        if (terms.Count == 0) return true;
        if (item is not DisasmLine line) return false;
        bool requireAll = DisasmFilterAndBox?.IsChecked == true;
        // The address is free metadata; line.Text formats the instruction on first touch. Test
        // the VA first so an address-shaped query never forces a format pass over the whole rip.
        string va = line.Va.ToString("X8");
        foreach (string term in terms)
        {
            bool hit = va.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || line.Text.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (requireAll) { if (!hit) return false; }   // AND: any miss rejects the line
            else if (hit) return true;                    // OR: any hit accepts the line
        }
        return requireAll;   // AND: every term matched; OR: none did
    }

    /// <summary>Split a filter query into terms. Whitespace separates terms, but text inside
    /// double quotes is a single term — spaces and all — so <c>"cmp eax,5"</c> matches that
    /// literal phrase. Empty terms (e.g. <c>""</c>) are dropped; an unclosed quote runs to the
    /// end of the query so the filter keeps narrowing while the closing quote is still being typed.</summary>
    private static List<string> ParseFilterTerms(string q)
    {
        var terms = new List<string>();
        int i = 0, n = q.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(q[i])) i++;   // skip space between terms
            if (i >= n) break;

            string term;
            if (q[i] == '"')                                 // quoted: one term up to the next quote
            {
                int start = ++i;
                while (i < n && q[i] != '"') i++;
                term = q[start..i];
                if (i < n) i++;                              // consume the closing quote
            }
            else                                            // bare: up to the next space or quote
            {
                int start = i;
                while (i < n && !char.IsWhiteSpace(q[i]) && q[i] != '"') i++;
                term = q[start..i];
            }
            if (term.Length != 0) terms.Add(term);
        }
        return terms;
    }

    /// <summary>Match a data ref against the Filter box (address / label / type / string content).</summary>
    private bool DataRefFilter(object item)
    {
        string q = DataSearchBox?.Text?.Trim() ?? "";
        if (q.Length == 0) return true;
        if (item is not DataReference d) return true;

        if (!_dataSearchText.TryGetValue(d.Va, out string? search))
            _dataSearchText[d.Va] = search = BuildDataSearchText(d);
        return search.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildDataSearchText(DataReference d)
    {
        string wide = d.Kind == DataRefKind.WideString ? d.PreviewWideString(64) : "";
        return $"{d.Va:X}\n{d.Label}\n{d.Kind}\n{d.PreviewString(64)}\n{wide}";
    }

    // ---- helpers ----

    private void Log(string message)
    {
        MessageLog.AppendText(message + "\n");
        MessageLog.ScrollToEnd();
    }
    private void LogLine() => MessageLog.AppendText("\n");

    /// <summary>Parse "407B47", "0x407B47", "407B47h" or "+1818E0" as a hex number.</summary>
    private static bool TryParseHexNumber(string text, out ulong value, out bool forceRva)
    {
        value = 0;
        forceRva = false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (text.StartsWith('+')) { forceRva = true; text = text[1..].Trim(); }
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        else if (text.EndsWith("h", StringComparison.OrdinalIgnoreCase)) text = text[..^1];
        return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Resolve an input field to a full VA, honouring the VA/RVA mode and a leading '+'.</summary>
    private bool TryResolveAddress(string text, out ulong va)
    {
        va = 0;
        if (!TryParseHexNumber(text, out ulong value, out bool forceRva)) return false;
        bool asRva = forceRva || _addrMode == AddrMode.Rva;
        if (!asRva)
        {
            va = value;
            return true;
        }

        if (_session is null || value > uint.MaxValue ||
            value > ulong.MaxValue - _session.Pe.ImageBase)
            return false;
        va = _session.Pe.ImageBase + value;
        return true;
    }

    // ---- VA / RVA address mode ----

    private void OnStartVaChanged(object sender, TextChangedEventArgs e) => UpdateStartEcho();

    private void OnAddrModeChanged(object sender, RoutedEventArgs e)
    {
        var newMode = ReferenceEquals(sender, RvaModeRadio) ? AddrMode.Rva : AddrMode.Va;
        if (newMode == _addrMode) return; // also guards the initial Checked during InitializeComponent

        // Rewrite the input fields so they still point at the same address under the new mode.
        TextBox[] boxes = [StartVaBox, EndpointVaBox, StopAfterVaBox, GotoBox];
        if (_session is not null)
        {
            ulong imageBase = _session.Pe.ImageBase;
            foreach (var box in boxes)
            {
                if (!TryParseHexNumber(box.Text, out ulong value, out bool explicitRva) || explicitRva) continue;
                bool representable = newMode == AddrMode.Rva
                    ? value >= imageBase && value - imageBase <= uint.MaxValue
                    : value <= uint.MaxValue && value <= ulong.MaxValue - imageBase;
                if (representable) continue;
                (_addrMode == AddrMode.Va ? VaModeRadio : RvaModeRadio).IsChecked = true;
                Log($"Address '{box.Text}' cannot be converted to {newMode}.");
                return;
            }
            foreach (var box in boxes) ConvertBox(box, newMode);
        }
        _addrMode = newMode;
        UpdateStartEcho();
    }

    private void ConvertBox(TextBox box, AddrMode newMode)
    {
        if (_session is null) return;
        string t = box.Text?.Trim() ?? "";
        if (t.Length == 0 || t.StartsWith('+')) return; // empty or explicit '+': leave as the user wrote it
        if (!TryParseHexNumber(t, out ulong value, out _)) return;

        ulong baseAddr = _session.Pe.ImageBase;
        if (_addrMode == AddrMode.Rva &&
            (value > uint.MaxValue || value > ulong.MaxValue - baseAddr))
            return;
        ulong currentVa = _addrMode == AddrMode.Rva ? baseAddr + value : value;
        if (newMode == AddrMode.Rva && currentVa < baseAddr) return;
        ulong shown = newMode == AddrMode.Rva ? currentVa - baseAddr : currentVa;
        box.Text = shown.ToString("X");
    }

    /// <summary>Show the resolved counterpart of the start box (VA↔RVA) so the math is visible.</summary>
    private void UpdateStartEcho()
    {
        if (StartVaEcho is null) return; // TextChanged can fire during InitializeComponent
        if (_session is null || !TryResolveAddress(StartVaBox.Text, out ulong va))
        {
            StartVaEcho.Text = "";
            return;
        }
        ulong baseAddr = _session.Pe.ImageBase;
        bool typedAsRva = _addrMode == AddrMode.Rva || StartVaBox.Text.TrimStart().StartsWith('+');
        StartVaEcho.Text = typedAsRva
            ? $"-> VA 0x{va:X}"
            : va >= baseAddr ? $"-> RVA 0x{va - baseAddr:X}" : "-> below image base";
    }

    // ---- Step 2: Browse / load ----

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a target executable",
            Filter = "Executables (*.exe;*.dll)|*.exe;*.dll|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var loaded = await LoadSessionAsync(dlg.FileName);
            if (_closing) { loaded?.Dispose(); return; }
            if (loaded is not null) ReplaceSession(loaded, dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not load file",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

    }

    private async Task<RipSession?> LoadSessionAsync(string path)
    {
        if (_closing || _operations.Count != 0) return null;
        using var operation = _operations.TryBegin("Load");
        if (operation is null) return null;
        UpdateOperationControls();
        try
        {
            var session = await Task.Run(() => RipSession.Load(path, _closingCts.Token));
            if (_closing) { session.Dispose(); return null; }
            return session;
        }
        catch (OperationCanceledException) when (_closing) { return null; }
        finally { operation.Dispose(); UpdateOperationControls(); }
    }

    private void ReplaceSession(RipSession session, string path)
    {
        if (_tracing || _operations.Count != 0)
        {
            session.Dispose();
            throw new InvalidOperationException("Wait for the current background operation to finish.");
        }

        RipSession? previous = _session;
        _session = session;
        _sessionGeneration++;
        try
        {
            ApplyLoadedSession(path);
        }
        catch
        {
            _session = previous;
            _sessionGeneration++;
            session.Dispose();
            throw;
        }
        previous?.Dispose();
    }

    /// <summary>Wire a freshly loaded <see cref="_session"/> into the UI + message log.</summary>
    private void ApplyLoadedSession(string path)
    {
        FilePath.Text = path;
        _rip = null;
        _callSites.Clear();
        _retracePending = false;
        _retraceKeepSite = null;
        _retraceIdle = Task.CompletedTask;
        _traceCount = 0;
        _callMode = CallFollowMode.Recursive;
        RecursiveRadio.IsChecked = true;
        EndpointVaBox.Clear();
        StopAfterVaBox.Clear();
        GotoBox.Clear();
        _instrByVa = [];            // these belong to the previous session's (disposed) PeFile
        RenderDisassembly();        // clears the listing + navigation maps/history (rip is null)
        _dataRefs.Clear();
        _endpoints.Clear();         // endpoints are VAs specific to the previous file
        _stopAfter.Clear();         // (same — stop-after VAs are per-file)
        _dataKindOverrides.Clear(); // classifications belong to the previous file
        _followedCallSites.Clear();
        _symbolRenames.Clear();
        _dataSearchText.Clear();
        DataSearchBox.Clear();      // filter is per-file
        DisasmFilterBox.Clear();    // (same — the disassembly filter is per-file)
        DisasmFilterAndBox.IsChecked = false; // reset AND/OR mode back to the OR default
        ClearFileView();

        MessageLog.Clear();
        Log($"Loaded {Path.GetFileName(path)}");
        Log(_session!.LoadReport()); // sections / imports / image kind (x86|x64 EXE|DLL)
        Log($"ImageBase 0x{_session.Pe.ImageBase:X}" +
            (_session.HasEntryPoint ? $", entry point 0x{_session.EntryPointVa:X}" : ", no entry point"));
        LogLine();

        // Prefill the start point with the entry point so any loaded image is
        // immediately tracable; the user overwrites it with the address from their
        // debugger. Honour the current mode (RVA = AddressOfEntryPoint as-is).
        if (_session.HasEntryPoint)
            StartVaBox.Text = (_addrMode == AddrMode.Rva
                ? _session.Pe.AddressOfEntryPoint
                : _session.EntryPointVa).ToString("X");
        else StartVaBox.Clear();
        UpdateStartEcho();

        LoadSummary.Text = $"{_session.KindName} · {_session.SectionCount:X2}h sections · {_session.ImportCount:X}h imports";
        TraceButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        ResetStartButton.IsEnabled = _session.HasEntryPoint;
        SaveButton.IsEnabled = false;
        CheckButton.IsEnabled = false;
        RepointButton.IsEnabled = false;
        ExportBytesButton.IsEnabled = false;
        VerifyBytesButton.IsEnabled = false;
        SaveProjectButton.IsEnabled = true; // a project can be saved as soon as a file is loaded
    }

    /// <summary>Debug entry used by <c>--demo</c>: load a file and run a trace immediately.</summary>
    public void RunDemo(string path, ulong startValue, IReadOnlyList<ulong> endpoints, bool rva = false,
        bool simulateTick = false, bool kindTest = false, bool multiTick = false, bool checkAsm = false,
        bool saveProj = false, bool navTest = false, bool repoint = false, bool repointDlg = false,
        bool wide = false, bool cexport = false, bool dataSearch = false, bool verify = false,
        bool disasmFilter = false, bool disasmNav = false)
    {
        RipSession demoSession;
        try
        {
            demoSession = RipSession.Load(path);
            ReplaceSession(demoSession, path);
        }
        catch (Exception ex) { Log($"demo load failed: {ex.Message}"); return; }

        ulong DemoVa(ulong value)
        {
            if (!rva) return value;
            if (value > uint.MaxValue || value > ulong.MaxValue - demoSession.Pe.ImageBase)
                throw new ArgumentOutOfRangeException(nameof(value), "Demo RVA is outside the image's 32-bit RVA range.");
            return demoSession.Pe.ImageBase + value;
        }
        ulong startVa;
        List<ulong> endpointVas;
        try
        {
            startVa = DemoVa(startValue);
            endpointVas = endpoints.Select(DemoVa).ToList();
        }
        catch (Exception ex)
        {
            Log($"demo address failed: {ex.Message}");
            return;
        }

        if (rva) RvaModeRadio.IsChecked = true; // flips mode; converts the prefilled entry VA -> RVA
        StartVaBox.Text = startValue.ToString("X"); // interpreted per mode
        _endpoints.Clear();
        foreach (ulong va in endpointVas)
            _endpoints.Add(new Endpoint(va));

        // Demo the per-call picker: Selected mode with the first internal call pre-ticked.
        SelectedCallRadio.IsChecked = true;
        var probe = demoSession.Trace(new RipRequest { StartVa = startVa, CallMode = CallFollowMode.NonRecursive });
        var firstInternal = probe.CallSites.FirstOrDefault(c => c.IsInternal);
        if (firstInternal is not null) _followedCallSites.Add(firstInternal.SiteVa);

        RunTrace(verbose: true); // synchronous so the demo's scripted steps run after it completes
        if (_dataRefs.Count > 0) DataRefList.SelectedIndex = 0;

        // Run the reassembly check inline (synchronously) so a screenshot captures the result.
        if (checkAsm && _session is not null && _rip is not null)
            ReportReassembly(_session.CheckReassembly(_rip));

        // Save the demo's state (Selected mode + 1 followed call, plus a classification) so
        // --openproj can round-trip it through the real CaptureProject/ApplyProject path.
        if (saveProj && _session is not null)
        {
            if (_dataRefs.FirstOrDefault() is { } dr0) _dataKindOverrides[dr0.Va] = DataRefKind.Bytes;
            string projPath = Path.Combine(Path.GetTempPath(), "rip_demo.rsproj");
            // Guarded: an unwritable %TEMP% would otherwise escape RunDemo into OnStartup,
            // where nothing catches it, and take the process down at launch.
            try
            {
                RipProjectStore.Save(projPath, CaptureProject());
                Log($"[demo] saved project -> {projPath}");
            }
            catch (Exception ex) { Log($"[demo] save project failed: {ex.Message}"); }
        }

        // Exercise disassembly navigation: select the first branch/call whose target is in
        // the rip, follow it, and report (so a screenshot shows the jump + enabled Back).
        if (navTest && _disasm.FirstOrDefault(l => l.TargetVa is ulong tv && _lineByVa.ContainsKey(tv)) is { } src
            && src.TargetVa is ulong target)
        {
            DisasmList.SelectedItem = src;
            Log($"[navtest] at 0x{src.Va:X}, following branch to {SymbolOrVa(target)} (0x{target:X})");
            JumpTo(target);
            int xrefs = _xrefsTo.TryGetValue(target, out var xs) ? xs.Count : 0;
            Log($"[navtest] now at 0x{(DisasmList.SelectedItem as DisasmLine)?.Va:X}; " +
                $"back-stack={_navBack.Count}, xrefs to target={xrefs}");
        }

        // Repoint the first external stub to wsprintfA, re-trace, and jump to a call site so a
        // screenshot shows "call wsprintfA" (exercises the real rename -> re-trace path).
        if (repoint && _rip is not null &&
            _rip.Symbols.Values.FirstOrDefault(s =>
                s.Kind is SymbolKind.UnfollowedCall or SymbolKind.Endpoint or SymbolKind.ExternBranch) is { } ext)
        {
            _symbolRenames[ext.Va] = "wsprintfA";
            Log($"[repoint] {DefaultStubName(ext.Va, ext.Kind)} -> wsprintfA; re-tracing");
            RunTrace(verbose: false);
            if (_xrefsTo.TryGetValue(ext.Va, out var callers) && callers.Count > 0) GoToLine(callers[0]);
            var rr = _session!.CheckReassembly(_rip!);
            Log($"[repoint] reassembly after repoint: {(rr.Success ? "PASS" : $"FAIL ({rr.ErrorCount} errors)")}");
        }

        // Open the real repoint dialog (modal) so a screenshot can capture it.
        if (repointDlg) OnRepoint(this, new RoutedEventArgs());

        // Round-trip byte-identity verify, inline (synchronous) for a screenshot.
        if (verify && _session is not null && _rip is not null) ReportRoundTrip(_session.VerifyRoundTrip(_rip));

        // Select a detected wide (UTF-16) string so a screenshot shows the Wide radio +
        // utf-16 preview. A recursive trace reaches them; the demo's Selected probe usually
        // doesn't, so switch and re-trace synchronously first.
        if (wide)
        {
            _callMode = CallFollowMode.Recursive;
            RecursiveRadio.IsChecked = true; // guarded no-op (field already set)
            RunTrace(verbose: false);
            if (_dataRefs.FirstOrDefault(d => d.Kind == DataRefKind.WideString) is { } wd)
            {
                DataRefList.SelectedItem = wd;
                DataRefList.ScrollIntoView(wd);
            }
        }

        // Write a C-array export to a temp file (bypassing the save dialog) for a screenshot.
        if (cexport && _session is not null && _rip is not null)
        {
            string cp = Path.Combine(Path.GetTempPath(), "rip_demo.c");
            File.WriteAllText(cp, _session.ExportCArray(_rip), Encoding.ASCII);
            Log($"[cexport] wrote C array ({_session.ExportBytes(_rip).Length} bytes) -> {cp}");
        }

        // Exercise the data-ref filter + click-to-sync: recursive trace (has strings), filter to
        // "Log", then select the first match (which syncs the disassembly to its reference).
        if (dataSearch)
        {
            _callMode = CallFollowMode.Recursive;
            RecursiveRadio.IsChecked = true; // guarded no-op
            RunTrace(verbose: false);
            DataSearchBox.Text = "Log";
            _dataFilterTimer?.Stop();
            _dataRefsView.Refresh();
            if (_dataRefsView.Cast<DataReference>().FirstOrDefault() is { } first)
            {
                DataRefList.SelectedItem = first;
                Log($"[datasearch] filtered to \"Log\", selected {first.Label} (0x{first.Va:X}); " +
                    $"synced disasm to 0x{(first.ReferencedFrom.Count > 0 ? first.ReferencedFrom[0] : 0):X}");
            }
        }

        // Exercise the disassembly filter: recursive trace, filter to "call", then report how
        // many lines remain visible vs the full listing (should be just the call instructions).
        if (disasmFilter)
        {
            _callMode = CallFollowMode.Recursive;
            RecursiveRadio.IsChecked = true; // guarded no-op
            RunTrace(verbose: false);
            DisasmFilterBox.Text = "call";
            ApplyDisasmFilterNow(); // the debounce would not have fired before the count below
            int shown = _disasmView?.Cast<object>().Count() ?? 0;
            Log($"[disasmfilter] filtered to \"call\": {shown} of {_disasm.Count} lines shown.");
        }

        // Auto-clear on navigation: filter to "call", then follow to the start instruction
        // (not a "call", so the filter would otherwise hide it) and confirm the filter cleared
        // and the target is selected + back in view.
        if (disasmNav)
        {
            _callMode = CallFollowMode.Recursive;
            RecursiveRadio.IsChecked = true; // guarded no-op
            RunTrace(verbose: false);
            DisasmFilterBox.Text = "call";
            ApplyDisasmFilterNow(); // ditto: measure the filtered view, not the pre-debounce one
            int filtered = _disasmView?.Cast<object>().Count() ?? 0;
            JumpTo(_rip!.StartVa);
            var sel = DisasmList.SelectedItem as DisasmLine;
            int after = _disasmView?.Cast<object>().Count() ?? 0;
            Log($"[disasmnav] filtered to \"call\" ({filtered} lines), then followed to 0x{_rip.StartVa:X}: " +
                $"filter now \"{DisasmFilterBox.Text}\" (cleared={DisasmFilterBox.Text.Length == 0}), " +
                $"selected=0x{sel?.Va:X}, showing {after} lines.");
        }

        // Simulate a user ticking an unfollowed call (same path as a real Click) to
        // exercise the live re-trace. The re-trace runs deferred on the dispatcher.
        if (simulateTick)
        {
            var vm = _callSites.FirstOrDefault(c => c.IsInternal && !c.Followed);
            if (vm is not null)
            {
                Log($"[demo] simulating a live tick on call site {vm.Site}");
                ApplyCallFollow(vm.SiteVa, true); // same path the Checked handler takes
            }
        }

        // Verify a data-ref classification survives a live re-trace.
        if (kindTest) RunKindTest();

        // Toggle several calls in one synchronous burst: the debounce should collapse
        // them into a SINGLE re-trace (watch the Trace # not jump by more than one).
        if (multiTick)
        {
            var picks = _callSites.Where(c => c.IsInternal && !c.Followed).Take(3).ToList();
            int before = _traceCount;
            Log($"[multitick] toggling {picks.Count} calls in one burst (trace # is {before})");
            foreach (var vm in picks) ApplyCallFollow(vm.SiteVa, true);
            AfterRetrace(
                () => Log($"[multitick] settled at trace #{_traceCount} (delta {_traceCount - before}; debounced => 1)"));
        }
    }

    private void RunKindTest()
    {
        var dr = _dataRefs.FirstOrDefault();
        var call = _callSites.FirstOrDefault(c => c.IsInternal && !c.Followed);
        if (dr is null || call is null) { Log("[kindtest] need >=1 data ref and an unfollowed call; skipped"); return; }

        ulong va = dr.Va;
        var original = dr.Kind;
        var target = original == DataRefKind.Bytes ? DataRefKind.Dword : DataRefKind.Bytes;
        _dataKindOverrides[va] = target;      // same as OnKindChanged
        dr.Kind = target;
        Log($"[kindtest] classified data ref 0x{va:X} as {target} (was {original})");

        ApplyCallFollow(call.SiteVa, true);   // queues a deferred live re-trace (rebuilds _dataRefs)
        AfterRetrace(() =>                     // runs once that re-trace has actually completed
        {
            var after = _dataRefs.FirstOrDefault(x => x.Va == va);
            string result = after is null ? "MISSING"
                : after.Kind == target ? $"PASS (still {target})"
                : $"FAIL (reverted to {after.Kind})";
            Log($"[kindtest] after live re-trace, 0x{va:X} -> {result}");
        });
    }

    // ---- Steps 3-4: endpoints ----

    private void OnAddEndpoint(object sender, RoutedEventArgs e)
    {
        if (_tracing) return;

        if (!TryResolveAddress(EndpointVaBox.Text, out ulong va))
        {
            Log($"! Not a valid hex address: '{EndpointVaBox.Text}'");
            return;
        }
        if (_endpoints.Any(x => x.Va == va))
        {
            Log($"Endpoint 0x{va:X} already present.");
            return;
        }
        _endpoints.Add(new Endpoint(va));
        bool typedAsRva = _session is not null &&
            (_addrMode == AddrMode.Rva || EndpointVaBox.Text.TrimStart().StartsWith('+'));
        if (typedAsRva)
            Log($"Endpoint RVA 0x{va - _session!.Pe.ImageBase:X} -> VA 0x{va:X}");
        EndpointVaBox.Clear();
    }

    private void OnRemoveEndpoint(object sender, RoutedEventArgs e)
    {
        if (_tracing) return;

        if (EndpointList.SelectedItem is Endpoint ep) _endpoints.Remove(ep);
    }

    // ---- Inclusive "stop after" boundaries: keep this instruction, end the path after it ----

    private void OnAddStopAfter(object sender, RoutedEventArgs e)
    {
        if (_tracing) return;

        if (!TryResolveAddress(StopAfterVaBox.Text, out ulong va))
        {
            Log($"! Not a valid hex address: '{StopAfterVaBox.Text}'");
            return;
        }
        if (_stopAfter.Any(x => x.Va == va))
        {
            Log($"Stop-after 0x{va:X} already present.");
            return;
        }
        _stopAfter.Add(new Endpoint(va));
        bool typedAsRva = _session is not null &&
            (_addrMode == AddrMode.Rva || StopAfterVaBox.Text.TrimStart().StartsWith('+'));
        if (typedAsRva)
            Log($"Stop-after RVA 0x{va - _session!.Pe.ImageBase:X} -> VA 0x{va:X}");
        StopAfterVaBox.Clear();
    }

    private void OnRemoveStopAfter(object sender, RoutedEventArgs e)
    {
        if (_tracing) return;

        if (StopAfterList.SelectedItem is Endpoint ep) _stopAfter.Remove(ep);
    }

    // ---- Step 5: Start trace ----

    private CancellationTokenSource? _traceCts;
    private bool _tracing;

    /// <summary>Build a rip request from the current UI state, or null if the start address is invalid.</summary>
    private RipRequest? BuildTraceRequest()
    {
        if (_session is null) return null;
        if (!TryResolveAddress(StartVaBox.Text, out ulong startVa))
        {
            Log($"! Not a valid start address: '{StartVaBox.Text}'");
            return null;
        }

        if (!int.TryParse(MaxInstrBox.Text.Trim(), out int cap) || cap < 0)
        {
            Log("! Instruction cap must be zero or a positive whole number.");
            return null;
        }

        var request = new RipRequest
        {
            StartVa = startVa,
            Identifier = string.IsNullOrWhiteSpace(IdentifierBox.Text) ? "Keygen" : IdentifierBox.Text.Trim(),
            CallMode = _callMode,
            MaxInstructions = cap,
        };
        foreach (var ep in _endpoints) request.Endpoints.Add(ep);
        foreach (var s in _stopAfter) request.StopAfter.Add(s.Va);
        if (_callMode == CallFollowMode.Selected)
            foreach (var site in _followedCallSites) request.FollowedCallSites.Add(site);
        foreach (var (va, name) in _symbolRenames) request.SymbolRenames[va] = name;
        return request;
    }

    /// <summary>Wire a completed rip into the UI (overrides, disassembly, call list, data refs, log).</summary>
    private void ProcessTraceResult(RipResult rip, bool verbose)
    {
        _rip = rip;

        // Re-apply the user's data-ref classifications onto the fresh DataReference
        // objects (before RenderDisassembly so labels reflect the chosen kinds).
        foreach (var d in rip.DataReferences)
            if (_dataKindOverrides.TryGetValue(d.Va, out var kind)) d.Kind = kind;
        _dataSearchText.Clear();
        foreach (var d in rip.DataReferences)
            _dataSearchText[d.Va] = BuildDataSearchText(d);

        _instrByVa = rip.Instructions.ToDictionary(i => i.Va);
        RenderDisassembly();
        RebuildCallList();

        _dataRefs.Clear();
        foreach (var d in rip.DataReferences) _dataRefs.Add(d);

        int followed = rip.CallSites.Count(c => c.Followed);
        Log($"Trace #{++_traceCount} from 0x{rip.StartVa:X} ({rip.Request.Identifier}) [{_callMode}]: " +
            $"{rip.InstructionCount} instructions, {rip.DataReferences.Count} data refs, " +
            $"{rip.CallSites.Count} calls ({followed} followed).");
        foreach (var w in rip.Warnings.Take(40)) Log($"  · {w}");
        if (rip.Warnings.Count > 40) Log($"  · {rip.Warnings.Count - 40} more warnings (included in assembly export).");
        if (verbose) LogLine();
        UpdateOperationControls();
    }

    /// <summary>Synchronous trace — project restore and the scripted <c>--demo</c> steps, which
    /// need the rip complete when the call returns. Blocks the dispatcher for the duration, so
    /// anything the user can trigger repeatedly should use <see cref="RunTraceAsync"/> instead.</summary>
    private bool RunTrace(bool verbose)
    {
        var request = BuildTraceRequest();
        if (request is null) return false;
        try { ProcessTraceResult(_session!.Trace(request), verbose); }
        catch (Exception ex) { Log($"! Trace failed: {ex.Message}"); return false; }
        return true;
    }

    /// <summary>
    /// Background, cancellable trace sharing the Start-trace button's plumbing. The live
    /// re-trace (ticking a call-follow checkbox) and Repoint route through here: with the
    /// default uncapped rip (<c>MaxInstructions = 0</c>) a synchronous re-trace would block
    /// the dispatcher for its whole duration, leaving the Stop button unreachable.
    /// </summary>
    private async Task<bool> RunTraceAsync(bool verbose)
    {
        if (_session is null || _tracing || _closing || _operations.IsBusy("Load")) return false;
        var request = BuildTraceRequest();
        if (request is null) return false;

        using var operation = _operations.TryBegin("Trace");
        if (operation is null) return false;
        _traceCts = new CancellationTokenSource();
        var cts = _traceCts;
        var token = cts.Token;
        var session = _session;
        long generation = _sessionGeneration;
        SetTracing(true);
        try
        {
            var rip = await Task.Run(() => session.Trace(request, token));
            if (_closing || generation != _sessionGeneration || !ReferenceEquals(session, _session))
                return false;
            ProcessTraceResult(rip, verbose); // partial result if it was stopped
            return true;
        }
        catch (Exception ex)
        {
            if (!_closing) Log($"! Trace failed: {ex.Message}");
            return false;
        }
        finally
        {
            operation.Dispose();
            SetTracing(false);
            cts.Dispose();
            if (ReferenceEquals(_traceCts, cts)) _traceCts = null;
            UpdateOperationControls();
        }
    }

    /// <summary>Start trace button: runs the trace off the UI thread so it stays responsive and stoppable.</summary>
    private async void OnStartTrace(object sender, RoutedEventArgs e) => await RunTraceAsync(verbose: true);

    private void OnStopRip(object sender, RoutedEventArgs e) => _traceCts?.Cancel();

    /// <summary>Reset the start address back to the image's entry point.</summary>
    private void OnResetStart(object sender, RoutedEventArgs e)
    {
        if (_session is null || !_session.HasEntryPoint) return;
        StartVaBox.Text = (_addrMode == AddrMode.Rva
            ? _session.Pe.AddressOfEntryPoint
            : _session.EntryPointVa).ToString("X");
        UpdateStartEcho();
    }

    /// <summary>Toggle the UI between idle and tracing (Start↔Stop).</summary>
    private void SetTracing(bool tracing)
    {
        _tracing = tracing;
        TraceButton.IsEnabled = !tracing;
        StopButton.IsEnabled = tracing;
        StartVaBox.IsReadOnly = tracing;
        IdentifierBox.IsReadOnly = tracing;
        MaxInstrBox.IsReadOnly = tracing;
        EndpointVaBox.IsReadOnly = tracing;
        StopAfterVaBox.IsReadOnly = tracing;
        VaModeRadio.IsEnabled = !tracing;
        RvaModeRadio.IsEnabled = !tracing;
        RecursiveRadio.IsEnabled = !tracing;
        NonRecursiveRadio.IsEnabled = !tracing;
        SelectedCallRadio.IsEnabled = !tracing;
        ResetStartButton.IsEnabled = !tracing && _session?.HasEntryPoint == true;
        AddEndpointButton.IsEnabled = !tracing;
        RemoveEndpointButton.IsEnabled = !tracing;
        AddStopAfterButton.IsEnabled = !tracing;
        RemoveStopAfterButton.IsEnabled = !tracing;
        CallsGroup.IsEnabled = !tracing;
        SaveProjectButton.IsEnabled = !tracing && _session is not null;
        UpdateOperationControls();
    }

    private void UpdateOperationControls()
    {
        bool idleInput = !_closing && !_tracing && !_operations.IsBusy("Load");
        bool exportable = idleInput && _rip is { InstructionCount: > 0 };
        bool writing = _operations.IsBusy("FileWrite");
        TraceButton.IsEnabled = idleInput && _session is not null;
        SaveButton.IsEnabled = exportable && !writing;
        ExportBytesButton.IsEnabled = exportable && !writing;
        SaveProjectButton.IsEnabled = idleInput && _session is not null && !writing;
        CheckButton.IsEnabled = exportable && !_operations.IsBusy("Reassembly");
        VerifyBytesButton.IsEnabled = exportable && !_operations.IsBusy("Verify");
        RepointButton.IsEnabled = exportable;
        bool canSwitch = !_closing && _operations.Count == 0 && !_tracing;
        BrowseButton.IsEnabled = canSwitch;
        OpenProjectButton.IsEnabled = canSwitch;
    }

    /// <summary>
    /// Re-trace on the dispatcher so the triggering check finishes first. Debounced:
    /// while a re-trace is already queued, further toggles only update the follow-set
    /// (the caller already did) and the row to keep in view — they don't queue another
    /// trace — so a burst of rapid ticks collapses into one re-trace of the final state.
    /// </summary>
    private void RetraceLive(ulong? keepSite = null)
    {
        if (_session is null || _rip is null || _tracing) return; // not while a bg Start-trace runs
        if (keepSite is not null) _retraceKeepSite = keepSite;
        if (_retracePending) return;

        _retracePending = true;
        long generation = _sessionGeneration;
        Dispatcher.InvokeAsync(() =>
        {
            if (generation != _sessionGeneration) return;
            _retracePending = false; // allow toggles made after this point to queue afresh
            ulong? keep = _retraceKeepSite;
            _retraceKeepSite = null;
            if (_tracing || _closing) return;
            // Assigned synchronously here (RetraceAsync runs up to its first await before
            // returning), so anything queued behind this callback can observe the real task.
            _retraceIdle = RetraceAsync(keep);
        }, DispatcherPriority.Background);
    }

    private async Task RetraceAsync(ulong? keep)
    {
        if (await RunTraceAsync(verbose: false) && keep is ulong site) ScrollCallIntoView(site);
    }

    /// <summary>Completes when the in-flight live re-trace (if any) has finished.</summary>
    private Task _retraceIdle = Task.CompletedTask;

    /// <summary>Run <paramref name="then"/> on the UI thread once any queued or in-flight live
    /// re-trace has completed. The scripted demo checks use this rather than relying on
    /// dispatcher FIFO, which no longer orders correctly now the re-trace awaits a background
    /// trace instead of running inline.</summary>
    private void AfterRetrace(Action then) =>
        Dispatcher.InvokeAsync(async () =>
        {
            try { await _retraceIdle; } catch { /* the re-trace already logged its failure */ }
            if (!_closing) then();
        }, DispatcherPriority.Background);

    private void ScrollCallIntoView(ulong siteVa)
    {
        var vm = _callSites.FirstOrDefault(c => c.SiteVa == siteVa);
        if (vm is null) return;
        CallList.SelectedItem = vm;
        CallList.ScrollIntoView(vm);
    }

    private void RenderDisassembly()
    {
        _lineByVa.Clear();
        _xrefsTo.Clear();
        _navBack.Clear();
        _navForward.Clear();
        UpdateNavButtons();

        // Build the line list (and the nav maps) from cheap metadata only — no text is
        // formatted here; each instruction line formats itself lazily when scrolled into view.
        _disasmRenderer = _rip is null ? null : new DisasmRenderer(_rip);
        var lines = _disasmRenderer is null ? new List<DisasmLine>() : _disasmRenderer.BuildLines();
        foreach (var line in lines)
        {
            _lineByVa.TryAdd(line.Va, line); // label line (emitted first) wins at a shared VA
            if (line.TargetVa is ulong t)
            {
                if (!_xrefsTo.TryGetValue(t, out var list)) _xrefsTo[t] = list = [];
                list.Add(line.Va);
            }
        }

        // Assign the whole list at once (one Reset) rather than N item notifications.
        _disasm = lines;
        DisasmList.ItemsSource = _disasm;

        // Re-acquire the default view over the fresh list and re-apply the active filter, so a
        // filter typed before a (re-)trace keeps applying to the new listing.
        _disasmView = CollectionViewSource.GetDefaultView(_disasm);
        _disasmView.Filter = DisasmFilter;
    }

    // ---- disassembly navigation (double-click to follow, back/forward, goto, xrefs) ----

    /// <summary>Select + scroll to the line at <paramref name="va"/> (no history change).</summary>
    private void GoToLine(ulong va)
    {
        if (!_lineByVa.TryGetValue(va, out var line)) return;
        ClearDisasmFilterForNav(); // never let an active filter hide the navigation target
        DisasmList.SelectedItem = line;
        DisasmList.ScrollIntoView(line);
        DisasmList.Focus();
    }

    /// <summary>Navigate to <paramref name="va"/>, recording the current spot for Back.</summary>
    private void JumpTo(ulong va)
    {
        if (!_lineByVa.ContainsKey(va)) { Log($"0x{va:X} is not in the rip."); return; }
        if (DisasmList.SelectedItem is DisasmLine cur && cur.Va != va)
        {
            _navBack.Push(cur.Va);
            _navForward.Clear();
        }
        GoToLine(va);
        UpdateNavButtons();
    }

    private void OnNavBack(object sender, RoutedEventArgs e)
    {
        if (_navBack.Count == 0) return;
        if (DisasmList.SelectedItem is DisasmLine cur) _navForward.Push(cur.Va);
        GoToLine(_navBack.Pop());
        UpdateNavButtons();
    }

    private void OnNavForward(object sender, RoutedEventArgs e)
    {
        if (_navForward.Count == 0) return;
        if (DisasmList.SelectedItem is DisasmLine cur) _navBack.Push(cur.Va);
        GoToLine(_navForward.Pop());
        UpdateNavButtons();
    }

    private void UpdateNavButtons()
    {
        NavBackButton.IsEnabled = _navBack.Count > 0;
        NavForwardButton.IsEnabled = _navForward.Count > 0;
    }

    private void OnDisasmDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DisasmList.SelectedItem is DisasmLine line && line.TargetVa is ulong t) JumpTo(t);
    }

    private void OnDisasmKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DisasmList.SelectedItem is DisasmLine line && line.TargetVa is ulong t)
        { JumpTo(t); e.Handled = true; }
        else if (e.Key == Key.Escape && _navBack.Count > 0)
        { OnNavBack(sender, e); e.Handled = true; }
    }

    private void OnDisasmMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1) { OnNavBack(sender, e); e.Handled = true; }
        else if (e.ChangedButton == MouseButton.XButton2) { OnNavForward(sender, e); e.Handled = true; }
    }

    /// <summary>Right-click selects the row under the cursor so the context menu reflects it.</summary>
    private void OnDisasmRightDown(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(DisasmList, (DependencyObject)e.OriginalSource) is ListBoxItem item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void OnGoto(object sender, RoutedEventArgs e) => GotoFromBox();
    private void OnGotoKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) GotoFromBox(); }

    private void GotoFromBox()
    {
        if (_rip is null) return;
        if (!TryResolveAddress(GotoBox.Text, out ulong va)) { Log($"! Not a valid address: '{GotoBox.Text}'"); return; }
        ulong target = NearestInstrVa(va);
        if (_lineByVa.ContainsKey(target)) JumpTo(target);
        else Log($"0x{va:X} is not within the rip.");
    }

    /// <summary>The instruction VA at or just before <paramref name="va"/> (so a mid-instruction address lands).</summary>
    private ulong NearestInstrVa(ulong va)
    {
        if (_lineByVa.ContainsKey(va)) return va;
        // x86 instructions can cover at most 15 bytes. Prefer the latest containing start.
        for (ulong back = 1; back < 15 && back <= va; back++)
        {
            ulong start = va - back;
            if (_instrByVa.TryGetValue(start, out var instruction) && back < (ulong)instruction.Length)
                return start;
        }
        return va;
    }

    private void OnDisasmContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = DisasmList.ContextMenu!;
        menu.Items.Clear();
        if (DisasmList.SelectedItem is not DisasmLine line) { e.Handled = true; return; }

        if (line.TargetVa is ulong t && _lineByVa.ContainsKey(t))
        {
            var go = new MenuItem { Header = $"Go to target  ->  {SymbolOrVa(t)}" };
            go.Click += (_, _) => JumpTo(t);
            menu.Items.Add(go);
        }

        var xrefs = _xrefsTo.TryGetValue(line.Va, out var srcs) ? srcs : null;
        if (xrefs is { Count: > 0 })
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = $"Referenced from ({xrefs.Count}):", IsEnabled = false });
            foreach (ulong src in xrefs.Take(25))
            {
                ulong s = src;
                var mi = new MenuItem { Header = $"0x{s:X}   {InstrTextAt(s)}" };
                mi.Click += (_, _) => JumpTo(s);
                menu.Items.Add(mi);
            }
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "No target / no references", IsEnabled = false });
    }

    private string SymbolOrVa(ulong va) =>
        _rip is not null && _rip.Symbols.TryGetValue(va, out var s) ? s.Name : $"0x{va:X}";

    private string InstrTextAt(ulong va) =>
        _instrByVa.TryGetValue(va, out var insn)
            ? _disasmRenderer?.FormatText(insn) ?? ""
            : "";

    // ---- call following (recursive / non-recursive / selected) ----

    private void OnCallModeChanged(object sender, RoutedEventArgs e)
    {
        var newMode =
            ReferenceEquals(sender, NonRecursiveRadio) ? CallFollowMode.NonRecursive :
            ReferenceEquals(sender, SelectedCallRadio) ? CallFollowMode.Selected :
            CallFollowMode.Recursive;
        if (newMode == _callMode) return; // also guards the initial Checked during InitializeComponent

        // Entering Selected seeds the tick-set from whatever is currently followed, so
        // you start from the present rip and just untick the calls you don't want.
        if (newMode == CallFollowMode.Selected && _rip is not null)
        {
            _followedCallSites.Clear();
            foreach (var c in _rip.CallSites.Where(c => c.Followed))
                _followedCallSites.Add(c.SiteVa);
            foreach (var vm in _callSites) vm.Followed = _followedCallSites.Contains(vm.SiteVa);
        }
        _callMode = newMode;
        RefreshCallEditability();
        RetraceLive(); // apply the new mode immediately
    }

    /// <summary>
    /// Checked/Unchecked fires on any IsChecked change — real clicks, keyboard, AND
    /// UI Automation — but also when the binding initialises during list rebuild /
    /// virtualization. We distinguish a genuine toggle by comparing the new checkbox
    /// state against the authoritative follow-set: if they already agree, it's just
    /// the binding reflecting known state, so ignore it. (State-based, so it's robust
    /// against containers realizing asynchronously after a rebuild.)
    /// </summary>
    private void OnCallChecked(object sender, RoutedEventArgs e)
    {
        if (_closing || _tracing || _callMode != CallFollowMode.Selected) return; // checkboxes only act in Selected mode
        if (sender is not CheckBox { DataContext: CallSiteVm vm } cb) return;

        bool nowChecked = cb.IsChecked == true;
        if (nowChecked == _followedCallSites.Contains(vm.SiteVa)) return; // no real change
        ApplyCallFollow(vm.SiteVa, nowChecked);
    }

    /// <summary>Record a follow change for one call site and re-trace live (shared by UI + demo).</summary>
    private void ApplyCallFollow(ulong siteVa, bool follow)
    {
        if (_closing || _tracing || _rip is null || !_rip.CallSites.Any(c => c.SiteVa == siteVa && c.IsInternal)) return;
        if (follow) _followedCallSites.Add(siteVa);
        else _followedCallSites.Remove(siteVa);
        RetraceLive(keepSite: siteVa);
    }

    private void RefreshCallEditability()
    {
        foreach (var vm in _callSites)
            vm.Editable = _callMode == CallFollowMode.Selected && vm.IsInternal;
    }

    private void RebuildCallList()
    {
        _callSites.Clear();
        if (_rip is null) return;
        foreach (var c in _rip.CallSites)
            _callSites.Add(new CallSiteVm
            {
                SiteVa = c.SiteVa,
                TargetVa = c.TargetVa,
                IsInternal = c.IsInternal,
                IsEndpoint = c.IsEndpoint,
                Editable = _callMode == CallFollowMode.Selected && c.IsInternal,
                Followed = _callMode == CallFollowMode.Selected
                    ? c.IsInternal && _followedCallSites.Contains(c.SiteVa) : c.Followed,
            });
    }

    // ---- Step 5 (cont.): classify data references ----

    private void OnDataRefSelected(object sender, SelectionChangedEventArgs e)
    {
        if (DataRefList.SelectedItem is not DataReference dr) { ClearFileView(); return; }

        var sb = new StringBuilder();
        sb.AppendLine($"VA 0x{dr.Va:X}  ({(dr.ViaMemoryAccess ? "memory access" : "loaded offset")})");
        sb.AppendLine();
        sb.AppendLine(dr.HexPreview(64));
        string str = dr.PreviewString(64);
        if (!string.IsNullOrEmpty(str))
        {
            sb.AppendLine();
            sb.AppendLine($"ascii: \"{str}\"");
        }
        string wide = dr.PreviewWideString(64);
        if (!string.IsNullOrEmpty(wide))
        {
            sb.AppendLine();
            sb.AppendLine($"utf-16: L\"{wide}\"");
        }
        DataBytesView.Text = sb.ToString();

        var from = new StringBuilder();
        foreach (var fromVa in dr.ReferencedFrom)
            from.AppendLine($"{fromVa:X8}  {InstrTextAt(fromVa)}"); // formats on demand if not yet rendered
        DataRefsFromView.Text = from.ToString();

        // Reflect the current kind in the radio group without firing OnKindChanged.
        _suppressKindEvent = true;
        (dr.Kind switch
        {
            DataRefKind.String => KindString,
            DataRefKind.WideString => KindWide,
            DataRefKind.Dword => KindDword,
            DataRefKind.Qword => KindQword,
            _ => KindBytes,
        }).IsChecked = true;
        _suppressKindEvent = false;

        // Sync the disassembly to where this datum is referenced from (first site).
        if (dr.ReferencedFrom.Count > 0) SyncDisasmTo(dr.ReferencedFrom[0]);
    }

    /// <summary>Scroll+select a disassembly line without stealing focus or touching nav history
    /// (so browsing data refs keeps syncing the code view).</summary>
    private void SyncDisasmTo(ulong va)
    {
        if (_lineByVa.TryGetValue(va, out var line))
        {
            ClearDisasmFilterForNav(); // reveal the synced line even if a filter is active
            DisasmList.SelectedItem = line;
            DisasmList.ScrollIntoView(line);
        }
    }

    private void OnKindChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressKindEvent) return;
        if (DataRefList.SelectedItem is not DataReference dr) return;

        dr.Kind = sender switch
        {
            _ when sender == KindString => DataRefKind.String,
            _ when sender == KindWide => DataRefKind.WideString,
            _ when sender == KindDword => DataRefKind.Dword,
            _ when sender == KindQword => DataRefKind.Qword,
            _ => DataRefKind.Bytes,
        };
        _dataKindOverrides[dr.Va] = dr.Kind; // remember across re-traces
        _dataSearchText[dr.Va] = BuildDataSearchText(dr);
        DataRefList.Items.Refresh();
        _dataRefsView.Refresh();
    }

    private void OnProcessDataRefs(object sender, RoutedEventArgs e)
    {
        if (_rip is null) return;
        // Labels depend on each ref's chosen kind, so re-render the disassembly
        // so symbol substitution (e.g. aFormat vs dword_467E00) is up to date.
        DataRefList.Items.Refresh();
        RenderDisassembly();
        if (DataRefList.SelectedItem is DataReference selected)
            DataRefsFromView.Text = string.Join("\n", selected.ReferencedFrom.Select(va => $"{va:X8}  {InstrTextAt(va)}"));
        Log($"Processed {_dataRefs.Count} data references; disassembly relabelled.");
    }

    private void ClearFileView()
    {
        DataBytesView.Clear();
        DataRefsFromView.Clear();
    }

    // ---- Steps 6-7: Save to .asm ----

    private async void OnSaveAsm(object sender, RoutedEventArgs e)
    {
        if (_closing || _tracing || _operations.IsBusy("Load") || _session is null || _rip is null) return;
        using var operation = _operations.TryBegin("FileWrite");
        if (operation is null) return;
        var session = _session;
        var rip = _rip;
        UpdateOperationControls();
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "Save ripped routine", Filter = "Assembly source (*.asm)|*.asm|All files (*.*)|*.*",
                FileName = $"{rip.Request.Identifier}.asm",
            };
            if (dlg.ShowDialog(this) != true) return;
            string path = dlg.FileName;
            await Task.Run(() => AtomicFile.WriteAllText(path, session.ExportAsm(rip), Encoding.ASCII));
            if (!_closing) Log($"Saved {Path.GetFileName(path)} ({rip.InstructionCount} instructions).");
        }
        catch (Exception ex) { if (!_closing) Log($"! Save failed: {ex.Message}"); }
        finally { operation.Dispose(); UpdateOperationControls(); }
    }

    private async void OnExportBytes(object sender, RoutedEventArgs e)
    {
        if (_closing || _tracing || _operations.IsBusy("Load") || _session is null || _rip is null) return;
        using var operation = _operations.TryBegin("FileWrite");
        if (operation is null) return;
        var session = _session;
        var rip = _rip;
        UpdateOperationControls();
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "Export ripped bytes",
                Filter = "C array (*.c)|*.c|C header (*.h)|*.h|Raw binary (*.bin)|*.bin|All files (*.*)|*.*",
                FileName = $"{rip.Request.Identifier}.c",
            };
            if (dlg.ShowDialog(this) != true) return;
            string path = dlg.FileName;
            bool raw = path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
            await Task.Run(() =>
            {
                if (raw) AtomicFile.WriteAllBytes(path, session.ExportBytes(rip));
                else AtomicFile.WriteAllText(path, session.ExportCArray(rip), Encoding.ASCII);
            });
            if (!_closing) Log($"Exported {(raw ? "raw bytes" : "C array")} to {Path.GetFileName(path)}.");
        }
        catch (Exception ex) { if (!_closing) Log($"! Export bytes failed: {ex.Message}"); }
        finally { operation.Dispose(); UpdateOperationControls(); }
    }

    private async void OnVerifyBytes(object sender, RoutedEventArgs e)
    {
        if (_closing || _tracing || _operations.IsBusy("Load") || _session is null || _rip is null) return;
        using var operation = _operations.TryBegin("Verify");
        if (operation is null) return;
        var session = _session;
        var rip = _rip;
        UpdateOperationControls();
        Log("Verifying round-trip byte-identity (re-encoding each instruction)...");
        try
        {
            var result = await Task.Run(() => session.VerifyRoundTrip(rip, _closingCts.Token));
            if (!_closing && ReferenceEquals(session, _session) && ReferenceEquals(rip, _rip)) ReportRoundTrip(result);
        }
        catch (Exception ex) { if (!_closing) Log($"! Round-trip verify failed: {ex.Message}"); }
        finally { operation.Dispose(); UpdateOperationControls(); }
    }

    private void ReportRoundTrip(RoundTripResult r)
    {
        Log($"Round-trip: {r.Identical}/{r.Total} instructions byte-identical ({r.Percent:N1}%).");
        if (r.Mismatches.Count == 0)
        {
            Log("  every instruction re-encodes to its original bytes.");
        }
        else
        {
            int errs = r.Mismatches.Count(m => m.Error is not null);
            Log($"  {r.Mismatches.Count} differ" +
                (errs > 0 ? $" — {errs} encode error(s):" : " (alternate/redundant encodings, not errors):"));
            foreach (var m in r.Mismatches.Take(15))
                Log(m.Error is not null
                    ? $"  ! 0x{m.Va:X}: {m.Error}"
                    : $"  · 0x{m.Va:X}: {m.Original} -> {m.Reencoded}");
            if (r.Mismatches.Count > 15) Log($"  ... {r.Mismatches.Count - 15} more");
        }
        LogLine();
    }

    // ---- Reassembly check: prove the rip is standalone reassemblable MASM ----

    private async void OnCheckReassembly(object sender, RoutedEventArgs e)
    {
        if (_closing || _tracing || _operations.IsBusy("Load") || _session is null || _rip is null) return;
        using var operation = _operations.TryBegin("Reassembly");
        if (operation is null) return;
        var session = _session;
        var rip = _rip;
        UpdateOperationControls();
        Log($"Assembling the rip with {(session.Is64Bit ? "ml64" : "ml")} to verify it reassembles...");
        try
        {
            var result = await Task.Run(() => session.CheckReassembly(rip, token: _closingCts.Token));
            if (!_closing && ReferenceEquals(session, _session) && ReferenceEquals(rip, _rip)) ReportReassembly(result);
        }
        catch (Exception ex) { if (!_closing) Log($"! Reassembly check failed: {ex.Message}"); }
        finally { operation.Dispose(); UpdateOperationControls(); }
    }

    private void ReportReassembly(ReassemblyResult r)
    {
        if (!r.AssemblerFound)
        {
            Log("! " + r.Output);
            LogLine();
            return;
        }

        Log($"Assembler: {r.AssemblerPath}");
        if (r.Success)
            Log("PASS - the generated .asm assembled cleanly" +
                (r.WarningCount > 0 ? $" ({r.WarningCount} warning(s))." : "."));
        else
            Log($"FAIL - {r.ErrorCount} error(s), {r.WarningCount} warning(s) (exit {r.ExitCode}).");

        foreach (var d in r.Diagnostics.Take(40))
            Log($"  {(d.Severity == AsmSeverity.Error ? "!" : ".")} line {d.Line}: {d.Code} {d.Message}");
        if (r.Diagnostics.Count > 40)
            Log($"  ... {r.Diagnostics.Count - 40} more");

        // A failure with no parseable diagnostics (e.g. a fatal/unlined error): show the raw tail.
        if (!r.Success && r.Diagnostics.Count == 0 && r.Output.Trim().Length > 0)
            Log("  " + r.Output.Trim());

        if (r.AsmPath is not null)
            Log($"(.asm kept at {r.AsmPath})");
        LogLine();
    }

    // ---- Step 7: repoint external stubs to imports / custom names ----

    private async void OnRepoint(object sender, RoutedEventArgs e)
    {
        if (_session is null || _rip is null) return;

        var externals = _rip.Symbols.Values
            .Where(s => s.Kind is SymbolKind.Endpoint or SymbolKind.UnfollowedCall or SymbolKind.ExternBranch)
            .OrderBy(s => s.Va)
            .Select(s => (s.Va, Stub: DefaultStubName(s.Va, s.Kind), Kind: KindLabel(s.Kind)))
            .ToList();
        if (externals.Count == 0)
        {
            Log("No external stubs to repoint — the rip is self-contained.");
            return;
        }

        var imports = _session.Imports.Functions.Select(f => f.Symbol).Distinct().OrderBy(n => n);
        var dlg = new RepointWindow(externals, imports, _symbolRenames) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        foreach (var entry in dlg.Entries)
        {
            string name = (entry.RepointTo ?? "").Trim();
            if (name.Length > 0) _symbolRenames[entry.Va] = name;
            else _symbolRenames.Remove(entry.Va);
        }
        Log($"Repointed {_symbolRenames.Count} external symbol(s); re-tracing.");
        await RunTraceAsync(verbose: false);
    }

    /// <summary>The default (un-renamed) stub label for an external symbol, for display.</summary>
    private static string DefaultStubName(ulong va, SymbolKind kind) => kind switch
    {
        SymbolKind.Endpoint => $"endpoint_{va:X}",
        SymbolKind.ExternBranch => $"loc_{va:X}",
        _ => $"sub_{va:X}",
    };

    private static string KindLabel(SymbolKind kind) => kind switch
    {
        SymbolKind.Endpoint => "endpoint",
        SymbolKind.ExternBranch => "out-of-rip branch",
        _ => "unfollowed call",
    };

    // ---- Project save / load: persist the whole session so work resumes ----

    private void OnSaveProject(object sender, RoutedEventArgs e)
    {
        if (_closing || _tracing || _operations.IsBusy("Load") || _session is null) return;
        using var operation = _operations.TryBegin("FileWrite");
        if (operation is null) return;
        UpdateOperationControls();
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "Save rip project",
                Filter = $"Rip project (*{RipProjectStore.Extension})|*{RipProjectStore.Extension}|All files (*.*)|*.*",
                FileName = Path.GetFileNameWithoutExtension(_session.SourcePath) + RipProjectStore.Extension,
            };
            if (dlg.ShowDialog(this) != true) return;
            RipProjectStore.Save(dlg.FileName, CaptureProject());
            Log($"Saved project {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex) { Log($"! Save project failed: {ex.Message}"); }
        finally { operation.Dispose(); UpdateOperationControls(); }
    }

    private async void OnOpenProject(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open rip project",
            Filter = $"Rip project (*{RipProjectStore.Extension})|*{RipProjectStore.Extension}|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            await ApplyProjectAsync(RipProjectStore.Load(dlg.FileName), dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open project",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Snapshot the current UI/session state into a serialisable project.</summary>
    private RipProject CaptureProject()
    {
        if (!TryResolveAddress(StartVaBox.Text, out ulong startVa))
            throw new InvalidDataException($"Start address '{StartVaBox.Text}' is not valid.");
        if (!int.TryParse(MaxInstrBox.Text.Trim(), out int maxInstructions) || maxInstructions < 0)
            throw new InvalidDataException("Instruction cap must be zero or a positive whole number.");
        return new RipProject
        {
            SourcePath = _session!.SourcePath,
            Start = startVa.ToString("X"),
            Identifier = string.IsNullOrWhiteSpace(IdentifierBox.Text) ? "Keygen" : IdentifierBox.Text.Trim(),
            AddrMode = _addrMode.ToString(),
            CallMode = _callMode.ToString(),
            MaxInstructions = maxInstructions,
            Endpoints = _endpoints.Select(ep => ep.Va.ToString("X")).ToList(),
            StopAfter = _stopAfter.Select(s => s.Va.ToString("X")).ToList(),
            FollowedCallSites = _followedCallSites.OrderBy(x => x).Select(x => x.ToString("X")).ToList(),
            DataKinds = _dataKindOverrides.OrderBy(kv => kv.Key)
                .Select(kv => new DataKindOverride { Va = kv.Key.ToString("X"), Kind = kv.Value }).ToList(),
            Renames = _symbolRenames.OrderBy(kv => kv.Key)
                .Select(kv => new SymbolRename { Va = kv.Key.ToString("X"), Name = kv.Value }).ToList(),
        };
    }

    /// <summary>Load a project's source file and restore every choice, then re-trace.</summary>
    private async Task ApplyProjectAsync(RipProject project, string projectPath)
    {
        RipProjectStore.Validate(project);
        var addressMode = Enum.Parse<AddrMode>(project.AddrMode, ignoreCase: true);
        var callMode = Enum.Parse<CallFollowMode>(project.CallMode, ignoreCase: true);
        ulong startVa = RipProjectStore.ParseHexAddress(project.Start, "start address");
        var endpoints = project.Endpoints
            .Select(x => RipProjectStore.ParseHexAddress(x, "endpoint")).ToList();
        var stopAfter = project.StopAfter
            .Select(x => RipProjectStore.ParseHexAddress(x, "stop-after address")).ToList();
        var followedCalls = project.FollowedCallSites
            .Select(x => RipProjectStore.ParseHexAddress(x, "followed call site")).ToList();
        var dataKinds = project.DataKinds
            .Select(x => (Va: RipProjectStore.ParseHexAddress(x.Va, "data classification address"), x.Kind))
            .ToList();
        var renames = project.Renames
            .Select(x => (Va: RipProjectStore.ParseHexAddress(x.Va, "symbol rename address"), x.Name))
            .ToList();

        RipSession session;
        try
        {
            var loaded = await LoadSessionAsync(project.SourcePath);
            if (loaded is null) return;
            if (_closing) { loaded.Dispose(); return; }
            session = loaded;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                $"Could not load the project's source file:\n{project.SourcePath}\n\n{ex.Message}", ex);
        }
        if (addressMode == AddrMode.Rva && !session.Pe.TryVaToRva(startVa, out _))
        {
            ulong imageBase = session.Pe.ImageBase;
            session.Dispose();
            throw new InvalidDataException(
                $"Project start VA 0x{startVa:X} has no 32-bit RVA relative to image base 0x{imageBase:X}.");
        }
        ReplaceSession(session, project.SourcePath);

        // Set the backing field BEFORE the radio so the Checked handler sees no change and
        // no-ops (otherwise it would convert the address boxes / re-seed the follow set).
        _addrMode = addressMode;
        (_addrMode == AddrMode.Rva ? RvaModeRadio : VaModeRadio).IsChecked = true;

        _callMode = callMode;
        (_callMode switch
        {
            CallFollowMode.NonRecursive => NonRecursiveRadio,
            CallFollowMode.Selected => SelectedCallRadio,
            _ => RecursiveRadio,
        }).IsChecked = true;

        IdentifierBox.Text = project.Identifier;
        MaxInstrBox.Text = project.MaxInstructions.ToString();

        _endpoints.Clear();
        foreach (ulong ep in endpoints) _endpoints.Add(new Endpoint(ep));

        _stopAfter.Clear();
        foreach (ulong va in stopAfter) _stopAfter.Add(new Endpoint(va));

        _followedCallSites.Clear();
        foreach (ulong va in followedCalls) _followedCallSites.Add(va);

        _dataKindOverrides.Clear();
        foreach (var (va, kind) in dataKinds) _dataKindOverrides[va] = kind;

        _symbolRenames.Clear();
        foreach (var (va, name) in renames) _symbolRenames[va] = name;

        StartVaBox.Text = (_addrMode == AddrMode.Rva ? startVa - session.Pe.ImageBase : startVa).ToString("X");
        UpdateStartEcho();

        Log($"Opened project {Path.GetFileName(projectPath)} " +
            $"({project.Endpoints.Count} endpoint(s), {project.DataKinds.Count} classification(s)).");
        if (await RunTraceAsync(verbose: true)) Log("Project restored.");
    }

    /// <summary>Debug entry used by <c>--openproj</c>: load a .rsproj and restore it.</summary>
    public async void OpenProjectFromPath(string path)
    {
        try { await ApplyProjectAsync(RipProjectStore.Load(path), path); }
        catch (Exception ex) { Log($"! Open project failed: {ex.Message}"); }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeApproved) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        IsEnabled = false;
        _traceCts?.Cancel();
        _closingCts.Cancel();
        _disasmFilterTimer?.Stop();
        _dataFilterTimer?.Stop();
        // Keep the window/dispatcher alive until worker tasks AND their cleanup have finished.
        await _operations.StopAndDrain();
        _closeApproved = true;
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }

    protected override void OnClosed(EventArgs e)
    {
        _session?.Dispose();
        _session = null;
        _closingCts.Dispose();
        base.OnClosed(e);
    }
}
