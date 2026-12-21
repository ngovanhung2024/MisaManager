using System.Text.Json;

namespace MisaManager.Core;

public sealed record WorkflowContext(
    InvoiceDocument Invoice,
    WorkflowSnapshot Snapshot,
    string CompanyIdentity,
    string WindowIdentity,
    bool LiveValidation = false,
    System.Collections.Immutable.ImmutableDictionary<string, string>? NativeValues = null,
    string ProfileRevision = "",
    IReadOnlyList<ReconciliationAttempt>? Reconciliations = null,
    bool AllowKgToTon = false,
    bool LiveMode = false,
    WorkflowExecutionMode ExecutionMode = WorkflowExecutionMode.Interactive,
    bool SessionDetached = false);

public sealed record ReconciliationAttempt(DateTimeOffset OccurredAt, string Phase,
    ReconciliationResult? Result, string? Error = null);

public sealed record WorkflowProgress(string Key, string Value, string NativeFrame, int? ActiveLine = null,
    IReadOnlyDictionary<string, string>? Values = null);

public sealed record WorkflowTransition(
    WorkflowStatus From,
    WorkflowStatus To,
    string Checkpoint,
    string ExpectedNativeState,
    string Action,
    string Verification,
    TimeSpan Timeout);

public interface IWorkflowNativeGateway
{
    Task<WorkflowObservation> ObserveAsync(WorkflowContext context, CancellationToken cancellationToken);
    Task<WorkflowObservation> ExecuteAsync(WorkflowContext context, WorkflowTransition transition,
        Func<WorkflowProgress, CancellationToken, Task> progress, CancellationToken cancellationToken);
    Task<ReconciliationResult> ReconcileAsync(WorkflowContext context, CancellationToken cancellationToken);
}

public sealed record WorkflowObservation(
    bool Confirmed,
    WorkflowStatus Status,
    string NativeFrame,
    string Message,
    InputDisposition InputDisposition = InputDisposition.NotSent,
    bool InputMayHaveBeenSent = false,
    string? ErrorCode = null, string? ErrorChain = null,
    ReconciliationResult? Comparison = null,
    // Null means unknown: fall back to InputMayHaveBeenSent. Tab selection alone is not value input.
    bool? ValueInputMayHaveBeenSent = null);

/// <summary>
/// "Dừng ngay": the native gateway checks it between whole actions (a typed and committed field, a click,
/// a tab switch), never in the middle of one, so a stop never leaves input half-sent.
/// </summary>
public sealed class WorkflowStopSignal
{
    private volatile bool requested;
    public bool IsRequested => requested;
    public void Request() => requested = true;
    public void Reset() => requested = false;
}

public sealed record WorkflowBatchResult(WorkflowContext Context, int AttemptedSteps, int CompletedSteps,
    string StopReason, bool InputMayHaveBeenSent, InputDisposition InputDisposition,
    string? Error = null);

public sealed class WorkflowPolicy
{
    private static readonly IReadOnlyList<WorkflowTransition> Transitions =
    [
        new(WorkflowStatus.Ready, WorkflowStatus.PreflightPassed, "preflight", "No active run; source revision matches.", "validate", "Typed invoice has no blocking issue.", TimeSpan.FromSeconds(10)),
        new(WorkflowStatus.PreflightPassed, WorkflowStatus.SalesSurface, "sales_surface", "Selected MISA sales surface is bound.", "bind_sales", "Native window identity is read back.", TimeSpan.FromSeconds(30)),
        // These transitions include identity checks, native input and several
        // readbacks. Their total budget must exceed one bounded provider call.
        new(WorkflowStatus.SalesSurface, WorkflowStatus.VoucherCreated, "voucher", "Blank voucher editor is visible.", "open_voucher", "Voucher editor identity is read back.", TimeSpan.FromSeconds(120)),
        new(WorkflowStatus.VoucherCreated, WorkflowStatus.CustomerVerified, "customer", "Customer editor contains the selected exact customer.", "select_customer", "Exact code/name/tax identity is read back.", TimeSpan.FromSeconds(120)),
        new(WorkflowStatus.CustomerVerified, WorkflowStatus.DatesVerified, "dates", "Three explicit dates are present.", "set_dates", "Each date is read back from a fresh frame.", TimeSpan.FromSeconds(120)),
        new(WorkflowStatus.DatesVerified, WorkflowStatus.InvoiceVerified, "invoice", "Invoice metadata editor is visible.", "set_invoice", "Series/number/type/currency/payment are read back.", TimeSpan.FromSeconds(120)),
        // R20 may recreate the Infragistics row and value-list providers for
        // every line/unit update. Four-line invoices can therefore need more
        // than the old three-minute transition budget even when every native
        // call is progressing normally.
        new(WorkflowStatus.InvoiceVerified, WorkflowStatus.ItemsVerified, "items", "Item grid is bound to the selected tab and row identities.", "set_items", "Every line and row identity is read back.", TimeSpan.FromMinutes(10)),
        new(WorkflowStatus.ItemsVerified, WorkflowStatus.TotalsVerified, "totals", "Totals section is visible.", "verify_totals", "Line and invoice totals match source values.", TimeSpan.FromSeconds(120)),
        new(WorkflowStatus.TotalsVerified, WorkflowStatus.AwaitingSave, "awaiting_save", "Voucher remains open and unsaved.", "stop_before_save", "User sees explicit AwaitingSave state.", TimeSpan.FromSeconds(120))
    ];

    public WorkflowTransition Next(WorkflowStatus status)
        => Transitions.SingleOrDefault(item => item.From == status)
            ?? throw new InvalidOperationException($"Không có transition workflow từ {status}.");

    public IReadOnlyList<WorkflowTransition> All => Transitions;
}

public sealed class WorkflowRunner(IWorkflowNativeGateway native, IStateStore stateStore, RunEventStore? eventStore = null)
{
    private readonly WorkflowPolicy policy = new();
    private readonly RunEventStore runEvents = eventStore ?? new RunEventStore();
    private readonly object gate = new();
    private readonly SemaphoreSlim transitionGate = new(1, 1);
    private CancellationTokenSource? cancellation;
    private CancellationTokenSource? activeOperation;
    /// <summary>Most recent live run result; the UI reads <see cref="LiveRunResult.AutoRerunSafe"/> from it.</summary>
    public LiveRunResult? LastLiveRun { get; private set; }
    private bool pauseRequested;
    private bool cancelRequested;
    private bool initialized;
    private WorkflowContext? context;

    public WorkflowContext? Current { get { lock (gate) return context; } }

    /// <summary>Observation code of a step that stopped at an action boundary because of <see cref="StopSignal"/>.</summary>
    public const string StopRequestedCode = "STOP_REQUESTED";
    /// <summary>A voucher half-entered before Dừng ngay, Bỏ when the user started again.</summary>
    public const string StoppedByUserCode = "STOPPED_BY_USER";
    private const string StopMessage = "Đã tạm dừng theo yêu cầu (Dừng ngay) sau thao tác vừa hoàn tất; chứng từ chưa Cất.";
    public WorkflowStopSignal StopSignal { get; } = new();
    /// <summary>Poll interval while the Windows session is locked or disconnected (<see cref="InterferenceRetry.DesktopUnavailableCode"/>).</summary>
    public TimeSpan DesktopWaitInterval { get; init; } = TimeSpan.FromSeconds(2);

    // Run files only change through their own writes; unchanged ones (same size and write time) are not parsed again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, long Length, WorkflowContext Record)> historyCache
        = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<WorkflowContext>> ReadHistoryAsync(CancellationToken token = default)
    {
        var root = Path.Combine(stateStore.RootPath, "runs");
        if (!Directory.Exists(root)) { historyCache.Clear(); return []; }
        var paths = StateFiles.Files(root).Where(path => Path.GetFileName(path) == "workflow.json").ToArray();
        var records = new WorkflowContext?[paths.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, paths.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8), CancellationToken = token },
            async (index, cancel) =>
            {
                var path = paths[index];
                var info = new FileInfo(path);
                if (!info.Exists) return;
                if (historyCache.TryGetValue(path, out var cached) && cached.Written == info.LastWriteTimeUtc && cached.Length == info.Length)
                {
                    records[index] = cached.Record;
                    return;
                }
                var record = await stateStore.ReadAsync<WorkflowContext>("workflow-context",
                    Path.GetRelativePath(stateStore.RootPath, path), cancel);
                if (record is null) { historyCache.TryRemove(path, out _); return; }
                historyCache[path] = (info.LastWriteTimeUtc, info.Length, record);
                records[index] = record;
            });
        var present = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in historyCache.Keys.Where(key => !present.Contains(key)).ToArray()) historyCache.TryRemove(stale, out _);
        return records.OfType<WorkflowContext>().OrderByDescending(record => record.Snapshot.UpdatedAt).ToArray();
    }

    public async Task<int> DeleteAllProfileHistoryAsync(CancellationToken token = default)
    {
        await transitionGate.WaitAsync(token);
        try
        {
            var current = Current;
            var records = (await ReadHistoryAsync(token)).ToArray();
            if (current is { } activeCurrent
                && records.All(record => record.Snapshot.RunId != activeCurrent.Snapshot.RunId))
                records = [.. records, activeCurrent];

            var deletedRuns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                DeleteRunFiles(record.Snapshot.RunId);
                deletedRuns.Add(record.Snapshot.RunId);
            }

            var deletedSessions = 0;
            foreach (var sessionName in new[] { "session.json", "session-live-test.json" })
            {
                var sessionPath = StateFiles.UnderRoot(stateStore.RootPath, sessionName);
                if (File.Exists(sessionPath))
                {
                    File.Delete(sessionPath);
                    deletedSessions++;
                }
            }

            lock (gate)
            {
                context = null;
                cancellation?.Cancel();
                cancellation = null;
                activeOperation?.Cancel();
                activeOperation = null;
            }
            return Math.Max(deletedRuns.Count, deletedSessions);
        }
        finally { transitionGate.Release(); }
    }

    private void DeleteRunFiles(string runId)
    {
        var workflowPath = StateFiles.UnderRoot(stateStore.RootPath, Path.Combine("runs", runId, "workflow.json"));
        var readbacks = StateFiles.UnderRoot(stateStore.RootPath,
            Path.Combine("reconciliation", "runs", runId, "readbacks.json"));
        var verification = StateFiles.UnderRoot(stateStore.RootPath, Path.Combine("verification", "runs", runId + ".json"));
        if (File.Exists(workflowPath)) File.Delete(workflowPath);
        if (File.Exists(readbacks)) File.Delete(readbacks);
        if (File.Exists(verification)) File.Delete(verification);
        var runDirectory = StateFiles.UnderRoot(stateStore.RootPath, Path.Combine("runs", runId));
        if (Directory.Exists(runDirectory) && !Directory.EnumerateFileSystemEntries(runDirectory).Any())
            Directory.Delete(runDirectory);
        var readbackDirectory = StateFiles.UnderRoot(stateStore.RootPath, Path.Combine("reconciliation", "runs", runId));
        if (Directory.Exists(readbackDirectory) && !Directory.EnumerateFileSystemEntries(readbackDirectory).Any())
            Directory.Delete(readbackDirectory);
    }

    /// <summary>LastErrorCode of a Saved run the user entered by hand in MISA; the tool never typed it.</summary>
    public const string ManualSavedCode = "MANUAL_SAVED";
    public const string ManualSavedMessage = "Đã nhập tay trong MISA; tool không nhập lại hóa đơn này.";

    public static bool IsManualSaved(WorkflowSnapshot snapshot)
        => snapshot.Status == WorkflowStatus.Saved && snapshot.LastErrorCode == ManualSavedCode;

    /// <summary>Same invoice for the purpose of a manual Saved mark: it survives edits of the invoice (same InvoiceId).</summary>
    public static bool IsManualSavedFor(WorkflowContext run, InvoiceDocument invoice)
        => IsManualSaved(run.Snapshot)
            && (run.Invoice.InvoiceId == invoice.InvoiceId || run.Invoice.Fingerprint == invoice.Fingerprint);

    /// <summary>
    /// The user entered this invoice in MISA by hand: stores a Saved record (MANUAL_SAVED) so the tool never enters it,
    /// then deletes the invoice's older run checkpoints (chưa rõ, chưa hoàn thành, lỗi…) and its active session.
    /// Other invoices' records are untouched. Refuses an invoice that already has a Saved or already-in-MISA run.
    /// </summary>
    public async Task<WorkflowContext> MarkSavedManuallyAsync(InvoiceDocument invoice, CancellationToken token = default)
    {
        await InitializeAsync(token);
        await transitionGate.WaitAsync(token);
        try
        {
            bool Same(WorkflowContext run) => run.Invoice.InvoiceId == invoice.InvoiceId
                || run.Invoice.Fingerprint == invoice.Fingerprint;
            var records = (await ReadHistoryAsync(token)).Where(Same).ToList();
            var current = Current;
            var currentMatches = current is not null && Same(current);
            if (currentMatches && records.All(record => record.Snapshot.RunId != current!.Snapshot.RunId)) records.Add(current!);
            if (records.Any(record => record.Snapshot.Status == WorkflowStatus.Saved
                    || record.Snapshot is { Status: WorkflowStatus.Discarded, LastErrorCode: ExistingInvoiceCode }))
                throw new InvalidOperationException($"Hóa đơn {invoice.Identity.Number} đã lưu hoặc đã có trong MISA; không cần đánh dấu.");

            var marked = Replace(NewContext(invoice, records.FirstOrDefault()?.CompanyIdentity ?? "", "", null, null),
                WorkflowStatus.Saved, null, message: ManualSavedMessage);
            marked = marked with { SessionDetached = true,
                Snapshot = marked.Snapshot with { LastErrorCode = ManualSavedCode, LastInputDisposition = InputDisposition.NotSent } };
            // The new record lands first: a crash midway leaves the invoice marked, never unprotected.
            await stateStore.WriteAsync("workflow-context", Path.Combine("runs", marked.Snapshot.RunId, "workflow.json"), marked, token);

            foreach (var record in records) DeleteRunFiles(record.Snapshot.RunId);
            if (currentMatches)
            {
                var session = StateFiles.UnderRoot(stateStore.RootPath, SessionPath(current!.ExecutionMode));
                if (File.Exists(session)) File.Delete(session);
                lock (gate)
                {
                    context = null;
                    cancellation?.Cancel();
                    cancellation = null;
                    activeOperation?.Cancel();
                    activeOperation = null;
                }
            }
            return marked;
        }
        finally { transitionGate.Release(); }
    }

    /// <summary>
    /// The user deleted this invoice's voucher in MISA by hand: deletes every run record of the invoice (đã lưu, đã lưu nhập
    /// tay, đã có trong MISA, lỗi…) so it is ready to enter again. A later run still checks MISA for the invoice number first.
    /// Refuses while the invoice has an active, unfinished session (chưa rõ, tạm dừng…). Returns how many records were deleted.
    /// </summary>
    public async Task<int> ResetToReadyAsync(InvoiceDocument invoice, CancellationToken token = default)
    {
        await InitializeAsync(token);
        await transitionGate.WaitAsync(token);
        try
        {
            bool Same(WorkflowContext run) => run.Invoice.InvoiceId == invoice.InvoiceId
                || run.Invoice.Fingerprint == invoice.Fingerprint;
            var current = Current;
            var currentMatches = current is not null && Same(current);
            if (currentMatches && !IsTerminal(current!.Snapshot.Status))
                throw new InvalidOperationException(
                    $"Hóa đơn {invoice.Identity.Number} đang có phiên nhập chưa kết thúc; xử lý phiên đó trước khi chuyển về sẵn sàng nhập.");
            var records = (await ReadHistoryAsync(token)).Where(Same).ToList();
            foreach (var record in records) DeleteRunFiles(record.Snapshot.RunId);
            if (currentMatches)
            {
                if (records.All(record => record.Snapshot.RunId != current!.Snapshot.RunId)) DeleteRunFiles(current!.Snapshot.RunId);
                var session = StateFiles.UnderRoot(stateStore.RootPath, SessionPath(current!.ExecutionMode));
                if (File.Exists(session)) File.Delete(session);
                lock (gate)
                {
                    context = null;
                    cancellation?.Cancel();
                    cancellation = null;
                    activeOperation?.Cancel();
                    activeOperation = null;
                }
            }
            return records.Count;
        }
        finally { transitionGate.Release(); }
    }

    private static WorkflowContext WithComparison(WorkflowContext current, string phase,
        ReconciliationResult? result, string? error = null)
        => current with { Reconciliations = [.. current.Reconciliations ?? [],
            new ReconciliationAttempt(DateTimeOffset.UtcNow, phase, result, error)] };

    public async Task InitializeAsync(CancellationToken token = default)
    {
        await transitionGate.WaitAsync(token);
        try
        {
            if (initialized) return;
            WorkflowContext? saved;
            try
            {
                saved = await stateStore.ReadAsync<WorkflowContext>("workflow-session", "session.json", token);
            }
            catch (JsonException error)
            {
                // A session written by an older test build must never prevent a
                // fresh production import. Preserve it for diagnostics and start
                // with no active workflow instead of guessing its meaning.
                ArchiveIncompatibleSession(error.Message);
                saved = null;
            }
            catch (InvalidDataException error) when (error.Message.Contains("session", StringComparison.OrdinalIgnoreCase))
            {
                ArchiveIncompatibleSession(error.Message);
                saved = null;
            }
            // Detached sessions remain in history for duplicate/uncertainty
            // checks, but never become the active checkpoint on restart.
            if (saved?.SessionDetached == true) saved = null;
            if (saved is not null)
            {
                // Legacy live sessions were persisted without an execution mode.
                // Keep them out of a production import until explicitly inspected.
                if (saved.LiveMode && saved.ExecutionMode == WorkflowExecutionMode.Interactive)
                {
                    MoveSession("session.json", "session-live-test.json");
                    saved = null;
                }
                if (saved is not null)
                {
                    if (saved.Invoice.InvoiceId != saved.Snapshot.InvoiceId || saved.Invoice.Revision != saved.Snapshot.InvoiceRevision
                    || saved.CompanyIdentity != saved.Snapshot.CompanyIdentity || saved.WindowIdentity != saved.Snapshot.WindowIdentity)
                        throw new InvalidDataException("Workflow state và hóa đơn không cùng revision/target; không tự khôi phục.");
                    if (saved.Snapshot.InputPending)
                        saved = saved with { Snapshot = saved.Snapshot with
                        {
                            PausedFromStatus = saved.Snapshot.Status,
                            Status = saved.Snapshot.PendingAction == "save" ? WorkflowStatus.SaveUncertain : WorkflowStatus.InputUncertain,
                            InputMayHaveBeenSent = true, LastMessage = "Phiên trước dừng giữa thao tác và readback; không replay input."
                        } };
                    else if (!IsTerminal(saved.Snapshot.Status) && saved.Snapshot.Status is not (WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain or WorkflowStatus.Paused or WorkflowStatus.Blocked))
                        saved = Replace(saved, WorkflowStatus.Paused, null, saved.Snapshot.Status, "Đã mở lại phiên; cần đối chiếu MISA mới trước khi tiếp tục.");
                    lock (gate) { context = saved; cancellation = new(); }
                    await PersistAsync(saved, CancellationToken.None);
                }
            }
            initialized = true;
        }
        finally { transitionGate.Release(); }
    }

    /// <summary>LastErrorCode of a Discarded run whose invoice number already exists in MISA.</summary>
    public const string ExistingInvoiceCode = "INVOICE_ALREADY_EXISTS";

    public static bool IsTerminal(WorkflowStatus status) => status is WorkflowStatus.Saved or WorkflowStatus.Discarded
        or WorkflowStatus.Cancelled or WorkflowStatus.Failed;

    public const string ResolveStaleAction = "resolve_stale";
    private string? resolvedSavedRunId;
    // Saved and closed by this runner's own Cất in this MISA window (the gateway confirms Save only once the editor is
    // closed and the save proven); the next invoice need not read the growing sales register to prove it again.
    private (string RunId, string WindowIdentity)? closedSavedRun;
    private string? staleRunNote;

    /// <summary>
    /// A run that ended in doubt (chưa rõ, bị chặn, tạm dừng) blocks every new run. Once its voucher is no longer open
    /// in the same MISA session, a read-only check settles it: the sales register decides Saved or not saved.
    /// Nothing is typed, clicked or replayed; when it cannot be settled the run stays active.
    /// </summary>
    private async Task ResolveStaleRunAsync(string windowIdentity, CancellationToken token)
    {
        await InitializeAsync(token);
        await transitionGate.WaitAsync(token);
        try
        {
            staleRunNote = null;
            var stale = Current;
            if (stale is null || IsTerminal(stale.Snapshot.Status) || stale.Snapshot.Status == WorkflowStatus.Saved) return;
            // Absence in another MISA session (restart, other data) proves nothing about this voucher.
            if (stale.WindowIdentity != windowIdentity)
            {
                staleRunNote = "Lần chạy trước thuộc phiên MISA khác (MISA đã mở lại hoặc đổi dữ liệu).";
                return;
            }
            WorkflowObservation observation;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                observation = await native.ExecuteAsync(stale, new(stale.Snapshot.Status, WorkflowStatus.Discarded, ResolveStaleAction,
                        "Voucher no longer open", ResolveStaleAction, "Complete sales register readback", TimeSpan.FromSeconds(90)),
                    (_, _) => Task.CompletedTask, deadline.Token);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                observation = new(false, stale.Snapshot.Status, "", error.Message);
            }
            if (!observation.Confirmed || observation.Status is not (WorkflowStatus.Saved or WorkflowStatus.Discarded))
            {
                staleRunNote = observation.Message;
                return;
            }
            var resolved = Replace(stale, observation.Status, observation.NativeFrame, message: observation.Message);
            lock (gate) context = resolved;
            await PersistAsync(resolved, CancellationToken.None);
            // The register just proved the save with the editor closed; StartAsync need not prove it again.
            if (observation.Status == WorkflowStatus.Saved) resolvedSavedRunId = resolved.Snapshot.RunId;
        }
        finally { transitionGate.Release(); }
    }

    public async Task<WorkflowContext> StartAsync(InvoiceDocument invoice, string companyIdentity,
        string windowIdentity, CancellationToken cancellationToken = default, bool liveValidation = false, string profileRevision = "",
        string? requestId = null, string? operationId = null, bool allowKgToTon = false,
        bool liveMode = false,
        WorkflowExecutionMode executionMode = WorkflowExecutionMode.Interactive)
    {
        await InitializeAsync(cancellationToken);
        await transitionGate.WaitAsync(cancellationToken);
        try
        {
            var validationIssues = InvoiceValidation.Validate(invoice);
            if (invoice.IsBlocked || validationIssues.Any(issue => issue.Severity == IssueSeverity.Blocking))
            {
                var blocking = validationIssues.Concat(invoice.Issues.IsDefault
                        ? [] : invoice.Issues.Where(issue => issue is not null))
                    .Where(issue => issue.Severity == IssueSeverity.Blocking)
                    .Select(issue => issue.Code + ": " + issue.Message).Distinct();
                throw new InvalidOperationException("Hóa đơn còn lỗi chặn; chưa được phép bắt đầu workflow. "
                    + string.Join(" | ", blocking));
            }
            var previous = Current;
            var detachedSaved = await ResolveDetachedInvoiceAsync(invoice, companyIdentity, windowIdentity, cancellationToken);
            // A saved run of the other module (Bán hàng ↔ Mua hàng) is final in history and its list is not the one open now;
            // proving it would look for the wrong screen ("Mở màn hình Bán hàng…" while on Mua hàng).
            if (previous?.Snapshot.Status == WorkflowStatus.Saved && previous.Snapshot.RunId != resolvedSavedRunId
                && closedSavedRun != (previous.Snapshot.RunId, windowIdentity)
                && previous.Invoice.IsPurchase() == invoice.IsPurchase())
            {
                // Recovery can confirm Save while its read-only editor remains
                // open. Finish that verified editor before replacing its run.
                if (previous.CompanyIdentity != companyIdentity)
                    throw new InvalidOperationException("Finish the saved voucher in its bound MISA session before switching targets.");
                // A process restart changes HWND/PID. Rebind only this verified
                // saved outcome, and require fresh native proof before replacing it.
                var candidate = previous with { WindowIdentity = windowIdentity,
                    Snapshot = previous.Snapshot with { WindowIdentity = windowIdentity } };
                using var preparationDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                preparationDeadline.CancelAfter(TimeSpan.FromSeconds(120));
                var proof = await native.ExecuteAsync(candidate,
                    new(WorkflowStatus.Saved, WorkflowStatus.Saved, "prepare_next", "Verified saved voucher",
                        "verify_only", "Native saved proof and read-only editor close", TimeSpan.FromSeconds(120)),
                    (_, _) => Task.CompletedTask, preparationDeadline.Token);
                if (!proof.Confirmed) throw new InvalidOperationException("Cannot prepare the next invoice: " + proof.Message);
                previous = Replace(candidate, WorkflowStatus.Saved, proof.NativeFrame, message: proof.Message);
                lock (gate) context = previous;
            }
            lock (gate)
            {
                if (context is not null && !IsTerminal(context.Snapshot.Status))
                    throw new InvalidOperationException(
                        $"Hóa đơn {context.Invoice.Identity.Number} của lần chạy trước chưa xác định được kết quả ({context.Snapshot.Status}). "
                        + (staleRunNote ?? context.Snapshot.LastMessage ?? "")
                        + " Kiểm tra chứng từ đó trong MISA, Cất hoặc đóng nó, mở lại danh sách Bán hàng rồi bấm Thêm vào MISA: "
                        + "tool sẽ tự đọc danh sách MISA để biết đã Cất hay chưa.");
                cancellation?.Dispose();
                cancellation = new CancellationTokenSource();
                context = NewContext(invoice, companyIdentity, windowIdentity, requestId, operationId) with
                {
                    LiveValidation = liveValidation, ProfileRevision = profileRevision,
                    LiveMode = liveMode, ExecutionMode = executionMode,
                    AllowKgToTon = allowKgToTon || previous?.AllowKgToTon == true
                        && previous.Invoice.Source.Sha256 == invoice.Source.Sha256
                        && previous.CompanyIdentity == companyIdentity && previous.WindowIdentity == windowIdentity
                };
                if (detachedSaved)
                {
                    context = Replace(context, WorkflowStatus.Discarded, null,
                        message: "Hóa đơn của phiên đã dừng đã được Cất; bỏ qua, không nhập lại.");
                    context = context with { Snapshot = context.Snapshot with { LastErrorCode = ExistingInvoiceCode } };
                }
            }
            await PersistAsync(context!, CancellationToken.None);
            return context!;
        }
        finally { transitionGate.Release(); }
    }

    public async Task<WorkflowContext> AdvanceAsync(CancellationToken cancellationToken = default)
    {
        await transitionGate.WaitAsync(cancellationToken);
        try { return await AdvanceCoreAsync(cancellationToken); }
        finally { transitionGate.Release(); }
    }

    // Only the same invoice needs the old outcome; unrelated new sessions use
    // their own preflight and never resume a detached checkpoint.
    private async Task<bool> ResolveDetachedInvoiceAsync(InvoiceDocument invoice, string companyIdentity,
        string windowIdentity, CancellationToken token)
    {
        var saved = false;
        foreach (var old in await ReadHistoryAsync(token))
        {
            if (!old.SessionDetached
                || InvoiceLookup.ByNumber([old.Invoice], invoice.Identity.Number, invoice.Identity.Series) is null
                // Sales runs before 0.2.150 carry no series: they still denote this invoice.
                || TextKey.Compact(old.Invoice.Identity.Series) is { Length: > 0 } oldSeries
                    && TextKey.Compact(invoice.Identity.Series) is { Length: > 0 } newSeries && oldSeries != newSeries
                || TextKey.Compact(old.Invoice.Identity.SellerTaxCode) != TextKey.Compact(invoice.Identity.SellerTaxCode)
                || old.CompanyIdentity.Length > 0 && companyIdentity.Length > 0 && old.CompanyIdentity != companyIdentity)
                continue;
            if (old.Snapshot.Status == WorkflowStatus.Saved && !old.Snapshot.InputPending)
            {
                saved |= old.WindowIdentity == windowIdentity;
                continue;
            }
            var uncertain = old.Snapshot.Status is WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain
                || old.Snapshot.InputPending || old.Snapshot.LastInputDisposition == InputDisposition.Uncertain
                || old.Snapshot.PausedFromStatus is WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain;
            if (IsTerminal(old.Snapshot.Status) && !uncertain) continue;
            var voucher = old.NativeValues?.GetValueOrDefault("voucher_number");
            if (!uncertain && !VoucherWasOpened(old) && string.IsNullOrWhiteSpace(voucher)) continue;
            if (old.WindowIdentity != windowIdentity || uncertain && string.IsNullOrWhiteSpace(voucher))
                throw new AutomationException("DETACHED_INVOICE_UNCERTAIN",
                    $"Hóa đơn {invoice.Identity.Number} chưa rõ kết quả lần nhập trước; chưa gửi input cho hóa đơn này.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            var proof = await native.ExecuteAsync(old,
                new(old.Snapshot.Status, WorkflowStatus.Discarded, ResolveStaleAction, "Voucher no longer open",
                    ResolveStaleAction, "Complete sales register readback", TimeSpan.FromSeconds(90)),
                (_, _) => Task.CompletedTask, deadline.Token);
            if (!proof.Confirmed || proof.Status is not (WorkflowStatus.Saved or WorkflowStatus.Discarded))
                throw new AutomationException("DETACHED_INVOICE_UNCERTAIN",
                    $"Hóa đơn {invoice.Identity.Number} chưa rõ đã Cất hay chưa. " + proof.Message);
            var resolved = Replace(old, proof.Status, proof.NativeFrame, message: proof.Message);
            await stateStore.WriteAsync("workflow-context", Path.Combine("runs", old.Snapshot.RunId, "workflow.json"), resolved, token);
            saved |= proof.Status == WorkflowStatus.Saved;
        }
        return saved;
    }

    // Hold the same transition lease across the batch; pause can still cancel active native work.
    public async Task<WorkflowBatchResult> RunUntilAsync(string runId, string revision,
        WorkflowStatus expectedCheckpoint, WorkflowStatus until, int maxSteps,
        CancellationToken token = default, bool allowKgToTon = false)
    {
        if (until < WorkflowStatus.Ready || until > WorkflowStatus.AwaitingSave || maxSteps is < 1 or > 20)
            throw new ArgumentException("Invalid batch target or step limit.");
        await transitionGate.WaitAsync(token);
        try
        {
            var current = Current ?? throw new AutomationException("BATCH_NO_RUN", "No active workflow.");
            if (current.Snapshot.RunId != runId || current.Invoice.Fingerprint != revision
                || current.Snapshot.Status != expectedCheckpoint)
                throw new AutomationException("BATCH_CONFLICT", "Run, invoice revision or checkpoint changed; no batch input sent.");
            if (current.Snapshot.Status < WorkflowStatus.Ready || current.Snapshot.Status > WorkflowStatus.AwaitingSave
                || current.Snapshot.InputPending || until < current.Snapshot.Status)
                throw new AutomationException("BATCH_RECOVERY_REQUIRED", "Batch requires a confirmed forward checkpoint; recover explicitly first.");
            if (allowKgToTon && !current.AllowKgToTon)
            {
                current = current with { AllowKgToTon = true };
                await PersistAsync(current, CancellationToken.None);
            }
            var attempted = 0;
            var completed = 0;
            var sent = false;
            var disposition = InputDisposition.NotSent;
            while (current.Snapshot.Status != until && attempted < maxSteps)
            {
                lock (gate)
                    if (pauseRequested || cancelRequested || token.IsCancellationRequested)
                        return new(current, attempted, completed, "interrupted", sent, disposition);
                if (StopSignal.IsRequested)
                    return new(await PauseForStopAsync(current), attempted, completed, "stopped", sent, disposition);
                var mayInput = policy.Next(current.Snapshot.Status).Action is
                    "open_voucher" or "select_customer" or "set_dates" or "set_invoice" or "set_items";
                attempted++;
                try { current = await AdvanceCoreAsync(token); }
                catch (OperationCanceledException error)
                {
                    current = Current ?? current;
                    var sentOnCancel = sent || mayInput || current.Snapshot.InputPending || current.Snapshot.InputMayHaveBeenSent;
                    return new(current, attempted, completed, "interrupted", sentOnCancel,
                        sentOnCancel ? InputDisposition.Uncertain : disposition, error.ToString());
                }
                catch (Exception error)
                {
                    current = Current ?? current;
                    // A persistence failure can occur after input; never report it as not sent.
                    sent |= mayInput || current.Snapshot.InputPending || current.Snapshot.InputMayHaveBeenSent;
                    return new(current, attempted, completed, "error", sent,
                        sent ? InputDisposition.Uncertain : disposition, error.ToString());
                }
                sent |= current.Snapshot.InputMayHaveBeenSent;
                if (current.Snapshot.LastInputDisposition != InputDisposition.NotSent)
                    disposition = current.Snapshot.LastInputDisposition;
                if (current.Snapshot.Status == WorkflowStatus.Paused)
                    return new(current, attempted, completed, "stopped", sent, disposition);
                if (current.Snapshot.Status < WorkflowStatus.Ready || current.Snapshot.Status > WorkflowStatus.AwaitingSave)
                    return new(current, attempted, completed, "checkpoint_failed", sent, disposition);
                completed++;
            }
            return new(current, attempted, completed,
                current.Snapshot.Status == until ? "target_reached" : "step_limit", sent, disposition);
        }
        finally { transitionGate.Release(); }
    }

    /// <summary>
    /// Execute one invoice exactly as a live user does: enter it, reconcile the
    /// complete voucher, then save on a match or discard on a mismatch.  A
    /// failure is terminal for this attempt; callers must build/restart and
    /// submit the invoice again from Ready rather than resuming a checkpoint.
    /// </summary>
    public async Task<LiveRunResult> RunLiveAsync(InvoiceDocument invoice, string companyIdentity,
        string windowIdentity, CancellationToken token = default, bool liveValidation = true,
        string profileRevision = "", bool allowKgToTon = false, string? requestId = null,
        string? operationId = null,
        WorkflowExecutionMode executionMode = WorkflowExecutionMode.LiveProduction, bool discardOnFailure = false)
    {
        if (executionMode == WorkflowExecutionMode.LiveTest)
            throw new ArgumentException("Live test mode was retired; use the fake MISA integration tests instead.", nameof(executionMode));
        var startedAt = DateTimeOffset.UtcNow;
        WorkflowContext? current = null;
        ReconciliationResult? comparison = null;
        try
        {
            await ResolveStaleRunAsync(windowIdentity, token);
            current = await StartAsync(invoice, companyIdentity, windowIdentity, token, liveValidation,
                profileRevision, requestId, operationId, allowKgToTon,
                executionMode: executionMode);
            if (current.Snapshot.Status == WorkflowStatus.Discarded && current.Snapshot.LastErrorCode == ExistingInvoiceCode)
                return await CompleteLiveRecordAsync(current, startedAt, "existing", false, false, null,
                    current.Snapshot.LastMessage, token, misaClean: true);
            var batch = await RunUntilAsync(current.Snapshot.RunId, invoice.Fingerprint, WorkflowStatus.Ready,
                WorkflowStatus.AwaitingSave, 20, token, allowKgToTon);
            current = batch.Context;
            if (batch.StopReason == "stopped")
                return await CompletePausedAsync(current, startedAt, null, token);
            if (batch.StopReason != "target_reached" || current.Snapshot.Status != WorkflowStatus.AwaitingSave)
            {
                var message = batch.Error ?? current.Snapshot.LastMessage
                    ?? $"Live run stopped at {current.Snapshot.Status}: {batch.StopReason}.";
                var failureCode = current.Snapshot.LastErrorCode;
                var failureChain = current.Snapshot.ErrorChain ?? batch.Error;
                // A failure stops with the voucher left open as it is (no Bỏ, no rerun) so it can be inspected in MISA.
                var clean = batch.StopReason is not "interrupted" && !current.Snapshot.InputMayHaveBeenSent && !VoucherWasOpened(current);
                var chain = string.Join(Environment.NewLine, new[] { failureChain, current.Snapshot.ErrorChain }
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal));
                var code = current.Snapshot.LastErrorCode ?? failureCode ?? "LIVE_RUN_FAILED";
                if (discardOnFailure && !clean)
                {
                    var (closed, discardError) = await DiscardAfterFailureAsync(current, message, code, chain.Length > 0 ? chain : null, token);
                    if (closed is not null)
                        return await CompleteLiveRecordAsync(closed, startedAt, ErrorDiscardedOutcome, false, false, null, message, token, misaClean: true);
                    current = Refreshed(current);
                    message += " Không Bỏ được chứng từ: " + discardError;
                }
                current = await MarkLiveFailureAsync(current, message, code, token, chain.Length > 0 ? chain : null);
                return await CompleteLiveRecordAsync(current, startedAt, "failed", false, false, null, message, token, misaClean: clean);
            }

            if (StopSignal.IsRequested)
                return await CompletePausedAsync(await PauseForStopAsync(token), startedAt, null, token);
            comparison = await ReconcileWithRetryAsync(token);
            if (comparison.Matched)
            {
                if (StopSignal.IsRequested)
                    return await CompletePausedAsync(await PauseForStopAsync(token), startedAt, comparison, token);
                current = await FinishAsync(save: true, token: token);
                if (current.Snapshot.Status == WorkflowStatus.SaveUncertain)
                    current = await ConfirmSavedAsync(current, token);
                if (current.Snapshot.Status == WorkflowStatus.Saved)
                    return await CompleteLiveRecordAsync(current, startedAt, "saved", true, true, comparison, null, token);
                if (current.Snapshot.Status == WorkflowStatus.Blocked && current.Snapshot.LastErrorCode == ExistingInvoiceCode)
                {
                    // MISA refused the save because the invoice number exists and "No" was answered:
                    // close the unsaved voucher and let the caller move on to the next invoice.
                    var existing = (current.Snapshot.LastMessage ?? "Hóa đơn đã tồn tại trong MISA.")
                        + " Đã đóng chứng từ, chuyển sang hóa đơn tiếp theo.";
                    current = await FinishAsync(save: false, token: token);
                    if (current.Snapshot.Status == WorkflowStatus.Discarded)
                    {
                        current = current with { Snapshot = current.Snapshot with { LastErrorCode = ExistingInvoiceCode, LastMessage = existing } };
                        lock (gate) context = current;
                        await PersistAsync(current, token);
                        return await CompleteLiveRecordAsync(current, startedAt, "existing", true, true, comparison, existing, token);
                    }
                }

                var message = current.Snapshot.LastMessage ?? "Cất hóa đơn chưa được xác nhận.";
                var saveCode = current.Snapshot.LastErrorCode ?? "SAVE_UNCERTAIN";
                if (discardOnFailure)
                {
                    var (closed, discardError) = await DiscardAfterFailureAsync(current, message, saveCode, current.Snapshot.ErrorChain, token);
                    if (closed is not null)
                        return await CompleteLiveRecordAsync(closed, startedAt, ErrorDiscardedOutcome, true, true, comparison, message, token, misaClean: true);
                    current = Refreshed(current);
                    message += " Không Bỏ được chứng từ: " + discardError;
                }
                current = await MarkLiveFailureAsync(current, message, saveCode, token);
                return await CompleteLiveRecordAsync(current, startedAt, "failed", true, true, comparison, message, token);
            }

            // A mismatch is a completed business decision, not a workflow error:
            // discard the open voucher and keep the mismatch as the proof.
            current = await FinishAsync(save: false, token: token);
            if (current.Snapshot.Status == WorkflowStatus.Discarded)
                return await CompleteLiveRecordAsync(current, startedAt, "discarded", true, false, comparison,
                    "Đối chiếu không khớp; đã Bỏ chứng từ và lưu hồ sơ kiểm chứng.", token);

            var discardMessage = current.Snapshot.LastMessage ?? "Không xác nhận được thao tác Bỏ.";
            current = await MarkLiveFailureAsync(current, discardMessage, current.Snapshot.LastErrorCode ?? "DISCARD_UNCERTAIN", token);
            return await CompleteLiveRecordAsync(current, startedAt, "failed", true, false, comparison, discardMessage, token);
        }
        catch (OperationCanceledException error)
        {
            if (current is null) throw;
            current = Refreshed(current);
            current = await MarkLiveFailureAsync(current, error.Message, "LIVE_RUN_CANCELLED", CancellationToken.None);
            return await CompleteLiveRecordAsync(current, startedAt, "failed", comparison is not null,
                comparison?.Matched == true, comparison, error.Message, CancellationToken.None);
        }
        catch (Exception error)
        {
            if (current is null) throw;
            current = Refreshed(current);
            // Same as above: stop with the voucher left open, never Bỏ and enter again.
            var clean = !current.Snapshot.InputMayHaveBeenSent && !VoucherWasOpened(current)
                && current.Snapshot.Status is not (WorkflowStatus.SaveUncertain or WorkflowStatus.Saved);
            var code = current.Snapshot.LastErrorCode ?? (error as AutomationException)?.Code ?? "LIVE_RUN_ERROR";
            var message = error.Message;
            if (discardOnFailure && !clean && !token.IsCancellationRequested)
            {
                var (closed, discardError) = await DiscardAfterFailureAsync(current, message, code, error.ToString(), token);
                if (closed is not null)
                    return await CompleteLiveRecordAsync(closed, startedAt, ErrorDiscardedOutcome, comparison is not null,
                        comparison?.Matched == true, comparison, message, CancellationToken.None, misaClean: true);
                current = Refreshed(current);
                message += " Không Bỏ được chứng từ: " + discardError;
            }
            current = await MarkLiveFailureAsync(current, message, code, CancellationToken.None, error.ToString());
            return await CompleteLiveRecordAsync(current, startedAt, "failed", comparison is not null,
                comparison?.Matched == true, comparison, message, CancellationToken.None, misaClean: clean);
        }
    }

    private async Task<WorkflowContext> PauseForStopAsync(CancellationToken token)
    {
        await transitionGate.WaitAsync(token);
        try { return await PauseForStopAsync(Current ?? throw new InvalidOperationException("Chưa có workflow active.")); }
        finally { transitionGate.Release(); }
    }

    // Caller holds transitionGate. Paused (not Failed): Hồ sơ shows "Tạm dừng" and no error is raised.
    private async Task<WorkflowContext> PauseForStopAsync(WorkflowContext current, string? message = null)
    {
        var paused = Replace(current, WorkflowStatus.Paused, null, current.Snapshot.Status, message ?? StopMessage);
        paused = paused with { Snapshot = paused.Snapshot with { LastErrorCode = null, ErrorChain = null,
            InputPending = false, PendingAction = null } };
        lock (gate) context = paused;
        await PersistAsync(paused, CancellationToken.None);
        return paused;
    }

    private Task<LiveRunResult> CompletePausedAsync(WorkflowContext current, DateTimeOffset startedAt,
        ReconciliationResult? comparison, CancellationToken token)
        => CompleteLiveRecordAsync(current, startedAt, "paused", comparison is not null, comparison?.Matched == true, comparison,
            null, token, misaClean: !VoucherWasOpened(current));

    /// <summary>Live outcome of a failed attempt whose voucher was then Bỏ (nothing saved), so the batch goes on.</summary>
    public const string ErrorDiscardedOutcome = "error_discarded";

    /// <summary>
    /// The start was refused for this invoice alone, before any run existed: an earlier run of the same invoice is still
    /// unresolved in history (e.g. "Tạm dừng" in another MISA session). Nothing was sent to MISA, so a batch skips it.
    /// </summary>
    public static bool RefusedBeforeStart(Exception error)
        => error is AutomationException { Code: "DETACHED_INVOICE_UNCERTAIN", InputMayHaveBeenSent: false };

    /// <summary>
    /// Cất was sent once but its proof did not show in time (slow posting, the editor closed meanwhile, a stale
    /// element). Prove the result again from a fresh binding: the saved editor, then the sales register. Only reads,
    /// tab switches and Đóng of a proven-saved editor are sent; Cất never is. Unproven stays SaveUncertain.
    /// </summary>
    private async Task<WorkflowContext> ConfirmSavedAsync(WorkflowContext uncertain, CancellationToken token)
    {
        await transitionGate.WaitAsync(token);
        try
        {
            var current = Refreshed(uncertain);
            if (current.Snapshot.Status != WorkflowStatus.SaveUncertain) return current;
            var transition = new WorkflowTransition(WorkflowStatus.SaveUncertain, WorkflowStatus.Saved, "confirm_saved",
                "Voucher saved by the single Cất", "verify_only", "Native saved proof and read-only editor close",
                TimeSpan.FromSeconds(120));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(transition.Timeout);
            WorkflowObservation proof;
            try { proof = await native.ExecuteAsync(current, transition, (_, _) => Task.CompletedTask, deadline.Token); }
            catch (Exception) when (!token.IsCancellationRequested) { return current; }
            if (!proof.Confirmed || proof.Status != WorkflowStatus.Saved) return current;
            current = Replace(current, WorkflowStatus.Saved, proof.NativeFrame,
                message: "Đã xác minh lại sau Cất (không Cất lại): " + proof.Message);
            lock (gate) context = current;
            await PersistAsync(current, CancellationToken.None);
            // verify_only proved the register row and closed the editor.
            closedSavedRun = (current.Snapshot.RunId, current.WindowIdentity);
            return current;
        }
        finally { transitionGate.Release(); }
    }

    /// <summary>
    /// Bỏ the voucher of a failed attempt so the batch can go on with the next invoice. The gateway proves the voucher
    /// is unsaved before Bỏ (a save in doubt needs fresh register absence). The Discarded run keeps the original error;
    /// on failure a save in doubt stays SaveUncertain so the invoice can never be entered twice.
    /// </summary>
    private async Task<(WorkflowContext? Closed, string? Error)> DiscardAfterFailureAsync(WorkflowContext failed, string message,
        string code, string? chain, CancellationToken token)
    {
        var snapshot = failed.Snapshot;
        var saveInDoubt = snapshot.Status == WorkflowStatus.SaveUncertain;
        if (IsTerminal(snapshot.Status) || saveInDoubt && snapshot.PausedFromStatus != WorkflowStatus.AwaitingSave)
            return (null, "trạng thái " + snapshot.Status + " không cho phép Bỏ tự động.");
        WorkflowContext? result = null;
        string? error = null;
        try { result = await FinishAsync(save: false, resolveSaveUncertain: saveInDoubt, token: token); }
        catch (Exception fault) when (fault is not OperationCanceledException) { error = fault.Message; }
        await transitionGate.WaitAsync(CancellationToken.None);
        try
        {
            var latest = Refreshed(failed);
            if (result?.Snapshot.Status == WorkflowStatus.Discarded)
            {
                var closed = latest with { Snapshot = latest.Snapshot with { LastErrorCode = code, ErrorChain = chain ?? latest.Snapshot.ErrorChain,
                    LastMessage = message + " Đã Bỏ chứng từ (không Cất) và chuyển sang hóa đơn tiếp theo." } };
                lock (gate) context = closed;
                await PersistAsync(closed, CancellationToken.None);
                return (closed, null);
            }
            error ??= latest.Snapshot.LastMessage ?? "Không xác nhận được thao tác Bỏ.";
            if (saveInDoubt && latest.Snapshot.Status != WorkflowStatus.SaveUncertain)
            {
                var kept = Replace(latest, WorkflowStatus.SaveUncertain, latest.Snapshot.NativeFrame, WorkflowStatus.AwaitingSave, message);
                kept = kept with { Snapshot = kept.Snapshot with { InputMayHaveBeenSent = true, InputPending = false, PendingAction = null } };
                lock (gate) context = kept;
                await PersistAsync(kept, CancellationToken.None);
            }
            return (null, error);
        }
        finally { transitionGate.Release(); }
    }

    /// <summary>True when a run paused by Dừng ngay may have left its voucher open in MISA.</summary>
    public static bool StoppedWithOpenVoucher(WorkflowContext value)
        => value.Snapshot.Status == WorkflowStatus.Paused && VoucherWasOpened(value);

    /// <summary>
    /// A fresh Thêm vào MISA detaches every unfinished checkpoint (chưa rõ, bị chặn, tạm dừng). Its history entry keeps
    /// the uncertainty, so entering that same invoice again still needs register proof. A voucher left open by Dừng ngay
    /// is excluded: it is Bỏ once the MISA session is known.
    /// </summary>
    public static bool ReleasedByNewSession(WorkflowContext value)
        => !IsTerminal(value.Snapshot.Status) && !StoppedWithOpenVoucher(value);

    /// <summary>
    /// Bỏ the voucher Dừng ngay left half-entered (the gateway proves it is still this run's voucher), so the
    /// invoice can be entered again from scratch. Returns the run with its outcome; nothing else is replayed.
    /// </summary>
    public async Task<WorkflowContext?> DiscardStoppedVoucherAsync(CancellationToken token = default)
    {
        if (Current is not { } stopped || !StoppedWithOpenVoucher(stopped)) return Current;
        var discarded = await FinishAsync(save: false, token: token);
        if (discarded.Snapshot.Status != WorkflowStatus.Discarded) return discarded;
        await transitionGate.WaitAsync(token);
        try
        {
            discarded = discarded with { Snapshot = discarded.Snapshot with { LastErrorCode = StoppedByUserCode,
                LastMessage = "Đã tạm dừng (Dừng ngay); chứng từ dở đã được Bỏ khi chạy lại để nhập lại từ đầu." } };
            lock (gate) context = discarded;
            await PersistAsync(discarded, CancellationToken.None);
            return discarded;
        }
        finally { transitionGate.Release(); }
    }

    // The local copy can be stale after a failed step (e.g. Save clicked, then persisting failed and the
    // runner moved to SaveUncertain); writing Failed over that would allow a duplicate Save on rerun.
    private WorkflowContext Refreshed(WorkflowContext local)
        => Current is { } latest && latest.Snapshot.RunId == local.Snapshot.RunId ? latest : local;

    /// <summary>Reconciliation only reads (and switches view tabs), so a disturbed read is simply repeated.</summary>
    private async Task<ReconciliationResult> ReconcileWithRetryAsync(CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await ReconcileAsync(token); }
            catch (AutomationException error) when (error.Code == InterferenceRetry.DesktopUnavailableCode && !token.IsCancellationRequested)
            {
                await Task.Delay(DesktopWaitInterval, token);
                attempt--;
            }
            catch (AutomationException error) when (attempt <= InterferenceRetry.ReconcileRetries
                && InterferenceRetry.IsTransient(error.Code) && !token.IsCancellationRequested)
            {
                await Task.Delay(InterferenceRetry.Delay(attempt), token);
            }
        }
    }

    // Remote Desktop closed/minimised or Windows locked before anything reached MISA: the same step is run again once
    // the desktop is back. strict (Cất/Bỏ) also refuses a wait after view-only input such as a tab switch.
    private static bool AwaitsDesktop(WorkflowObservation observation, bool strict, CancellationToken token)
        => !observation.Confirmed && observation.ErrorCode == InterferenceRetry.DesktopUnavailableCode
            && !(strict ? observation.InputMayHaveBeenSent : observation.ValueInputMayHaveBeenSent ?? observation.InputMayHaveBeenSent)
            && !token.IsCancellationRequested;

    private async Task<bool> DesktopDelayAsync(CancellationToken token)
    {
        try { await Task.Delay(DesktopWaitInterval, token); }
        catch (OperationCanceledException) { return false; }
        lock (gate) return !pauseRequested && !cancelRequested;
    }

    private static bool VoucherWasOpened(WorkflowContext value)
    {
        var status = value.Snapshot.Status;
        return status >= WorkflowStatus.VoucherCreated && status <= WorkflowStatus.AwaitingSave
            || value.Snapshot.PausedFromStatus is { } paused && paused >= WorkflowStatus.VoucherCreated
                && paused <= WorkflowStatus.AwaitingSave;
    }

    public async Task<IReadOnlyList<LiveVerificationRecord>> ReadLiveVerificationHistoryAsync(CancellationToken token = default)
    {
        var root = Path.Combine(stateStore.RootPath, "verification", "runs");
        if (!Directory.Exists(root)) return [];
        var records = new List<LiveVerificationRecord>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            var record = await stateStore.ReadAsync<LiveVerificationRecord>("live-verification",
                Path.GetRelativePath(stateStore.RootPath, path), token);
            if (record is not null) records.Add(record);
        }
        return records.OrderByDescending(item => item.CompletedAt).ToArray();
    }

    private async Task<WorkflowContext> MarkLiveFailureAsync(WorkflowContext value, string message,
        string errorCode, CancellationToken token, string? errorChain = null)
    {
        // A save uncertainty must remain recoverable as SaveUncertain; turning
        // it into Failed could permit a duplicate invoice on the next run.
        var failureStatus = value.Snapshot.Status == WorkflowStatus.SaveUncertain
            ? WorkflowStatus.SaveUncertain : WorkflowStatus.Failed;
        var failed = Replace(value, failureStatus, value.Snapshot.NativeFrame,
            value.Snapshot.PausedFromStatus, message);
        failed = failed with { Snapshot = failed.Snapshot with
        {
            LastErrorCode = errorCode,
            ErrorChain = errorChain ?? value.Snapshot.ErrorChain ?? message,
            InputMayHaveBeenSent = value.Snapshot.InputMayHaveBeenSent,
            LastInputDisposition = value.Snapshot.LastInputDisposition,
            InputPending = false,
            PendingAction = null
        } };
        lock (gate) context = failed;
        await PersistAsync(failed, token);
        return failed;
    }

    private async Task<LiveRunResult> CompleteLiveRecordAsync(WorkflowContext value, DateTimeOffset startedAt,
        string outcome, bool reconciled, bool matched, ReconciliationResult? comparison, string? error,
        CancellationToken token, bool autoRerunSafe = false, bool misaClean = false)
    {
        var verification = new LiveVerificationRecord(value.Snapshot.RunId, value.Invoice.InvoiceId,
            value.Invoice.Revision, value.Invoice.Fingerprint, value.Invoice.Source.Sha256, startedAt,
            DateTimeOffset.UtcNow, outcome, reconciled, matched, comparison, value.Snapshot.LastErrorCode,
            error, value.Snapshot.ErrorChain,
            outcome is "failed" && value.Snapshot.Status != WorkflowStatus.SaveUncertain,
            value.Snapshot.RuntimeIdentity);
        await stateStore.WriteAsync("live-verification", Path.Combine("verification", "runs",
            value.Snapshot.RunId + ".json"), verification, token);
        // A clean failure must never hide a save in doubt.
        misaClean &= value.Snapshot.Status != WorkflowStatus.SaveUncertain;
        var result = new LiveRunResult(value, verification, outcome, verification.RetryFromStart, error, autoRerunSafe, misaClean);
        LastLiveRun = result;
        return result;
    }

    private async Task<WorkflowContext> AdvanceCoreAsync(CancellationToken cancellationToken)
    {
            WorkflowContext current;
            CancellationToken runToken;
            lock (gate)
            {
                current = context ?? throw new InvalidOperationException("Chưa có workflow active.");
                runToken = cancellation?.Token ?? CancellationToken.None;
            }
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(runToken, cancellationToken);
            var token = operation.Token;
            lock (gate)
            {
                activeOperation = operation;
                if (pauseRequested || cancelRequested) operation.Cancel();
            }
            try
            {
                token.ThrowIfCancellationRequested();
                if (current.Snapshot.Status is WorkflowStatus.Paused or WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain)
                    throw new InvalidOperationException("Workflow đang dừng ở trạng thái cần xử lý; không tự replay input.");
                var transition = policy.Next(current.Snapshot.Status);
                // Hash the workbook once per run; FinishAsync checks it again before Save.
                if (current.Snapshot.Status == WorkflowStatus.Ready
                    && await FileDigest.Sha256Async(current.Invoice.Source.FilePath, token) != current.Invoice.Source.Sha256)
                    throw new InvalidDataException("Workbook đã thay đổi; nhập lại dữ liệu trước khi tiếp tục.");
                var mayInput = transition.Action is "open_voucher" or "select_customer" or "set_dates" or "set_invoice" or "set_items";
                // Disk checkpoints only where a crash changes what is safe to do next: before a voucher
                // exists, once it exists, and before/after Save. Other steps stay in memory.
                var durable = transition.Action == "open_voucher" || transition.To is WorkflowStatus.VoucherCreated or WorkflowStatus.AwaitingSave;
                if (mayInput)
                {
                    current = current with { Snapshot = current.Snapshot with { InputPending = true, PendingAction = transition.Action } };
                    lock (gate) context = current;
                    if (durable) await PersistAsync(current, CancellationToken.None);
                }
                WorkflowObservation observation;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(transition.Timeout);
                        observation = await native.ExecuteAsync(current, transition, (progress, _) =>
                        {
                            current = ApplyProgress(current, progress);
                            lock (gate) context = current;
                            return Task.CompletedTask;
                        }, deadline.Token);
                    }
                    catch (AutomationException error)
                    {
                        observation = new(false, error.InputMayHaveBeenSent ? WorkflowStatus.InputUncertain : WorkflowStatus.Blocked,
                            current.Snapshot.NativeFrame ?? "", error.Message, error.InputMayHaveBeenSent ? InputDisposition.Uncertain : InputDisposition.NotSent,
                            error.InputMayHaveBeenSent, error.Code, error.ToString());
                    }
                    catch (Exception error)
                    {
                        observation = new(false, mayInput ? WorkflowStatus.InputUncertain : WorkflowStatus.Blocked,
                            current.Snapshot.NativeFrame ?? "", error.Message, mayInput ? InputDisposition.Uncertain : InputDisposition.NotSent, mayInput,
                            error is OperationCanceledException ? "CANCELLED" : "WORKFLOW_ERROR", error.ToString());
                    }
                    if (AwaitsDesktop(observation, strict: false, token))
                    {
                        if (StopSignal.IsRequested && !observation.InputMayHaveBeenSent)
                        {
                            observation = observation with { ErrorCode = StopRequestedCode, Message = StopMessage };
                            break;
                        }
                        lock (gate)
                        {
                            if (pauseRequested || cancelRequested) break;
                            current = current with { Snapshot = current.Snapshot with { LastMessage = observation.Message } };
                            context = current;
                        }
                        if (!await DesktopDelayAsync(token)) break;
                        attempt--;
                        continue;
                    }
                    // Replaying a step is only safe when it changed no voucher value (tab switches are view-only).
                    if (observation.Confirmed || attempt > InterferenceRetry.StepRetries
                        || (observation.ValueInputMayHaveBeenSent ?? observation.InputMayHaveBeenSent)
                        || !InterferenceRetry.IsTransient(observation.ErrorCode) || token.IsCancellationRequested)
                        break;
                    lock (gate)
                    {
                        if (pauseRequested || cancelRequested) break;
                        current = current with { Snapshot = current.Snapshot with { LastMessage =
                            $"MISA bị gián đoạn ({observation.Message}); tự thử lại bước {transition.Checkpoint} lần {attempt}/{InterferenceRetry.StepRetries}…" } };
                        context = current;
                    }
                    try { await Task.Delay(InterferenceRetry.Delay(attempt), token); }
                    catch (OperationCanceledException) { break; }
                }
                // A "confirmed" step that landed on another checkpoint is not a success; input may
                // already be in MISA, so it must stop as uncertain instead of being replayed.
                if (observation.Confirmed && observation.Status != transition.To)
                    observation = observation with { Confirmed = false, InputMayHaveBeenSent = mayInput || observation.InputMayHaveBeenSent,
                        InputDisposition = mayInput ? InputDisposition.Uncertain : observation.InputDisposition,
                        ErrorCode = "CHECKPOINT_MISMATCH",
                        Message = $"MISA ở checkpoint {observation.Status}, không phải {transition.To}; kiểm tra chứng từ trước khi chạy tiếp." };
                if (observation.Comparison is not null || transition.To == WorkflowStatus.TotalsVerified)
                    current = WithComparison(current, transition.Checkpoint, observation.Comparison,
                        observation.Comparison is null ? observation.Message : null);
                current = current with { Snapshot = current.Snapshot with { InputPending = false, PendingAction = null,
                    InputMayHaveBeenSent = observation.InputMayHaveBeenSent,
                    LastInputDisposition = observation.InputDisposition, LastErrorCode = observation.ErrorCode,
                    ErrorChain = observation.ErrorChain } };
                if (!observation.Confirmed && observation.ErrorCode == StopRequestedCode)
                {
                    // Every action sent so far completed; the checkpoint stays at the last verified status.
                    var stopped = await PauseForStopAsync(current, observation.Message);
                    stopped = stopped with { Snapshot = stopped.Snapshot with { InputMayHaveBeenSent = observation.InputMayHaveBeenSent,
                        LastInputDisposition = observation.InputDisposition } };
                    lock (gate) context = stopped;
                    await PersistAsync(stopped, CancellationToken.None);
                    return stopped;
                }
                if (!observation.Confirmed)
                {
                    var uncertain = Replace(current, observation.InputMayHaveBeenSent ? WorkflowStatus.InputUncertain : WorkflowStatus.Blocked,
                        observation.NativeFrame, current.Snapshot.Status, observation.Message);
                    lock (gate) context = uncertain;
                    await PersistAsync(uncertain, CancellationToken.None);
                    return uncertain;
                }
                if (observation.Status != transition.To)
                    throw new InvalidDataException("Native observation không khớp checkpoint đích.");
                var next = Replace(current, transition.To, observation.NativeFrame, message: observation.Message);
                // Replace clears stale uncertainty during recovery; a completed
                // transition must retain the input evidence from its own gateway call.
                next = next with { Snapshot = next.Snapshot with
                {
                    InputMayHaveBeenSent = observation.InputMayHaveBeenSent,
                    LastInputDisposition = observation.InputDisposition
                } };
                lock (gate) context = next;
                if (durable) await PersistAsync(next, CancellationToken.None);
                return next;
            }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(activeOperation, operation)) activeOperation = null;
                }
            }
    }

    public async Task PauseAsync(CancellationToken token = default)
    {
        lock (gate)
        {
            var current = context ?? throw new InvalidOperationException("Chưa có workflow active.");
            if (activeOperation is null && current.Snapshot.Status is (WorkflowStatus.Paused or WorkflowStatus.Blocked or WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain
                or WorkflowStatus.Cancelled or WorkflowStatus.Saved or WorkflowStatus.Discarded))
                throw new InvalidOperationException("Workflow cannot be paused in its current state.");
            pauseRequested = true;
            activeOperation?.Cancel();
        }
        try { await transitionGate.WaitAsync(token); }
        catch
        {
            lock (gate) pauseRequested = false;
            throw;
        }
        try
        {
            WorkflowContext current;
            lock (gate) current = context ?? throw new InvalidOperationException("Chưa có workflow active.");
            if (current.Snapshot.Status is WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain or WorkflowStatus.Paused)
                return;
            if (current.Snapshot.Status is WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain or WorkflowStatus.Cancelled
                or WorkflowStatus.Saved or WorkflowStatus.Discarded)
                throw new InvalidOperationException("Workflow cannot be paused in its current state.");
            // A step cancelled by this pause ends as Blocked with the real checkpoint in PausedFromStatus; keep it so Resume works.
            var resumeFrom = current.Snapshot.Status == WorkflowStatus.Blocked
                ? current.Snapshot.PausedFromStatus ?? current.Snapshot.Status : current.Snapshot.Status;
            var paused = Replace(current, WorkflowStatus.Paused, null, resumeFrom);
            lock (gate) context = paused;
            await PersistAsync(paused, CancellationToken.None);
        }
        finally
        {
            lock (gate) pauseRequested = false;
            transitionGate.Release();
        }
    }

    public async Task<WorkflowContext> ResumeAsync(CancellationToken token = default)
    {
        await transitionGate.WaitAsync(token);
        try
        {
            WorkflowContext current;
            lock (gate) current = context ?? throw new InvalidOperationException("No active workflow.");
            if (current.Snapshot.Status is not (WorkflowStatus.Paused or WorkflowStatus.Blocked) || current.Snapshot.PausedFromStatus is null)
                throw new InvalidOperationException("Workflow is not paused or has no resume checkpoint.");
            if (await FileDigest.Sha256Async(current.Invoice.Source.FilePath, token) != current.Invoice.Source.Sha256)
                throw new InvalidDataException("Workbook đã thay đổi; không resume revision cũ.");
            var observation = await native.ObserveAsync(current, token);
            if (!observation.Confirmed || observation.Status != current.Snapshot.PausedFromStatus.Value)
            {
                var blocked = Replace(current, observation.InputMayHaveBeenSent ? WorkflowStatus.InputUncertain : WorkflowStatus.Blocked,
                    observation.NativeFrame, current.Snapshot.PausedFromStatus, observation.Message);
                blocked = blocked with { Snapshot = blocked.Snapshot with {
                    InputMayHaveBeenSent = observation.InputMayHaveBeenSent,
                    LastInputDisposition = observation.InputDisposition, LastErrorCode = observation.ErrorCode,
                    ErrorChain = observation.ErrorChain } };
                lock (gate) context = blocked;
                await PersistAsync(blocked, CancellationToken.None);
                throw new InvalidOperationException("Không thể tiếp tục: native readback chưa xác nhận đúng MISA checkpoint; không replay input.");
            }
            var resumed = Replace(current, current.Snapshot.PausedFromStatus.Value, observation.NativeFrame);
            lock (gate) context = resumed;
            await PersistAsync(resumed, CancellationToken.None);
            return resumed;
        }
        finally { transitionGate.Release(); }
    }

    /// <summary>
    /// Releases the active checkpoint after a stop or an explicit new batch.
    /// History retains the actual outcome, including uncertain input/save.
    /// </summary>
    public async Task<WorkflowContext?> AbandonStoppedSessionAsync(CancellationToken token = default)
    {
        await InitializeAsync(token);
        await transitionGate.WaitAsync(token);
        try
        {
            WorkflowContext? current;
            lock (gate) current = context;
            if (current is null)
                return current;
            var abandoned = current with { SessionDetached = true };
            // Journal first: a crash must never lose the uncertainty proof.
            await stateStore.WriteAsync("workflow-context", Path.Combine("runs", current.Snapshot.RunId, "workflow.json"),
                abandoned, CancellationToken.None);
            await stateStore.WriteAsync("workflow-session", SessionPath(current.ExecutionMode), abandoned, CancellationToken.None);
            lock (gate)
            {
                context = null;
                cancellation?.Dispose();
                cancellation = null;
                pauseRequested = false;
                cancelRequested = false;
                LastLiveRun = null;
            }
            return abandoned;
        }
        finally { transitionGate.Release(); }
    }

    public async Task CancelAsync(CancellationToken token = default)
    {
        lock (gate)
        {
            cancelRequested = true;
            activeOperation?.Cancel();
        }
        try { await transitionGate.WaitAsync(token); }
        catch
        {
            lock (gate) cancelRequested = false;
            throw;
        }
        try
        {
        WorkflowContext current;
        lock (gate)
        {
            current = context ?? throw new InvalidOperationException("Chưa có workflow active.");
        }
        if (current.Snapshot.InputMayHaveBeenSent || current.Snapshot.InputPending
            || current.Snapshot.Status is WorkflowStatus.InputUncertain or WorkflowStatus.SaveUncertain
            || current.Snapshot.PausedFromStatus == WorkflowStatus.SaveUncertain
            || current.NativeValues?.Count > 0
            || HasVoucherCheckpoint(current.Snapshot.Status)
            || current.Snapshot.PausedFromStatus is { } previous && HasVoucherCheckpoint(previous))
            throw new InvalidOperationException("Đã có hoặc chưa rõ input MISA; giữ phiên để đối chiếu, không xóa trạng thái bằng Cancel.");
        lock (gate) cancellation?.Cancel();
        var cancelled = Replace(current, WorkflowStatus.Cancelled, null);
        lock (gate) context = cancelled;
        await PersistAsync(cancelled, CancellationToken.None);
        }
        finally
        {
            lock (gate) cancelRequested = false;
            transitionGate.Release();
        }
    }

    public async Task<ReconciliationResult> ReconcileAsync(CancellationToken token = default)
    {
        await transitionGate.WaitAsync(token);
        try
        {
            var current = Current ?? throw new InvalidOperationException("Chưa có workflow để đối chiếu.");
            if (await FileDigest.Sha256Async(current.Invoice.Source.FilePath, token) != current.Invoice.Source.Sha256)
                throw new InvalidDataException("Workbook đã thay đổi; readback không áp dụng cho revision này.");
            ReconciliationResult result;
            try { result = await native.ReconcileAsync(current, token); }
            catch (Exception error)
            {
                await PersistAsync(WithComparison(current, "manual", null, error.Message), CancellationToken.None);
                throw;
            }
            await PersistAsync(WithComparison(current, "manual", result), CancellationToken.None);
            await stateStore.WriteAsync("reconciliation", Path.Combine("runs", current.Snapshot.RunId, "readbacks.json"), result, token);
            return result;
        }
        finally { transitionGate.Release(); }
    }

    public async Task<WorkflowContext> FinishAsync(bool save, bool resolveSaveUncertain = false, CancellationToken token = default)
    {
        await transitionGate.WaitAsync(token);
        try
        {
            var current = Current ?? throw new InvalidOperationException("Chưa có workflow.");
            if (save && current.Snapshot.Status != WorkflowStatus.AwaitingSave)
                throw new InvalidOperationException("Chỉ Cất sau khi đối chiếu toàn bộ chứng từ.");
            var discardUncertain = !save && resolveSaveUncertain
                && ((current.Snapshot.Status == WorkflowStatus.SaveUncertain
                        && current.Snapshot.PausedFromStatus == WorkflowStatus.AwaitingSave)
                    || (current.Snapshot.Status == WorkflowStatus.Blocked
                        && (current.Snapshot.PausedFromStatus == WorkflowStatus.SaveUncertain
                            || current.Snapshot.PausedFromStatus == WorkflowStatus.Blocked
                                && current.Snapshot.LastErrorCode == "EDITOR_NOT_FOUND")));
            if ((current.Snapshot.Status == WorkflowStatus.SaveUncertain && !discardUncertain) || IsTerminal(current.Snapshot.Status)
                || current.Snapshot.Status == WorkflowStatus.Blocked
                    && (current.Snapshot.PausedFromStatus == WorkflowStatus.SaveUncertain
                        || current.Snapshot.PausedFromStatus == WorkflowStatus.Blocked
                            && current.Snapshot.LastErrorCode == "EDITOR_NOT_FOUND")
                    && !discardUncertain)
                throw new InvalidOperationException("Không lặp Cất/Bỏ khi kết quả đã lưu hoặc chưa rõ.");
            if (await FileDigest.Sha256Async(current.Invoice.Source.FilePath, token) != current.Invoice.Source.Sha256)
                throw new InvalidDataException("Workbook đã thay đổi; không Cất/Bỏ với revision cũ.");
            var action = save ? "save" : "discard";
            var target = save ? WorkflowStatus.Saved : WorkflowStatus.Discarded;
            var transition = new WorkflowTransition(current.Snapshot.Status, target, action, "Same verified voucher",
                // Save includes full reconciliation before the single write
                // and native register readback afterward. Give both stages
                // their bounded budget instead of cancelling the last read.
                // Bỏ may first wait for MISA to unlock a form it is still loading.
                action, "Authoritative result and voucher identity", TimeSpan.FromSeconds(save || discardUncertain ? 300 : 150));
            current = current with { Snapshot = current.Snapshot with { InputPending = true, PendingAction = action } };
            lock (gate) context = current;
            await PersistAsync(current, CancellationToken.None);
            WorkflowObservation observation;
            while (true)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Save is not interruptible by Dừng ngay: cancelling mid-click leaves MISA in a "saved or not?" state.
                // The stop takes effect right after the save is proven; the batch then halts.
                if (!save) lock (gate) activeOperation = deadline;
                deadline.CancelAfter(transition.Timeout);
                try
                {
                    observation = await native.ExecuteAsync(current, transition, (progress, _) =>
                    {
                        current = ApplyProgress(current, progress);
                        lock (gate) context = current;
                        return Task.CompletedTask;
                    }, deadline.Token);
                }
                catch (Exception error)
                {
                    var sent = error is not AutomationException fault || fault.InputMayHaveBeenSent;
                    observation = new(false, sent ? (save ? WorkflowStatus.SaveUncertain : WorkflowStatus.InputUncertain) : WorkflowStatus.Blocked,
                        current.Snapshot.NativeFrame ?? "", error.Message, sent ? InputDisposition.Uncertain : InputDisposition.NotSent, sent,
                        error is AutomationException automationError ? automationError.Code : "WORKFLOW_ERROR", error.ToString());
                }
                finally { lock (gate) activeOperation = null; }
                // Nothing was sent (no tab switch, no Cất/Bỏ click): wait for the desktop, then run the whole action again.
                if (!AwaitsDesktop(observation, strict: true, token) || !await DesktopDelayAsync(token)) break;
            }
            if (save)
                current = WithComparison(current, "before_save", observation.Comparison,
                    observation.Comparison is null ? observation.Message : null);
            var status = observation.Confirmed ? target : save
                ? observation.Status == WorkflowStatus.SaveUncertain ? WorkflowStatus.SaveUncertain : WorkflowStatus.Blocked
                : observation.InputMayHaveBeenSent ? WorkflowStatus.InputUncertain : WorkflowStatus.Blocked;
            WorkflowStatus? pausedFrom = observation.Confirmed
                ? null
                : discardUncertain ? WorkflowStatus.SaveUncertain : current.Snapshot.Status;
            current = Replace(current, status, observation.NativeFrame, pausedFrom, observation.Message);
            current = current with { Snapshot = current.Snapshot with { InputPending = false, PendingAction = null,
                InputMayHaveBeenSent = current.Snapshot.InputMayHaveBeenSent || observation.InputMayHaveBeenSent,
                LastInputDisposition = observation.InputDisposition, LastErrorCode = observation.ErrorCode,
                ErrorChain = observation.ErrorChain } };
            lock (gate) context = current;
            await PersistAsync(current, CancellationToken.None);
            if (save && status == WorkflowStatus.Saved) closedSavedRun = (current.Snapshot.RunId, current.WindowIdentity);
            return current;
        }
        finally { transitionGate.Release(); }
    }

    private static WorkflowContext ApplyProgress(WorkflowContext current, WorkflowProgress progress)
    {
        var values = (current.NativeValues ?? System.Collections.Immutable.ImmutableDictionary<string, string>.Empty)
            .SetItem(progress.Key, progress.Value);
        if (progress.Values is not null)
            foreach (var item in progress.Values) values = values.SetItem(item.Key, item.Value);
        return current with
        {
            NativeValues = values,
            Snapshot = current.Snapshot with { NativeFrame = progress.NativeFrame, ActiveLine = progress.ActiveLine,
                UpdatedAt = DateTimeOffset.UtcNow }
        };
    }

    private async Task PersistAsync(WorkflowContext value, CancellationToken token)
    {
        var correlation = OperationContext.Current;
        value = value with { Snapshot = value.Snapshot with
        {
            AppVersion = ProductIdentity.RuntimeVersion,
            RequestId = correlation?.RequestId,
            OperationId = correlation?.OperationId,
            RuntimeIdentity = new(ProductIdentity.RuntimeVersion, ProductIdentity.SourceRevision, value.ProfileRevision)
        } };
        lock (gate) context = value;
        // One authoritative document commits invoice, checkpoint and pending input atomically.
        try
        {
            await stateStore.WriteAsync("workflow-session", SessionPath(value.ExecutionMode), value, token);
            await stateStore.WriteAsync("workflow-context", Path.Combine("runs", value.Snapshot.RunId, "workflow.json"), value, token);
        }
        catch
        {
            lock (gate)
            {
                context = Replace(value, value.Snapshot.PendingAction == "save" || value.Snapshot.Status is WorkflowStatus.Saved or WorkflowStatus.SaveUncertain
                    ? WorkflowStatus.SaveUncertain : value.Snapshot.InputPending || value.Snapshot.InputMayHaveBeenSent
                    ? WorkflowStatus.InputUncertain : WorkflowStatus.Blocked, null,
                    message: "Không ghi được checkpoint; cần khôi phục state trước khi tiếp tục.");
            }
            throw;
        }

        // Audit logging is useful for diagnostics but must not block the
        // workflow after its authoritative state has already been committed.
        try { runEvents.Append(value); }
        catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Audit log unavailable: {0}", error.Message); }
    }

    private static WorkflowContext NewContext(InvoiceDocument invoice, string company, string window, string? requestId, string? operationId)
    {
        var id = Guid.NewGuid().ToString("N");
        return new(invoice, new(id, invoice.InvoiceId, invoice.Revision, WorkflowStatus.Ready, company, window, null,
            DateTimeOffset.UtcNow, ProductIdentity.RuntimeVersion, ProductIdentity.StateSchemaVersion,
            RuntimeIdentity: new RuntimeStateIdentity(ProductIdentity.RuntimeVersion, ProductIdentity.SourceRevision, ""), RequestId: requestId, OperationId: operationId), company, window);
    }

    private void ArchiveIncompatibleSession(string reason)
    {
        try
        {
            var path = StateFiles.UnderRoot(stateStore.RootPath, "session.json");
            if (!File.Exists(path)) return;
            var archive = StateFiles.UnderRoot(stateStore.RootPath,
                "session.incompatible-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff") + ".json");
            File.Move(path, archive);
            System.Diagnostics.Trace.TraceWarning("Archived incompatible workflow session: {0}; {1}", archive, reason);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not archive incompatible workflow session: {0}", error.Message);
        }
    }

    private static string SessionPath(WorkflowExecutionMode mode)
        => mode == WorkflowExecutionMode.LiveTest ? "session-live-test.json" : "session.json";

    private void MoveSession(string sourceName, string destinationName)
    {
        try
        {
            var source = StateFiles.UnderRoot(stateStore.RootPath, sourceName);
            var destination = StateFiles.UnderRoot(stateStore.RootPath, destinationName);
            if (File.Exists(source) && !File.Exists(destination)) File.Move(source, destination);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not separate workflow session: {0}", error.Message);
        }
    }

    private static bool HasVoucherCheckpoint(WorkflowStatus status)
        => status >= WorkflowStatus.VoucherCreated && status <= WorkflowStatus.AwaitingSave;

    private static WorkflowContext Replace(WorkflowContext value, WorkflowStatus status, string? nativeFrame,
        WorkflowStatus? pausedFromStatus = null, string? message = null)
    {
        var checkpointConfirmed = status >= WorkflowStatus.Ready && status <= WorkflowStatus.AwaitingSave;
        var terminalConfirmed = status is WorkflowStatus.Saved or WorkflowStatus.Discarded;
        var confirmed = checkpointConfirmed || terminalConfirmed;
        return value with
        {
            Snapshot = value.Snapshot with
            {
                Status = status,
                AppVersion = ProductIdentity.RuntimeVersion,
                UpdatedAt = DateTimeOffset.UtcNow,
                PausedFromStatus = pausedFromStatus,
                LastMessage = message ?? value.Snapshot.LastMessage,
                NativeFrame = string.IsNullOrWhiteSpace(nativeFrame) ? value.Snapshot.NativeFrame : nativeFrame,
                InputPending = confirmed ? false : value.Snapshot.InputPending,
                PendingAction = confirmed ? null : value.Snapshot.PendingAction,
                InputMayHaveBeenSent = confirmed ? false : value.Snapshot.InputMayHaveBeenSent,
                LastErrorCode = confirmed ? null : value.Snapshot.LastErrorCode,
                LastInputDisposition = terminalConfirmed ? InputDisposition.Verified
                    : checkpointConfirmed ? InputDisposition.NotSent : value.Snapshot.LastInputDisposition,
                ErrorChain = confirmed ? null : value.Snapshot.ErrorChain,
                RuntimeIdentity = new RuntimeStateIdentity(ProductIdentity.RuntimeVersion, ProductIdentity.SourceRevision, value.ProfileRevision)
            }
        };
    }
}
