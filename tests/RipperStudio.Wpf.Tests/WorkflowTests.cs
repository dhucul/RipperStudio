using System.IO;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using RipperStudio.Core.Ripping;
using RipperStudio.Core.Tests;
using RipperStudio.Wpf;
using Xunit;

namespace RipperStudio.Wpf.Tests;

public sealed class WorkflowTests
{
    private const ulong Start = SyntheticPe.ImageBase + 0x1000;

    [Fact]
    public Task LoadingAnotherFileClearsCallRowsAndEntrylessStart() => OnDispatcher(async () =>
    {
        using var first = SyntheticPe.Create([0xE8, 1, 0, 0, 0, 0xC3, 0xC3], declaredRawSize: 7);
        using var second = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        byte[] entryless = second.Pe.ReadBytes(0, second.Pe.Length);
        Array.Clear(entryless, 0x98 + 16, 4);
        File.WriteAllBytes(second.SourcePath, entryless);
        var window = new MainWindow();
        try
        {
            var session = Install(window, first.SourcePath);
            Invoke(window, "ProcessTraceResult", session.Trace(new() { StartVa = Start }), false);
            Assert.Single(Control<ListView>(window, "CallList").Items);
            Control<RadioButton>(window, "SelectedCallRadio").IsChecked = true; // queues a retrace
            Install(window, second.SourcePath);
            Assert.Empty(Control<ListView>(window, "CallList").Items);
            Assert.Empty(Control<TextBox>(window, "StartVaBox").Text);
            Assert.Empty(Field<HashSet<ulong>>(window, "_followedCallSites"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Null(Field<RipResult?>(window, "_rip")); // old queued callback cannot trace the new file
        }
        finally { await Close(window); }
    });

    [Fact]
    public Task TraceCompletionDoesNotEnableAnInFlightSaveOrCheck() => OnDispatcher(async () =>
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var window = new MainWindow();
        try
        {
            var session = Install(window, image.SourcePath);
            Invoke(window, "ProcessTraceResult", session.Trace(new() { StartVa = Start }), false);
            var operations = Field<OperationTracker>(window, "_operations");
            using var save = operations.TryBegin("FileWrite");
            using var check = operations.TryBegin("Reassembly");
            Invoke(window, "SetTracing", true);
            Invoke(window, "SetTracing", false);
            Assert.False(Control<Button>(window, "SaveButton").IsEnabled);
            Assert.False(Control<Button>(window, "ExportBytesButton").IsEnabled);
            Assert.False(Control<Button>(window, "SaveProjectButton").IsEnabled);
            Assert.False(Control<Button>(window, "CheckButton").IsEnabled);
            Assert.False(Control<Button>(window, "BrowseButton").IsEnabled);
            Assert.True(Control<Button>(window, "TraceButton").IsEnabled);
        }
        finally { await Close(window); }
    });

    [Fact]
    public Task ClosingKeepsSessionAliveUntilPendingSaveCompletes() => OnDispatcher(async () =>
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var window = new MainWindow();
        var session = Install(window, image.SourcePath);
        var operations = Field<OperationTracker>(window, "_operations");
        using var save = operations.TryBegin("FileWrite");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        Assert.False(closed.Task.IsCompleted);
        Assert.NotEmpty(session.Pe.ReadBytes(0, 2));
        Assert.Null(operations.TryBegin("Verify"));
        save!.Dispose();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<ObjectDisposedException>(() => session.Pe.ReadBytes(0, 2));
    });

    [Fact]
    public Task ProjectRestoreYieldsToDispatcherAndCanBeStopped() => OnDispatcher(async () =>
    {
        byte[] code = Enumerable.Repeat((byte)0x90, 1_000_000).ToArray();
        code[^1] = 0xC3;
        using var image = SyntheticPe.Create(code, virtualSize: (uint)code.Length, declaredRawSize: (uint)code.Length);
        var window = new MainWindow();
        try
        {
            var project = new RipProject { SourcePath = image.SourcePath, Start = Start.ToString("X"), MaxInstructions = 0 };
            var restore = (Task)Invoke(window, "ApplyProjectAsync", project, "restore.rsproj")!;
            Assert.False(restore.IsCompleted);
            while (!Field<bool>(window, "_tracing") && !restore.IsCompleted)
                await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.True(Control<Button>(window, "StopButton").IsEnabled);
            Invoke(window, "OnStopRip", window, new System.Windows.RoutedEventArgs());
            await restore.WaitAsync(TimeSpan.FromSeconds(10));
            var rip = Field<RipResult>(window, "_rip");
            Assert.Contains(rip.Warnings, w => w.Contains("stopped"));
            Assert.True(rip.InstructionCount < code.Length);
            Assert.False(Control<Button>(window, "StopButton").IsEnabled);
        }
        finally { await Close(window); }
    });

    [Fact]
    public Task ClosingDuringProjectLoadCannotInstallASessionAfterShutdown() => OnDispatcher(async () =>
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var window = new MainWindow();
        var project = new RipProject { SourcePath = image.SourcePath, Start = Start.ToString("X") };
        var restore = (Task)Invoke(window, "ApplyProjectAsync", project, "restore.rsproj")!;
        await Close(window);
        await restore.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(Field<RipSession?>(window, "_session"));
    });

    [Fact]
    public Task LiveResultsShowWarningsAndPreserveRequestedCallTicks() => OnDispatcher(async () =>
    {
        byte[] code = new byte[0x20];
        code[0] = 0xE8; code[1] = 0x0B; code[5] = 0xC3; code[0x10] = 0xC3;
        using var image = SyntheticPe.Create(code);
        var window = new MainWindow();
        try
        {
            var session = Install(window, image.SourcePath);
            Control<RadioButton>(window, "SelectedCallRadio").IsChecked = true;
            Field<HashSet<ulong>>(window, "_followedCallSites").Add(Start);
            var request = new RipRequest { StartVa = Start, CallMode = CallFollowMode.Selected, MaxInstructions = 1 };
            request.FollowedCallSites.Add(Start);
            Invoke(window, "ProcessTraceResult", session.Trace(request), false);
            var call = Assert.IsType<CallSiteVm>(Assert.Single(Control<ListView>(window, "CallList").Items));
            Assert.True(call.Followed);
            Assert.Contains("Instruction cap", Control<TextBox>(window, "MessageLog").Text);
        }
        finally { await Close(window); }
    });

    private static T Control<T>(MainWindow window, string name) => (T)window.FindName(name);
    private static T Field<T>(MainWindow window, string name) =>
        (T)typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
    private static object? Invoke(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, args);
    private static RipSession Install(MainWindow window, string path)
    {
        var session = RipSession.Load(path);
        Invoke(window, "ReplaceSession", session, path);
        return session;
    }
    private static Task Close(MainWindow window)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => completion.TrySetResult();
        window.Close();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Exercise real dispatcher continuations and controls without showing any desktop windows.
    private static Task OnDispatcher(Func<Task> test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.UnhandledException += (_, e) =>
            {
                e.Handled = true;
                completion.TrySetException(e.Exception);
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            };
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(); completion.TrySetResult(); }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
