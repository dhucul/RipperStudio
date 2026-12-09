using System.Globalization;
using RipperStudio.Core.Pe;
using RipperStudio.Core.Ripping;

// Two modes:
//   (no args)                         -> matrix: rip the entry point of an x86 EXE,
//                                        x64 EXE, x86 DLL and x64 DLL and report.
//   <path> [startVaHex] [endpoints…]  -> detailed single-file rip + .asm dump.

try
{
    if (args.Length > 0 && args[0] == "--reasm") return RunReasm(args.Skip(1).ToArray());
    if (args.Length > 0 && args[0] == "--proj") return RunProjectTest();
    if (args.Length > 0 && args[0] == "--bytes") return RunBytesTest(args.Skip(1).ToArray());
    if (args.Length > 0 && args[0] == "--ident") return RunIdentTest();
    if (args.Length > 0 && args[0] == "--stop") return RunStopTest();
    if (args.Length > 0 && args[0] == "--mem") return RunMemTest(args.Skip(1).ToArray());
    if (args.Length > 0 && args[0] == "--roundtrip") return RunRoundTrip(args.Skip(1).ToArray());
    return args.Length == 0 ? RunMatrix() : RunSingle(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{ex.GetType().Name}: {ex.Message}");
    return 1;
}

static int RunMatrix()
{
    string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    (string Want, string Path)[] candidates =
    [
        ("x64 EXE", $@"{win}\System32\notepad.exe"),
        ("x86 EXE", $@"{win}\SysWOW64\notepad.exe"),
        ("x64 DLL", $@"{win}\System32\version.dll"),
        ("x86 DLL", $@"{win}\SysWOW64\version.dll"),
    ];

    Console.WriteLine($"{"Want",-8} {"Detected",-9} {"Sec",4} {"Imp",6} {"Instr",6} {"Data",5} {"Asm",7}  Result");
    Console.WriteLine(new string('-', 70));

    int failures = 0;
    foreach (var (want, path) in candidates)
    {
        if (!File.Exists(path)) { Console.WriteLine($"{want,-8} (missing: {path})"); continue; }
        try
        {
            using var s = RipSession.Load(path);
            ulong start = PickStart(s);
            var req = new RipRequest { StartVa = start, Identifier = "Keygen", MaxInstructions = 5000 };
            var rip = s.Trace(req);
            string asm = s.ExportAsm(rip);

            bool ok = rip.InstructionCount > 0 && asm.Length > 0;
            // The cap warning is expected for entry-point rips and is not a failure.
            if (!ok) failures++;
            Console.WriteLine(
                $"{want,-8} {s.KindName,-9} {s.SectionCount,4} {s.ImportCount,6} " +
                $"{rip.InstructionCount,6} {rip.DataReferences.Count,5} {asm.Length,7}  {(ok ? "PASS" : "FAIL")}");
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine($"{want,-8} EXCEPTION  {ex.GetType().Name}: {ex.Message}");
        }
    }

    Console.WriteLine();
    Console.WriteLine(failures == 0 ? "All targets OK." : $"{failures} target(s) failed.");
    return failures == 0 ? 0 : 1;
}

static int RunSingle(string[] args)
{
    // Split flags (--norec, --nocap) from positional args (path, startVa, endpoints…).
    bool nonRecursive = args.Contains("--norec");
    bool noCap = args.Contains("--nocap");
    var pos = args.Where(a => !a.StartsWith("--")).ToArray();
    if (pos.Length == 0)
    {
        Console.Error.WriteLine("Usage: RipperStudio.Smoke <path> [startVaHex] [endpoints...] [--norec] [--nocap]");
        return 1;
    }

    string target = pos[0];
    if (!File.Exists(target)) { Console.Error.WriteLine($"Target not found: {target}"); return 1; }

    using var session = RipSession.Load(target);
    Console.WriteLine($"== {target} ==");
    Console.WriteLine(session.LoadReport());
    Console.WriteLine($"EntryPoint: 0x{session.EntryPointVa:X}  ImageBase: 0x{session.Pe.ImageBase:X}");
    Console.WriteLine();

    ulong start = pos.Length > 1
        ? ParseHex(pos[1])
        : PickStart(session);

    var request = new RipRequest
    {
        StartVa = start,
        Identifier = "Keygen",
        CallMode = nonRecursive ? CallFollowMode.NonRecursive : CallFollowMode.Recursive,
        MaxInstructions = noCap ? 0 : 20000,
    };
    for (int i = 2; i < pos.Length; i++)
        request.Endpoints.Add(new Endpoint(ParseHex(pos[i])));
    // --stopafter=<hexVa> (repeatable): inclusive boundary — rip the instruction, don't follow past it.
    foreach (var a in args)
        if (a.StartsWith("--stopafter=")) request.StopAfter.Add(ParseHex(a["--stopafter=".Length..]));

    var rip = session.Trace(request);
    Console.WriteLine($"Mode: {request.CallMode}");
    Console.WriteLine($"Ripped {rip.InstructionCount} instructions spanning {rip.ByteSpan} bytes; " +
        $"{rip.DataReferences.Count} data references.");
    int followed = rip.CallSites.Count(c => c.Followed);
    int externCalls = rip.Symbols.Values.Count(s => s.Kind == SymbolKind.UnfollowedCall);
    Console.WriteLine($"Call sites: {rip.CallSites.Count} ({followed} followed, " +
        $"{rip.CallSites.Count(c => c.IsInternal) - followed} internal-not-followed); extern stubs: {externCalls}.");
    foreach (var d in rip.DataReferences.Take(20))
        Console.WriteLine($"  0x{d.Va:X}  {d.Kind,-6}  {d.Label}");
    if (rip.DataReferences.Count > 20) Console.WriteLine($"  … {rip.DataReferences.Count - 20} more");
    foreach (var w in rip.Warnings) Console.WriteLine($"  · {w}");

    string asm = session.ExportAsm(rip);
    string outPath = Path.Combine(Path.GetTempPath(), $"rip_full_{Guid.NewGuid():N}.asm");
    AtomicFile.WriteAllText(outPath, asm);
    Console.WriteLine();
    Console.WriteLine($"Full .asm ({asm.Length} bytes) written to {outPath}");
    return 0;
}

// --reasm [file] [startVaHex] [endpoints…]
//   Self-tests the reassembly checker: locate ml/ml64, prove a clean source PASSes
//   and a broken one FAILs (with parsed diagnostics). If a file is given, also runs
//   a real rip through the checker (informational — entry rips hit the cap and may
//   have dangling targets, so that part is not asserted).
static int RunReasm(string[] args)
{
    Console.WriteLine("== Reassembly check (MASM ml / ml64) ==");
    string? ml64 = Reassembler.FindAssembler(x64: true);
    string? ml = Reassembler.FindAssembler(x64: false);
    Console.WriteLine($"ml64.exe: {ml64 ?? "(not found)"}");
    Console.WriteLine($"ml.exe  : {ml ?? "(not found)"}");
    if (args.Length > 0 && !File.Exists(args[0]))
    {
        Console.Error.WriteLine($"Target not found: {args[0]}");
        return 1;
    }
    if (ml64 is null && ml is null)
    {
        Console.WriteLine("No assembler found; skipping self-test (the UI reports this case gracefully).");
        return args.Length == 0 ? 0 : 1;
    }
    int failures = 0;
    if (ml64 is not null)
    {
        failures += ExpectPass("x64 clean", CleanAsm(x64: true), x64: true);
        failures += ExpectFail("x64 broken", BrokenAsm(x64: true), x64: true);
    }
    if (ml is not null)
    {
        failures += ExpectPass("x86 clean", CleanAsm(x64: false), x64: false);
        failures += ExpectFail("x86 broken", BrokenAsm(x64: false), x64: false);
    }

    if (args.Length > 0 && File.Exists(args[0]))
    {
        using var session = RipSession.Load(args[0]);
        ulong start = args.Length > 1 ? ParseHex(args[1]) : PickStart(session);
        var req = new RipRequest { StartVa = start, Identifier = "Keygen", MaxInstructions = 5000 };
        for (int i = 2; i < args.Length; i++) req.Endpoints.Add(new Endpoint(ParseHex(args[i])));
        var rip = session.Trace(req);
        var r = session.CheckReassembly(rip);
        if (!r.Success) failures++;
        Console.WriteLine();
        Console.WriteLine($"Real rip of {Path.GetFileName(args[0])} @ 0x{start:X} " +
            $"({session.KindName}, {rip.InstructionCount} instr):");
        Console.WriteLine($"  {(r.Success ? "PASS" : "FAIL")}  exit {r.ExitCode}  " +
            $"{r.ErrorCount} error(s), {r.WarningCount} warning(s)");
        foreach (var d in r.Diagnostics.Take(10))
            Console.WriteLine($"    {d.Severity} line {d.Line}: {d.Code} {d.Message}");
        if (r.Diagnostics.Count > 10) Console.WriteLine($"    … {r.Diagnostics.Count - 10} more");
    }

    Console.WriteLine();
    Console.WriteLine(failures == 0 ? "Reassembly self-test OK." : $"{failures} self-test(s) failed.");
    return failures == 0 ? 0 : 1;
}

static int ExpectPass(string name, string asm, bool x64)
{
    var r = Reassembler.Check(asm, x64);
    bool ok = r.AssemblerFound && r.Success;
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: success={r.Success} exit={r.ExitCode} errors={r.ErrorCount}");
    if (!ok) foreach (var d in r.Diagnostics) Console.WriteLine($"        {d.Code} line {d.Line}: {d.Message}");
    return ok ? 0 : 1;
}

static int ExpectFail(string name, string asm, bool x64)
{
    var r = Reassembler.Check(asm, x64);
    var first = r.Diagnostics.FirstOrDefault(d => d.Severity == AsmSeverity.Error);
    bool ok = r.AssemblerFound && !r.Success && r.ErrorCount > 0; // must detect AND parse the error
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: caught {r.ErrorCount} error(s)" +
        (first is not null ? $" (e.g. {first.Code} line {first.Line})" : ""));
    return ok ? 0 : 1;
}

static string CleanAsm(bool x64) => x64
    ? ".code\nfoo proc\n    xor rax, rax\n    ret\nfoo endp\nend\n"
    : ".386\n.model flat, stdcall\noption casemap:none\n.code\nfoo proc\n    xor eax, eax\n    ret\nfoo endp\nend\n";

static string BrokenAsm(bool x64) => x64
    ? ".code\nfoo proc\n    mov rax, rax, rax\n    ret\nfoo endp\nend\n"
    : ".386\n.model flat, stdcall\noption casemap:none\n.code\nfoo proc\n    mov eax, eax, eax\n    ret\nfoo endp\nend\n";

// --roundtrip [file] [startHex]  Re-encode each ripped instruction and compare to the original
//   bytes. With no file, runs the matrix (entry-point rips of the four System32/SysWOW64 targets).
static int RunRoundTrip(string[] args)
{
    Console.WriteLine("== Round-trip byte-identity (decode -> re-encode -> compare) ==");
    int fails = 0;

    void Run(string label, string path, ulong? requestedStart = null)
    {
        if (!File.Exists(path)) { Console.WriteLine($"  {label,-8} (missing)"); return; }
        using var s = RipSession.Load(path);
        ulong start = requestedStart ?? PickStart(s);
        var rip = s.Trace(new RipRequest { StartVa = start, Identifier = "Keygen", MaxInstructions = 5000 });
        var r = s.VerifyRoundTrip(rip);
        Console.WriteLine($"  {label,-8} {r.Identical,5}/{r.Total,-5} byte-identical ({r.Percent,5:N1}%), {r.Mismatches.Count} mismatch(es)");
        foreach (var m in r.Mismatches.Take(4))
            Console.WriteLine($"        0x{m.Va:X}: {(m.Error is not null ? "encode error: " + m.Error : $"orig {m.Original} vs reenc {m.Reencoded}")}");
        if (r.Mismatches.Any(m => m.Error is not null)) fails++; // encode failures are real problems
    }

    if (args.Length > 0)
    {
        if (!File.Exists(args[0]))
        {
            Console.Error.WriteLine($"Target not found: {args[0]}");
            return 1;
        }
        Run(Path.GetFileName(args[0]), args[0], args.Length > 1 ? ParseHex(args[1]) : null);
    }
    else
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Run("x64 EXE", $@"{win}\System32\notepad.exe");
        Run("x86 EXE", $@"{win}\SysWOW64\notepad.exe");
        Run("x64 DLL", $@"{win}\System32\version.dll");
        Run("x86 DLL", $@"{win}\SysWOW64\version.dll");
    }

    Console.WriteLine();
    Console.WriteLine(fails == 0 ? "Round-trip OK (no encode failures)." : $"{fails} target(s) had encode failures.");
    return fails == 0 ? 0 : 1;
}

// --mem [file]  Show that loading a file adds ~nothing to the managed heap (it's mapped).
static int RunMemTest(string[] args)
{
    string target = args.Length > 0 ? args[0]
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shell32.dll");
    if (!File.Exists(target))
    {
        Console.Error.WriteLine($"Target not found: {target}");
        return args.Length > 0 ? 1 : 0;
    }

    long fileSize = new FileInfo(target).Length;
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    long before = GC.GetTotalMemory(true);
    using var s = RipSession.Load(target); // private file-backed snapshot, no rip
    long afterLoad = GC.GetTotalMemory(true);
    GC.KeepAlive(s);

    Console.WriteLine($"== Managed heap after load (no rip): {Path.GetFileName(target)} ==");
    Console.WriteLine($"  file size          : {fileSize,12:N0} bytes ({fileSize / 1024.0 / 1024:N1} MB)");
    Console.WriteLine($"  managed heap delta : {afterLoad - before,12:N0} bytes ({(afterLoad - before) / 1024.0:N1} KB)");
    Console.WriteLine("  (a private file-backed snapshot is mapped; the file is not copied into the managed heap)");
    return 0;
}

// --stop  Verify the trace honours cancellation (pre-cancelled token -> partial + warning),
//         and that an uncapped trace runs to completion when not cancelled.
static int RunStopTest()
{
    string np = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
    Console.WriteLine($"== Stop / cancellation: {Path.GetFileName(np)} ==");
    if (!File.Exists(np)) { Console.WriteLine("target not found; skipping"); return 0; }

    using var s = RipSession.Load(np);
    ulong start = PickStart(s);
    int fails = 0;
    void Check(string name, bool ok) { Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}"); if (!ok) fails++; }

    using var cts = new System.Threading.CancellationTokenSource();
    cts.Cancel(); // pre-cancelled: the loop should break on the first check
    var stopped = s.Trace(new RipRequest { StartVa = start, Identifier = "Keygen", MaxInstructions = 0 }, cts.Token);
    Check($"cancelled trace is partial ({stopped.InstructionCount} instr)", stopped.InstructionCount < 100);
    Check("cancelled trace warns 'stopped'", stopped.Warnings.Any(w => w.Contains("stopped")));

    var full = s.Trace(new RipRequest { StartVa = start, Identifier = "Keygen", MaxInstructions = 0 });
    Check($"uncapped trace completes ({full.InstructionCount} instr, no cap warning)",
        full.InstructionCount > stopped.InstructionCount && !full.Warnings.Any(w => w.Contains("cap")));

    Console.WriteLine();
    Console.WriteLine(fails == 0 ? "Stop/cancellation OK." : $"{fails} check(s) failed.");
    return fails == 0 ? 0 : 1;
}

// --ident  Verify MASM identifier sanitisation (unit + end-to-end reassembly).
static int RunIdentTest()
{
    Console.WriteLine("== Identifier sanitisation ==");
    int fails = 0;
    void Eq(string input, string expected)
    {
        string got = RipEngine.MasmIdentifier(input);
        bool ok = got == expected;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] \"{input}\" -> \"{got}\"" + (ok ? "" : $" (want \"{expected}\")"));
        if (!ok) fails++;
    }
    Eq("Keygen", "Keygen");
    Eq("my func!", "my_func_");
    Eq("123go", "_123go");
    Eq("", "Keygen");
    Eq("   ", "Keygen");
    Eq("a.b-c", "a_b_c");
    Eq("café", "caf_");
    Eq("eax", "_eax");
    Eq("public", "_public");

    // End-to-end against a real image.
    string np = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
    if (File.Exists(np))
    {
        using var s = RipSession.Load(np);

        // C-array name must be ASCII even for a Unicode identifier.
        var ripU = s.Trace(new RipRequest { StartVa = PickStart(s), Identifier = "café", MaxInstructions = 500 });
        string cu = s.ExportCArray(ripU);
        bool asciiName = cu.Contains("unsigned char rip_caf_[");
        bool allAscii = cu.All(ch => ch <= 0x7F);
        Console.WriteLine($"  [{(asciiName ? "PASS" : "FAIL")}] C array name: \"café\" -> rip_caf_");
        Console.WriteLine($"  [{(allAscii ? "PASS" : "FAIL")}] C array is pure ASCII");
        if (!asciiName) fails++;
        if (!allAscii) fails++;

        // MASM label/public match + reassembles (needs an assembler).
        if (Reassembler.FindAssembler(x64: true) is not null)
        {
            var rip = s.Trace(new RipRequest { StartVa = PickStart(s), Identifier = "rip me!", MaxInstructions = 3000 });
            string asm = s.ExportAsm(rip);
            bool labelled = asm.Contains("public rip_me_") && asm.Contains("rip_me_:");
            var r = s.CheckReassembly(rip);
            Console.WriteLine($"  [{(labelled ? "PASS" : "FAIL")}] \"rip me!\" -> public + label \"rip_me_\"");
            Console.WriteLine($"  [{(r.Success ? "PASS" : "FAIL")}] nasty-identifier rip reassembles (exit {r.ExitCode}, {r.ErrorCount} err)");
            if (!r.Success)
            {
                if (r.AsmPath is not null) Console.WriteLine($"        asm kept at {r.AsmPath}");
                foreach (var diagnostic in r.Diagnostics.Take(8))
                    Console.WriteLine($"        {diagnostic.Code} line {diagnostic.Line}: {diagnostic.Message}");
            }
            if (!labelled) fails++;
            if (!r.Success) fails++;
        }
        else Console.WriteLine("  (ml64 unavailable; skipped MASM reassembly)");
    }
    else Console.WriteLine("  (notepad unavailable; skipped end-to-end)");

    Console.WriteLine();
    Console.WriteLine(fails == 0 ? "Identifier sanitisation OK." : $"{fails} check(s) failed.");
    return fails == 0 ? 0 : 1;
}

// --bytes [file] [startHex]  Verify the C-array / raw byte export.
static int RunBytesTest(string[] args)
{
    string target = args.Length > 0 ? args[0]
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
    Console.WriteLine($"== Byte export: {target} ==");
    if (!File.Exists(target))
    {
        Console.Error.WriteLine($"Target not found: {target}");
        return args.Length > 0 ? 1 : 0;
    }

    using var session = RipSession.Load(target);
    ulong start = args.Length > 1 ? ParseHex(args[1]) : PickStart(session);
    var rip = session.Trace(new RipRequest { StartVa = start, Identifier = "Keygen", MaxInstructions = 5000 });

    byte[] raw = session.ExportBytes(rip);
    string carray = session.ExportCArray(rip);
    int expectedLen = rip.Instructions.Sum(i => i.Length); // Length is free; Bytes re-reads the image
    int entry = ByteExporter.EntryOffset(rip);
    var startInsn = rip.Instructions.First(i => i.Va == rip.StartVa);

    // Parse the 0xXX bytes back out of the array initializer only (between { and };), so the
    // 0x... addresses in the header comments and the #define don't count.
    int declaration = carray.IndexOf("\nunsigned char ", StringComparison.Ordinal);
    int open = declaration < 0 ? -1 : carray.IndexOf('{', declaration);
    int close = open < 0 ? -1 : carray.IndexOf("};", open, StringComparison.Ordinal);
    string body = open >= 0 && close > open ? carray[(open + 1)..close] : "";
    var parsed = System.Text.RegularExpressions.Regex.Matches(body, "0x([0-9A-Fa-f]{2})")
        .Select(m => Convert.ToByte(m.Groups[1].Value, 16)).ToArray();

    int fails = 0;
    void Check(string name, bool ok) { Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}"); if (!ok) fails++; }
    Check($"raw length == sum of instr bytes ({raw.Length})", raw.Length == expectedLen);
    Check("first instr bytes at offset 0",
        raw.Take(rip.Instructions[0].Bytes.Length).SequenceEqual(rip.Instructions[0].Bytes));
    Check($"start instr ({startInsn.Bytes.Length}B) at entry offset 0x{entry:X}",
        entry + startInsn.Bytes.Length <= raw.Length &&
        raw.Skip(entry).Take(startInsn.Bytes.Length).SequenceEqual(startInsn.Bytes));
    Check($"C array round-trips ({parsed.Length} bytes parsed)", parsed.SequenceEqual(raw));

    Console.WriteLine();
    Console.WriteLine(fails == 0 ? "Byte export OK." : $"{fails} check(s) failed.");
    return fails == 0 ? 0 : 1;
}

// --proj  Round-trip a project through save+load and check every field survives.
static int RunProjectTest()
{
    Console.WriteLine("== Project save/load round-trip ==");
    var p = new RipProject
    {
        SourcePath = @"C:\dummy\target.exe",
        Start = "425FF0",
        Identifier = "MyKeygen",
        AddrMode = "Rva",
        CallMode = "Selected",
        MaxInstructions = 0,
        Endpoints = ["467AB4", "401000"],
        StopAfter = ["408000", "409000"],
        FollowedCallSites = ["406ADF", "40B031"],
        DataKinds =
        [
            new DataKindOverride { Va = "428000", Kind = DataRefKind.String },
            new DataKindOverride { Va = "428080", Kind = DataRefKind.WideString },
            new DataKindOverride { Va = "428100", Kind = DataRefKind.Qword },
        ],
        Renames =
        [
            new SymbolRename { Va = "467AB4", Name = "wsprintfA" },
            new SymbolRename { Va = "401000", Name = "MyHelper" },
        ],
    };

    string tmp = Path.Combine(Path.GetTempPath(), "rip_proj_" + Guid.NewGuid().ToString("N")[..8] + ".rsproj");
    int fails = 0;
    void Check(string name, bool ok) { Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}"); if (!ok) fails++; }
    try
    {
        RipProjectStore.Save(tmp, p);
        var q = RipProjectStore.Load(tmp);

        Check("SourcePath", q.SourcePath == p.SourcePath);
        Check("Start", q.Start == p.Start);
        Check("Identifier", q.Identifier == p.Identifier);
        Check("AddrMode", q.AddrMode == p.AddrMode);
        Check("CallMode", q.CallMode == p.CallMode);
        Check("MaxInstructions", q.MaxInstructions == p.MaxInstructions);
        Check("Endpoints", q.Endpoints.SequenceEqual(p.Endpoints));
        Check("StopAfter", q.StopAfter.SequenceEqual(p.StopAfter));
        Check("FollowedCallSites", q.FollowedCallSites.SequenceEqual(p.FollowedCallSites));
        Check("DataKinds", q.DataKinds.Count == p.DataKinds.Count &&
            q.DataKinds.Zip(p.DataKinds).All(t => t.First.Va == t.Second.Va && t.First.Kind == t.Second.Kind));
        Check("Renames", q.Renames.Count == p.Renames.Count &&
            q.Renames.Zip(p.Renames).All(t => t.First.Va == t.Second.Va && t.First.Name == t.Second.Name));

        Console.WriteLine();
        Console.WriteLine($"--- {tmp} ---");
        Console.WriteLine(File.ReadAllText(tmp));
    }
    finally
    {
        try { File.Delete(tmp); } catch { /* cleanup is best-effort */ }
    }

    Console.WriteLine(fails == 0 ? "Project round-trip OK." : $"{fails} field(s) failed.");
    return fails == 0 ? 0 : 1;
}

// Start at the entry point when present; DLLs without one start at the first
// executable section so the matrix still has something to rip.
static ulong PickStart(RipSession s)
{
    if (s.HasEntryPoint) return s.EntryPointVa;
    foreach (var sec in s.Pe.Sections)
        if (sec.IsExecutable)
            return s.Pe.RvaToVa(sec.VirtualAddress);
    return s.EntryPointVa;
}

static ulong ParseHex(string t)
{
    t = t.Trim();
    if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
    else if (t.EndsWith("h", StringComparison.OrdinalIgnoreCase)) t = t[..^1];
    return ulong.Parse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
}
