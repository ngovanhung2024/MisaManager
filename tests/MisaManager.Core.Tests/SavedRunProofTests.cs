using MisaManager.Core.Tests.TestData;

namespace MisaManager.Core.Tests;

/// <summary>
/// Perf report 0.2.266: before every invoice the runner proved the previous save again by reading the whole sales
/// register (4–6 s per invoice, growing as the register grows). A save this runner confirmed itself in the same MISA
/// window already closed its editor with fresh proof; only a save it did not see (restart, other window) is proven again.
/// </summary>
public sealed class SavedRunProofTests : IDisposable
{
    private const string PrepareNext = "prepare_next";
    private readonly TempDirectory directory = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => directory.Dispose();

    private async Task<InvoiceDocument> InvoiceAsync(string number, string invoiceId)
    {
        var path = directory.WriteText($"hoa-don-{number}.xlsx", "source " + number);
        var invoice = new InvoiceBuilder().WithNumber(number).Build();
        var source = invoice.Source;
        invoice = invoice with { InvoiceId = invoiceId, Source = new SourceReference(path, await FileDigest.Sha256Async(path, Token),
            source.Worksheet, source.FirstRow, source.LastRow) };
        return invoice with { Fingerprint = InvoiceFingerprint.Compute(invoice) };
    }

    private WorkflowRunner Runner(Native native)
        => new(native, new JsonStateStore(directory.Combine("state")), new RunEventStore(directory.Combine("logs")));

    [Fact]
    public async Task ASaveThisRunnerConfirmedIsNotProvenAgainBeforeTheNextInvoice()
    {
        var native = new Native();
        var runner = Runner(native);

        var first = await runner.RunLiveAsync(await InvoiceAsync("1001", "aaaaaaaaaaaaaaaaaaaaaaa1"), "company", "window", Token);
        var second = await runner.RunLiveAsync(await InvoiceAsync("1002", "aaaaaaaaaaaaaaaaaaaaaaa2"), "company", "window", Token);

        Assert.Equal(("saved", "saved"), (first.Outcome, second.Outcome));
        Assert.DoesNotContain(PrepareNext, native.Checkpoints);
        Assert.Equal(2, native.Checkpoints.Count(checkpoint => checkpoint == "save"));
    }

    [Fact]
    public async Task ASaveFromBeforeARestartIsStillProvenBeforeTheNextInvoice()
    {
        var native = new Native();
        var first = await Runner(native).RunLiveAsync(await InvoiceAsync("1001", "aaaaaaaaaaaaaaaaaaaaaaa1"), "company", "window", Token);
        var restarted = Runner(native);
        await restarted.InitializeAsync(Token);

        var second = await restarted.RunLiveAsync(await InvoiceAsync("1002", "aaaaaaaaaaaaaaaaaaaaaaa2"), "company", "window", Token);

        Assert.Equal(("saved", "saved"), (first.Outcome, second.Outcome));
        Assert.Single(native.Checkpoints, checkpoint => checkpoint == PrepareNext);
    }

    [Fact]
    public async Task ASaveInAnotherMisaWindowIsStillProvenBeforeTheNextInvoice()
    {
        var native = new Native();
        var runner = Runner(native);

        await runner.RunLiveAsync(await InvoiceAsync("1001", "aaaaaaaaaaaaaaaaaaaaaaa1"), "company", "old-window", Token);
        var second = await runner.RunLiveAsync(await InvoiceAsync("1002", "aaaaaaaaaaaaaaaaaaaaaaa2"), "company", "new-window", Token);

        Assert.Equal("saved", second.Outcome);
        Assert.Single(native.Checkpoints, checkpoint => checkpoint == PrepareNext);
    }

    /// <summary>Confirms every transition; a real gateway confirms Save only with the editor closed and the save proven.</summary>
    private sealed class Native : IWorkflowNativeGateway
    {
        public List<string> Checkpoints { get; } = [];

        public Task<WorkflowObservation> ExecuteAsync(WorkflowContext context, WorkflowTransition transition,
            Func<WorkflowProgress, CancellationToken, Task> progress, CancellationToken token)
        {
            Checkpoints.Add(transition.Checkpoint);
            return Task.FromResult(new WorkflowObservation(true, transition.To, "frame", "ok"));
        }

        public Task<WorkflowObservation> ObserveAsync(WorkflowContext context, CancellationToken token)
            => Task.FromResult(new WorkflowObservation(true, context.Snapshot.Status, "frame", "ok"));

        public Task<ReconciliationResult> ReconcileAsync(WorkflowContext context, CancellationToken token)
            => Task.FromResult(new ReconciliationResult(context.Invoice.InvoiceId, context.Invoice.Revision, DateTimeOffset.UtcNow,
                [new ValueComparison("grand_total", "1", "1", true, "fake")], context.Invoice.Source.Sha256));
    }
}
