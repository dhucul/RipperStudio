using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace RipperStudio.Core.Ripping;

/// <summary>Severity of a message emitted by the assembler.</summary>
public enum AsmSeverity { Error, Warning }

/// <summary>One MASM diagnostic line parsed out of the assembler's output.</summary>
public sealed record AsmDiagnostic(int Line, AsmSeverity Severity, string Code, string Message);

/// <summary>Outcome of assembling a generated <c>.asm</c> with MASM (ml / ml64).</summary>
public sealed class ReassemblyResult
{
    /// <summary>An assembler executable was located and run.</summary>
    public bool AssemblerFound { get; init; }
    /// <summary>Full path to the ml/ml64 used (null when none was found).</summary>
    public string? AssemblerPath { get; init; }
    /// <summary>The assembler returned exit code 0 with no error diagnostics.</summary>
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public IReadOnlyList<AsmDiagnostic> Diagnostics { get; init; } = [];
    public int ErrorCount => Diagnostics.Count(d => d.Severity == AsmSeverity.Error);
    public int WarningCount => Diagnostics.Count(d => d.Severity == AsmSeverity.Warning);
    /// <summary>Raw combined stdout+stderr (or the reason no assembler ran).</summary>
    public string Output { get; init; } = "";
    /// <summary>The .asm file that was assembled, kept on disk for inspection.</summary>
    public string? AsmPath { get; init; }

    public static ReassemblyResult NotFound(string message) =>
        new() { AssemblerFound = false, Output = message };
}

/// <summary>
/// Validates the tool's core promise — that a rip is "standalone reassemblable MASM"
/// — by actually feeding the generated <c>.asm</c> to MASM (<c>ml64.exe</c> for 64-bit
/// rips, <c>ml.exe</c> for 32-bit) with <c>/c</c> (assemble only, no link) and reporting
/// any errors. A clean assemble proves the symbolication, externs and data dump are
/// internally consistent; failures pinpoint the line to fix (a misclassified data ref,
/// a branch target beyond the instruction cap, a missing externdef, …).
/// </summary>
public static class Reassembler
{
    /// <summary>Assemble <paramref name="asm"/> and report the result.</summary>
    /// <param name="x64">True to use ml64 (PE32+ rips), false for ml (PE32).</param>
    /// <param name="assemblerOverride">Explicit ml/ml64 path; when null it is auto-located.</param>
    public static ReassemblyResult Check(string asm, bool x64, string? assemblerOverride = null, int timeoutMs = 60000, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        string? ml = assemblerOverride ?? FindAssembler(x64);
        token.ThrowIfCancellationRequested();
        if (ml is null || !File.Exists(ml))
            return ReassemblyResult.NotFound(
                $"No {(x64 ? "ml64.exe" : "ml.exe")} found. Install the Visual Studio / Build Tools " +
                $"\"Desktop development with C++\" workload, or set the " +
                $"{(x64 ? "RIPPER_ML64" : "RIPPER_ML")} environment variable to the assembler's full path.");

        // Keep completed diagnostics in a dedicated directory. Each active check uses its
        // own directory and becomes eligible for retention only after the child is done.
        string cache = Path.Combine(Path.GetTempPath(), "RipperStudio", "AssemblyChecks");
        Directory.CreateDirectory(cache);
        PruneOldAsmDirs(cache, keep: 5);
        string dir = Path.Combine(cache, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string asmPath = Path.Combine(dir, "rip.asm");
        string objPath = Path.Combine(dir, "rip.obj");
        File.WriteAllText(asmPath, asm, Encoding.ASCII); // the export is ASCII, as are ml messages

        // ml /c assembles without linking; /coff gives flat-model 32-bit a usable object.
        var psi = new ProcessStartInfo(ml)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dir,
        };
        psi.ArgumentList.Add("/nologo");
        psi.ArgumentList.Add("/c");
        if (!x64) psi.ArgumentList.Add("/coff");
        psi.ArgumentList.Add("/Fo" + objPath);
        psi.ArgumentList.Add(asmPath);

        var outSb = new StringBuilder();
        var errSb = new StringBuilder();
        int exit;
        try
        {
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, ev) => { if (ev.Data is not null) outSb.AppendLine(ev.Data); };
            p.ErrorDataReceived += (_, ev) => { if (ev.Data is not null) errSb.AppendLine(ev.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            var elapsed = Stopwatch.StartNew();
            while (!p.WaitForExit(100))
            {
                if (!token.IsCancellationRequested && elapsed.ElapsedMilliseconds < timeoutMs) continue;
                p.Kill(entireProcessTree: true);
                p.WaitForExit(); // drain output only after the child has exited
                return new ReassemblyResult
                {
                    AssemblerFound = true, AssemblerPath = ml, AsmPath = asmPath,
                    Success = false, ExitCode = -1,
                    Output = token.IsCancellationRequested ? "Assembler cancelled." : "Assembler timed out.",
                };
            }
            p.WaitForExit(); // let the async output handlers drain
            exit = p.ExitCode;
        }
        catch (Exception ex)
        {
            return new ReassemblyResult
            {
                AssemblerFound = true, AssemblerPath = ml, AsmPath = asmPath,
                Success = false, ExitCode = -1, Output = "Failed to run assembler: " + ex.Message,
            };
        }

        finally
        {
            try
            {
                File.Delete(objPath);
                File.WriteAllText(Path.Combine(dir, "completed"), "");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        string combined = outSb.ToString() + errSb.ToString();
        var diags = ParseDiagnostics(combined);
        bool ok = exit == 0 && diags.All(d => d.Severity != AsmSeverity.Error);

        return new ReassemblyResult
        {
            AssemblerFound = true, AssemblerPath = ml, AsmPath = asmPath,
            Success = ok, ExitCode = exit, Diagnostics = diags, Output = combined,
        };
    }

    /// <summary>Delete all but the newest <paramref name="keep"/> kept-.asm directories left by
    /// previous runs. Best-effort: a directory currently open elsewhere is simply skipped.</summary>
    private static void PruneOldAsmDirs(string cache, int keep)
    {
        try
        {
            var completed = new DirectoryInfo(cache).EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    && Guid.TryParseExact(d.Name, "N", out _)
                    && File.Exists(Path.Combine(d.FullName, "completed")))
                .OrderByDescending(d => File.GetLastWriteTimeUtc(Path.Combine(d.FullName, "completed")))
                .Skip(keep);
            foreach (var directory in completed)
            {
                try
                {
                    File.Delete(Path.Combine(directory.FullName, "rip.asm"));
                    File.Delete(Path.Combine(directory.FullName, "completed"));
                    directory.Delete(recursive: false);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Locate ml64.exe (x64) / ml.exe (x86): env override, then PATH, then the latest VS install.</summary>
    public static string? FindAssembler(bool x64)
    {
        string exeName = x64 ? "ml64.exe" : "ml.exe";

        string? env = Environment.GetEnvironmentVariable(x64 ? "RIPPER_ML64" : "RIPPER_ML");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;

        string? onPath = SearchPath(exeName);
        if (onPath is not null) return onPath;

        string wantTarget = x64 ? @"\x64\" : @"\x86\";
        foreach (string install in VsInstallPaths())
        {
            string toolsRoot = Path.Combine(install, "VC", "Tools", "MSVC");
            if (!Directory.Exists(toolsRoot)) continue;
            foreach (string ver in Directory.EnumerateDirectories(toolsRoot)
                         .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) // newest toolset first
            {
                var matches = SafeEnumerate(Path.Combine(ver, "bin"), exeName).ToList();
                if (matches.Count == 0) continue;
                // The binary is the same wherever it lives; prefer the natural x64-host / matching-target
                // copy so the path we surface isn't a confusing cross-tools folder (e.g. ...\arm64\ml64.exe).
                return matches
                    .OrderByDescending(m => m.Contains(@"\Hostx64\", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(m => m.Contains(wantTarget, StringComparison.OrdinalIgnoreCase))
                    .First();
            }
        }
        return null;
    }

    private static IEnumerable<string> SafeEnumerate(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return [];
        // Materialise inside the try: Directory.EnumerateFiles is lazy and can otherwise
        // throw later at the caller's ToList(), outside this guard.
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories).ToArray(); }
        catch { return []; }
    }

    private static string? SearchPath(string exeName)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed PATH entry */ }
        }
        return null;
    }

    /// <summary>All Visual Studio / Build Tools install paths reported by vswhere, if present.</summary>
    private static IEnumerable<string> VsInstallPaths()
    {
        string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)")
                      ?? @"C:\Program Files (x86)";
        string vswhere = Path.Combine(pf86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return [];

        var psi = new ProcessStartInfo(vswhere)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-products", "*", "-prerelease", "-property", "installationPath", "-utf8" })
            psi.ArgumentList.Add(a);

        try
        {
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
            if (!p.Start()) return [];
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(10000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                try { p.WaitForExit(5000); } catch { /* process may still be stuck */ }
                return [];
            }
            p.WaitForExit(); // drain async handlers
            if (p.ExitCode != 0) return [];
            return stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                         .Select(l => l.Trim())
                         .Where(l => l.Length > 0)
                         .ToList();
        }
        catch { return []; }
    }

    // ml emits e.g.  rip.asm(42) : error A2008: syntax error : foo
    //                rip.asm(7)  : warning A4011: multiple initialization ...
    private static readonly Regex DiagRx = new(
        @"\((?<line>\d+)\)\s*:\s*(?:fatal\s+)?(?<sev>error|warning)\s+(?<code>[A-Za-z]\d+)\s*:\s*(?<msg>.*)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static List<AsmDiagnostic> ParseDiagnostics(string output)
    {
        var list = new List<AsmDiagnostic>();
        foreach (string raw in output.Split('\n'))
        {
            Match m = DiagRx.Match(raw.TrimEnd());
            if (!m.Success) continue;
            var sev = m.Groups["sev"].Value.Equals("warning", StringComparison.OrdinalIgnoreCase)
                ? AsmSeverity.Warning : AsmSeverity.Error;
            // The \d+ capture is unbounded and this parses assembler output over an .asm that
            // embeds strings lifted from the target binary, so don't let a long digit run throw.
            if (!int.TryParse(m.Groups["line"].Value, out int lineNo)) lineNo = 0;
            list.Add(new AsmDiagnostic(
                lineNo,
                sev,
                m.Groups["code"].Value.ToUpperInvariant(),
                m.Groups["msg"].Value.Trim()));
        }
        return list;
    }
}
