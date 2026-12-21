using System.Text;
using System.Text.Json;

namespace MisaManager.Core;

/// <summary>One goods line of a voucher in a finished MISA data file: the code, unit and quantity MISA holds for it.</summary>
/// <param name="StockQuantity">Quantity in the code's main unit (MISA's MainQuantity, e.g. 0,25 Tấn for 250 kg).</param>
public sealed record ReferenceLine(string Code, string Name, string Unit, decimal Quantity, decimal UnitPrice, decimal Amount,
    decimal StockQuantity);

/// <summary>A sales or purchase voucher of a finished MISA data file ("Xuất khẩu dữ liệu").</summary>
/// <param name="Voucher">MISA's voucher number (BH…, PT…, NK…), only for messages.</param>
/// <param name="TaxCode">Seller MST of a purchase voucher; empty for sales.</param>
/// <param name="Number">Invoice number as entered in MISA; "760+1425" when one voucher was entered for several invoices.</param>
public sealed record ReferenceVoucher(bool Purchase, string Voucher, string TaxCode, string Series, string Number, DateOnly Date,
    IReadOnlyList<ReferenceLine> Lines)
{
    public IReadOnlyList<string> Numbers => [.. Number.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(ReferenceCodes.NumberKey).Where(number => number.Length > 0)];
}

/// <summary>An item of the reference MISA data: its code, name and main unit there.</summary>
public sealed record ReferenceItem(string Code, string Name, string Unit);

public sealed record ReferenceVoucherFile(int SchemaVersion, DateTimeOffset UpdatedAt, string? Source, IReadOnlyList<ReferenceVoucher> Vouchers,
    IReadOnlyList<ReferenceItem>? Items = null);

/// <summary>
/// The vouchers of a finished MISA data file of the company (<c>reference-vouchers.json</c>). While it holds data, sales and
/// purchase imports take every line's code from the same invoice there instead of choosing one, so a run from the first invoice
/// to the last enters the same codes as that file.
/// </summary>
public sealed class ReferenceVoucherStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private readonly object gate = new();
    private IReadOnlyList<ReferenceVoucher> vouchers = [];
    private IReadOnlyList<ReferenceItem> items = [];

    public ReferenceVoucherStore(string path)
    {
        FilePath = Path.GetFullPath(path);
        if (!File.Exists(FilePath)) return;
        var file = JsonSerializer.Deserialize<ReferenceVoucherFile>(File.ReadAllText(FilePath, Encoding.UTF8), Json)
            ?? throw new InvalidDataException("Dữ liệu MISA mẫu bị hỏng: " + FilePath);
        Source = file.Source;
        vouchers = file.Vouchers ?? [];
        items = file.Items ?? [];
    }

    public string FilePath { get; }
    public string? Source { get; private set; }
    public int Count { get { lock (gate) return vouchers.Count; } }
    public event EventHandler? Changed;

    public IReadOnlyList<ReferenceVoucher> Snapshot() { lock (gate) return vouchers; }
    /// <summary>Items of the reference data: tell whether a code means the same goods in the loaded catalog.</summary>
    public IReadOnlyList<ReferenceItem> Items { get { lock (gate) return items; } }

    /// <summary>A data file is the whole company, so it replaces the previous one.</summary>
    public void Replace(IReadOnlyList<ReferenceVoucher> next, IReadOnlyList<ReferenceItem> nextItems, string sourceFile)
        => Update(next, nextItems, sourceFile);

    public void Clear() => Update([], [], null);

    private void Update(IReadOnlyList<ReferenceVoucher> next, IReadOnlyList<ReferenceItem> nextItems, string? source)
    {
        lock (gate)
        {
            var (oldVouchers, oldItems, oldSource) = (vouchers, items, Source);
            (vouchers, items, Source) = (next, nextItems, source);
            try { SaveLocked(); }
            catch
            {
                (vouchers, items, Source) = (oldVouchers, oldItems, oldSource);
                throw;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, new ReferenceVoucherFile(1, DateTimeOffset.UtcNow, Source, vouchers, items), Json);
                stream.Flush(flushToDisk: true);
            }
            StateFiles.Commit(temporary, FilePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

/// <summary>
/// Pairs the lines of an invoice with the lines MISA holds for the same invoice in the reference data (sales: series and
/// number; purchases: seller MST and number). Lines pair by position when they agree, otherwise with the first unused line of
/// the same quantity. One instance serves one pass over a list: a reference line is used once, so a voucher entered for
/// "1550+1889" gives its lines to the first of those invoices only.
/// </summary>
public sealed class ReferenceCodes
{
    private readonly Dictionary<string, List<ReferenceVoucher>> byNumber = new(StringComparer.Ordinal);
    private readonly HashSet<(ReferenceVoucher Voucher, int Line)> used = [];

    public ReferenceCodes(IEnumerable<ReferenceVoucher> vouchers, bool purchase)
    {
        var own = vouchers.Where(voucher => voucher.Purchase == purchase).ToArray();
        foreach (var voucher in own)
            foreach (var number in voucher.Numbers)
            {
                if (!byNumber.TryGetValue(number, out var list)) byNumber[number] = list = [];
                list.Add(voucher);
            }
        Count = own.Length;
        if (own.Length > 0) (From, To) = (own.Min(voucher => voucher.Date), own.Max(voucher => voucher.Date));
    }

    public int Count { get; }
    /// <summary>First and last voucher date: an invoice of this period missing from the data was not entered there.</summary>
    public DateOnly? From { get; }
    public DateOnly? To { get; }

    public bool Covers(DateOnly? date) => date is { } day && From <= day && day <= To;

    /// <summary>Vouchers entered for this invoice.</summary>
    public IReadOnlyList<ReferenceVoucher> Vouchers(InvoiceDocument invoice)
    {
        if (!byNumber.TryGetValue(NumberKey(invoice.Identity.Number), out var candidates)) return [];
        var series = invoice.Identity.Series.Trim();
        return [.. candidates.Where(voucher => (series.Length == 0 || voucher.Series.Trim().Length == 0
                || string.Equals(series, voucher.Series.Trim(), StringComparison.OrdinalIgnoreCase))
            && (!voucher.Purchase || SameSeller(invoice.Seller.TaxCode, voucher.TaxCode)))];
    }

    /// <summary>Reference line of each paired invoice line, by line id; marks them used.</summary>
    public IReadOnlyDictionary<string, ReferenceLine> Match(InvoiceDocument invoice)
    {
        var vouchers = Vouchers(invoice);
        var result = new Dictionary<string, ReferenceLine>(StringComparer.Ordinal);
        if (vouchers.Count == 0) return result;
        var slots = vouchers.SelectMany(voucher => voucher.Lines.Select((line, index) => new Slot(voucher, index, line))).ToArray();
        for (var position = 0; position < invoice.Lines.Length; position++)
        {
            var line = invoice.Lines[position];
            if (line.Quantity is not > 0) continue;
            var same = position < vouchers[0].Lines.Count ? new Slot(vouchers[0], position, vouchers[0].Lines[position]) : null;
            var pick = same is not null && !used.Contains((same.Voucher, same.Index))
                && (SameQuantity(line, same.Line) || SameAmount(line, same.Line))
                ? same
                : slots.FirstOrDefault(slot => !used.Contains((slot.Voucher, slot.Index)) && SameQuantity(line, slot.Line));
            if (pick is null) continue;
            used.Add((pick.Voucher, pick.Index));
            result[line.LineId] = pick.Line;
        }
        return result;
    }

    private sealed record Slot(ReferenceVoucher Voucher, int Index, ReferenceLine Line);

    /// <summary>"00760" and "760" are the same invoice number.</summary>
    public static string NumberKey(string? number)
    {
        var text = (number ?? "").Trim();
        var trimmed = text.TrimStart('0');
        return trimmed.Length == 0 && text.Length > 0 ? "0" : trimmed;
    }

    // Branch MSTs (0300408946-013) are told apart when both sides carry the branch; otherwise the first 10 digits decide.
    private static bool SameSeller(string? invoiceTax, string? referenceTax)
    {
        var (left, right) = (PartyCatalogStore.TaxKey(invoiceTax), PartyCatalogStore.TaxKey(referenceTax));
        if (left.Length == 0 || right.Length == 0 || left == right) return true;
        return left.Length >= 10 && right.Length >= 10 && left[..10] == right[..10] && (left.Length == 10 || right.Length == 10);
    }

    // The same goods quantity: equal in the same unit, or the same weight (250 kg = 0,25 Tấn).
    private static bool SameQuantity(InvoiceLine line, ReferenceLine reference)
    {
        if (line.Quantity is not { } quantity || reference.Quantity <= 0) return false;
        if (ItemCatalogStore.NameKey(line.Unit) == ItemCatalogStore.NameKey(reference.Unit)) return quantity == reference.Quantity;
        return StockUnits.KilogramsPer(line.Unit, line.Name) is { } from && StockUnits.KilogramsPer(reference.Unit, reference.Name) is { } to
            && quantity * from == reference.Quantity * to;
    }

    private static bool SameAmount(InvoiceLine line, ReferenceLine reference)
        => reference.Quantity > 0 && line.AmountBeforeTax is { } amount && Math.Abs(amount - reference.Amount) <= 1;
}

/// <param name="Lines">
/// Lines entered as the reference data holds them (<see cref="StockAllocationKind.Reference"/>; <c>NewItem</c> when the loaded
/// catalog has no such goods, so the code is left empty for the tool's new-code step) and sales lines MISA's voucher does not
/// hold or of 0 quantity and amount (<see cref="StockAllocationKind.Skipped"/>, left out).
/// </param>
/// <param name="Missing">Invoices dated within the reference data that it does not hold.</param>
/// <param name="Unpaired">Purchase lines of referenced invoices without a line of the same quantity there (the tool picks their code).</param>
/// <param name="Codes">Catalog code each reference code used here stands for; null when the catalog lacks those goods (new-code step).</param>
public sealed record ReferencePlan(IReadOnlyList<StockLineAssignment> Lines, IReadOnlyList<InvoiceDocument> Missing,
    IReadOnlyList<string> Unpaired, IReadOnlyDictionary<string, string?> Codes)
{
    public IReadOnlyList<StockLineAssignment> Dropped => [.. Lines.Where(line => line.Kind == StockAllocationKind.Skipped)];
    public int NewItems => Lines.Count(line => line.NewItem);
    /// <summary>Reference codes the catalog lacks; their lines go to the new-code step.</summary>
    public IReadOnlyList<string> NewCodes => [.. Codes.Where(pair => pair.Value is null).Select(pair => pair.Key).Order(ItemCatalogStore.CodeOrder)];
    /// <summary>Reference codes whose goods carry another code in the catalog (same name), e.g. HH_350 = "CM GOLD 21.10.10".</summary>
    public IReadOnlyList<(string Reference, string Catalog)> Renamed => [.. Codes
        .Where(pair => pair.Value is not null && !string.Equals(pair.Key, pair.Value, StringComparison.OrdinalIgnoreCase))
        .Select(pair => (pair.Key, pair.Value!)).OrderBy(pair => pair.Key, ItemCatalogStore.CodeOrder)];
}

/// <summary>
/// Gives each invoice line the code of the same line in the reference MISA data instead of choosing one (no stock balancing:
/// the reference wins). The rest of the tool reads the result from the coded workbook's "Mã hàng" column.
/// </summary>
public static class ReferenceCoding
{
    /// <summary>
    /// "Chọn mã dùng khi trùng tên" taken from the reference data: in each set of catalog codes sharing a name and unit, the code
    /// MISA used on most reference lines. Sets it never used keep the default (smallest code), so they are left out.
    /// </summary>
    public static IReadOnlySet<string> PreferredCodes(ItemCatalogStore catalog, IReadOnlyList<ReferenceVoucher> reference,
        IReadOnlyList<ReferenceItem> items)
    {
        var lines = reference.SelectMany(voucher => voucher.Lines).ToArray();
        var resolved = Resolve(catalog, items, lines.Select(line => line.Code));
        var uses = lines.Select(line => resolved.GetValueOrDefault(line.Code)).OfType<string>()
            .GroupBy(code => code, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in CatalogAudit.DuplicateGroups(catalog.Snapshot()))
        {
            var best = group.Where(item => uses.ContainsKey(item.Code))
                .OrderByDescending(item => uses[item.Code]).ThenBy(item => item.Code, ItemCatalogStore.CodeOrder).FirstOrDefault();
            if (best is not null) chosen.Add(best.Code);
        }
        return chosen;
    }

    /// <summary>
    /// Catalog code of each reference code: the same code when the catalog holds the same goods under it, otherwise the catalog
    /// code with the reference item's name (the code was changed in one of the two), otherwise null (the tool creates a new code).
    /// Without reference item names only the code is checked.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Resolve(ItemCatalogStore catalog, IReadOnlyList<ReferenceItem> items,
        IEnumerable<string> codes)
    {
        var byCode = Catalog(catalog);
        var names = items.GroupBy(item => item.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(),
            StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in codes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var own = names.GetValueOrDefault(code);
            if (byCode.GetValueOrDefault(code) is { } same && (own is null || ItemCatalogStore.SameItemName(same.Name, own.Name)))
                result[code] = same.Code;
            else if (own is not null && Find(catalog, own.Name, own.Unit) is { } found && ItemCatalogStore.SameItemName(found.Name, own.Name))
                result[code] = found.Code;
            else result[code] = null;
        }
        return result;
    }

    public static ReferencePlan Plan(ItemCatalogStore catalog, IEnumerable<InvoiceDocument> invoices, IReadOnlyList<ReferenceVoucher> reference,
        bool purchase, IReadOnlyList<ReferenceItem>? items = null)
    {
        var codes = new ReferenceCodes(reference, purchase);
        var byCode = Catalog(catalog);
        var resolved = Resolve(catalog, items ?? [], reference.Where(voucher => voucher.Purchase == purchase)
            .SelectMany(voucher => voucher.Lines).Select(line => line.Code));
        var names = (items ?? []).GroupBy(item => item.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
        var used = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<StockLineAssignment>();
        var missing = new List<InvoiceDocument>();
        var unpaired = new List<string>();
        // Entry order, so a voucher entered for "1550+1889" goes to the earlier invoice.
        foreach (var invoice in invoices.OrderBy(invoice => StockBalancer.DateOf(invoice) ?? DateOnly.MaxValue)
                     .ThenBy(invoice => long.TryParse(invoice.Identity.Number, out var number) ? number : long.MaxValue)
                     .ThenBy(invoice => invoice.Identity.Number, StringComparer.Ordinal))
        {
            var held = codes.Match(invoice);
            if (held.Count == 0 && codes.Vouchers(invoice).Count == 0)
            {
                if (codes.Covers(StockBalancer.DateOf(invoice))) missing.Add(invoice);
                continue;
            }
            var date = StockBalancer.DateOf(invoice) ?? default;
            foreach (var line in invoice.Lines)
            {
                var quantity = line.Quantity ?? 0;
                // A line of 0 quantity and 0 amount (HĐ 199) blocks the invoice yet changes neither stock nor totals: left out.
                if (line.Quantity == 0 && (line.AmountBeforeTax ?? 0) == 0 && (line.TaxAmount ?? 0) == 0)
                {
                    lines.Add(new(invoice.InvoiceId, line.LineId, invoice.Identity.Number, date, line.Name, line.Unit, 0, line.UnitPrice,
                        null, null, line.Name, line.Unit, 0, null, 0, StockAllocationKind.Skipped));
                    continue;
                }
                if (held.GetValueOrDefault(line.LineId) is not { } heldLine)
                {
                    if (quantity <= 0) continue;
                    // A purchase line stays (its invoice total must still add up); a sales line MISA's voucher lacks is left out,
                    // e.g. 1889 whose lines MISA holds once in "1550+1889".
                    if (purchase) unpaired.Add($"HĐ {invoice.Identity.Number}: {line.Name.Trim()} ({line.Unit.Trim()})");
                    else lines.Add(new(invoice.InvoiceId, line.LineId, invoice.Identity.Number, date, line.Name, line.Unit, quantity,
                        line.UnitPrice, null, null, line.Name, line.Unit, 0, null, 0, StockAllocationKind.Skipped));
                    continue;
                }
                var matched = Find(catalog, line.Name, line.Unit);
                var target = resolved.GetValueOrDefault(heldLine.Code);
                used[heldLine.Code] = target;
                if (target is null || byCode.GetValueOrDefault(target) is not { } item)
                {
                    // New-code step: no code, and MISA's name for the goods so the code the tool creates (or created on purchase) is found.
                    var misaName = names.GetValueOrDefault(heldLine.Code) ?? heldLine.Name;
                    var name = misaName.Trim().Length == 0 || ItemCatalogStore.SameItemName(line.Name, misaName) ? line.Name : misaName;
                    lines.Add(new(invoice.InvoiceId, line.LineId, invoice.Identity.Number, date, line.Name, line.Unit, quantity, line.UnitPrice,
                        matched?.Code, heldLine.Code, name, line.Unit, quantity, line.UnitPrice, heldLine.StockQuantity,
                        StockAllocationKind.Reference, NewItem: true));
                    continue;
                }
                var (unit, entered, price) = Entered(line, heldLine, item);
                lines.Add(new(invoice.InvoiceId, line.LineId, invoice.Identity.Number, date, line.Name, line.Unit, quantity, line.UnitPrice,
                    matched?.Code, item.Code, EnteredName(line, matched, item), unit, entered, price, heldLine.StockQuantity,
                    StockAllocationKind.Reference));
            }
        }
        return new(lines, missing, unpaired, used);
    }

    /// <summary>
    /// The invoice's own unit and price when MISA kept them, otherwise MISA's unit, quantity and price (250 kg as 0,25 Tấn). A unit
    /// the catalog registers with a wrong kg/tấn ratio is entered in the main unit instead, as stock balancing does.
    /// </summary>
    private static (string Unit, decimal Quantity, decimal? UnitPrice) Entered(InvoiceLine line, ReferenceLine held, ItemCatalogEntry item)
    {
        var result = ItemCatalogStore.NameKey(line.Unit) == ItemCatalogStore.NameKey(held.Unit) && line.Quantity == held.Quantity
            ? (line.Unit, held.Quantity, line.UnitPrice)
            : (held.Unit, held.Quantity, held.UnitPrice != 0 ? held.UnitPrice
                : line.AmountBeforeTax is { } amount ? decimal.Round(amount / held.Quantity, 4) : line.UnitPrice);
        if (StockUnits.WrongWeightRate(item) && ItemCatalogStore.NameKey(result.Item1) == ItemCatalogStore.NameKey(item.ConversionUnit)
            && StockBalancer.Entered(line with { Unit = result.Item1, Quantity = result.Item2, UnitPrice = result.Item3 }, item) is { } main)
            result = main;
        return (result.Item1, Plain(result.Item2), result.Item3 is { } value ? Plain(value) : null);
    }

    /// <summary>The value without trailing zeros (0.25000000000 → 0.25).</summary>
    public static decimal Plain(decimal value) => value / 1.0000000000000000000000000000m;

    // MISA shows the code's own name once it is chosen and the tool reads it back against the line's name.
    private static string EnteredName(InvoiceLine line, ItemCatalogEntry? matched, ItemCatalogEntry item)
        => item.Name.Trim().Length == 0 || matched is not null && string.Equals(matched.Code, item.Code, StringComparison.OrdinalIgnoreCase)
            || ItemCatalogStore.SameItemName(line.Name, item.Name) ? line.Name : item.Name;

    private static Dictionary<string, ItemCatalogEntry> Catalog(ItemCatalogStore catalog)
        => catalog.Snapshot().GroupBy(item => item.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

    private static ItemCatalogEntry? Find(ItemCatalogStore catalog, string name, string unit)
    {
        try { return catalog.Find(name, unit, allowKgToTon: true); }
        catch (AutomationException) { return null; }
    }
}
