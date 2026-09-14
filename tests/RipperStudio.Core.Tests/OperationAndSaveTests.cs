using System.Text;
using RipperStudio.Core.Ripping;

namespace RipperStudio.Core.Tests;

public sealed class OperationAndSaveTests
{
    [Fact]
    public async Task ShutdownRejectsNewWorkAndWaitsForAllExistingWork()
    {
        var operations = new OperationTracker();
        using var save = operations.TryBegin("FileWrite")!;
        using var trace = operations.TryBegin("Trace")!;
        Assert.Null(operations.TryBegin("FileWrite"));
        var drain = operations.StopAndDrain();
        Assert.False(drain.IsCompleted);
        Assert.Null(operations.TryBegin("Verify"));
        trace.Dispose();
        Assert.True(operations.IsBusy("FileWrite"));
        Assert.False(drain.IsCompleted);
        save.Dispose();
        await drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, operations.Count);
    }

    [Fact]
    public void FinishingATraceDoesNotReleaseTheSaveLease()
    {
        var operations = new OperationTracker();
        using var save = operations.TryBegin("FileWrite");
        using var trace = operations.TryBegin("Trace");
        trace!.Dispose();
        Assert.Null(operations.TryBegin("FileWrite"));
        save!.Dispose();
        using var next = operations.TryBegin("FileWrite");
        Assert.NotNull(next);
    }

    [Fact]
    public void FailedWritePreservesPreviousFileAndCleansUpTemporaryOutput()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ripper-save-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "saved.asm");
        try
        {
            File.WriteAllText(path, "previous");
            Assert.Throws<IOException>(() => AtomicFile.Write(path, stream =>
            {
                stream.Write(Encoding.ASCII.GetBytes("partial"));
                throw new IOException("simulated disk failure");
            }));
            Assert.Equal("previous", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(dir));
            AtomicFile.WriteAllText(path, "complete");
            Assert.Equal("complete", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
