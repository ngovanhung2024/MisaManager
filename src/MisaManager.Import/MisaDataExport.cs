using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using MisaManager.Core;

namespace MisaManager.Import;

/// <summary>
/// Reads MISA's "Xuất khẩu dữ liệu" file (DataSetImportExport XML, or the zip holding it): the sales vouchers (SAVoucher/
/// SAVoucherDetail) and purchase vouchers (PUVoucher/PUInvoice/PUVoucherDetail) with the item code, unit and quantity of every
/// goods line. Only these tables are kept; the file also carries the whole ledger.
/// </summary>
public static class MisaDataExport
{
    private static readonly HashSet<string> Tables = new(StringComparer.Ordinal)
    {
        "Unit", "InventoryItem", "SAVoucher", "SAVoucherDetail", "PUVoucher", "PUInvoice", "PUVoucherDetail"
    };

    public static (IReadOnlyList<ReferenceVoucher> Vouchers, IReadOnlyList<ReferenceItem> Items) Read(string path,
        CancellationToken token = default)
    {
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var file = File.OpenRead(path);
            return Read(file, token);
        }
        using var archive = ZipFile.OpenRead(path);
        var entries = archive.Entries.Where(entry => entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1)
            throw new InvalidDataException($"File zip phải chứa đúng một file .xml dữ liệu xuất khẩu MISA (đang có {entries.Length}).");
        using var stream = entries[0].Open();
        return Read(stream, token);
    }

    public static (IReadOnlyList<ReferenceVoucher> Vouchers, IReadOnlyList<ReferenceItem> Items) Read(Stream stream,
        CancellationToken token = default)
    {
        var rows = Tables.ToDictionary(table => table, _ => new List<Dictionary<string, string>>(), StringComparer.Ordinal);
        using (var reader = XmlReader.Create(stream, new XmlReaderSettings
               { IgnoreWhitespace = true, IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit }))
        {
            reader.MoveToContent();
            if (reader.LocalName != "DataSetImportExport")
                throw new InvalidDataException("File không phải dữ liệu xuất khẩu của MISA (thiếu DataSetImportExport).");
            reader.Read();
            while (!reader.EOF)
            {
                token.ThrowIfCancellationRequested();
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1) { reader.Read(); continue; }
                if (!rows.TryGetValue(reader.LocalName, out var table)) { reader.Skip(); continue; }
                // ReadFrom leaves the reader on the next node.
                var element = (XElement)XNode.ReadFrom(reader);
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var child in element.Elements()) row[child.Name.LocalName] = child.Value;
                table.Add(row);
            }
        }
        string Get(Dictionary<string, string> row, string field) => row.TryGetValue(field, out var value) ? value.Trim() : "";
        // MISA writes "250.00000000"; trailing zeros would carry into converted quantities the importer then rejects.
        decimal Number(Dictionary<string, string> row, string field)
            => decimal.TryParse(Get(row, field), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? ReferenceCoding.Plain(value) : 0;
        DateOnly? Date(Dictionary<string, string> row, params string[] fields)
        {
            foreach (var field in fields)
                if (DateTime.TryParse(Get(row, field), CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                    return DateOnly.FromDateTime(value);
            return null;
        }

        var units = rows["Unit"].GroupBy(row => Get(row, "UnitID")).ToDictionary(group => group.Key, group => Get(group.First(), "UnitName"));
        var items = rows["InventoryItem"].GroupBy(row => Get(row, "InventoryItemID")).ToDictionary(group => group.Key, group => group.First());
        string Unit(string id) => units.GetValueOrDefault(id) ?? "";
        IReadOnlyList<ReferenceLine> Lines(IEnumerable<Dictionary<string, string>> details) => [.. details
            .Where(detail => items.ContainsKey(Get(detail, "InventoryItemID")))
            .OrderBy(detail => (int)Number(detail, "SortOrder"))
            .Select(detail =>
            {
                var item = items[Get(detail, "InventoryItemID")];
                var quantity = Number(detail, "Quantity");
                // Older rows leave MainQuantity empty when the line is in the main unit.
                var main = Get(detail, "MainQuantity").Length > 0 ? Number(detail, "MainQuantity") : quantity;
                return new ReferenceLine(Get(item, "InventoryItemCode"), Get(detail, "Description"), Unit(Get(detail, "UnitID")),
                    quantity, Number(detail, "UnitPrice"), Number(detail, "Amount"), main);
            })];

        var vouchers = new List<ReferenceVoucher>();
        var salesLines = rows["SAVoucherDetail"].ToLookup(row => Get(row, "RefID"));
        foreach (var voucher in rows["SAVoucher"])
        {
            if (Date(voucher, "PostedDate", "RefDate", "InvDate") is not { } date) continue;
            var lines = Lines(salesLines[Get(voucher, "RefID")]);
            if (lines.Count == 0 || Get(voucher, "InvNo").Length == 0) continue;
            vouchers.Add(new(false, Get(voucher, "RefNoFinance"), "", Get(voucher, "InvSeries"), Get(voucher, "InvNo"), date, lines));
        }
        var invoices = rows["PUInvoice"].GroupBy(row => Get(row, "RefID")).ToDictionary(group => group.Key, group => group.First());
        var purchaseLines = rows["PUVoucherDetail"].ToLookup(row => Get(row, "RefID"));
        foreach (var voucher in rows["PUVoucher"])
        {
            if (Date(voucher, "PostedDate", "RefDate") is not { } date) continue;
            var details = purchaseLines[Get(voucher, "RefID")].ToArray();
            var invoice = invoices.GetValueOrDefault(Get(voucher, "PUInvoiceRefID"));
            string Field(string name) => invoice is not null && Get(invoice, name).Length > 0 ? Get(invoice, name)
                : details.Select(detail => Get(detail, name)).FirstOrDefault(value => value.Length > 0) ?? "";
            var lines = Lines(details);
            var number = Field("InvNo");
            if (lines.Count == 0 || number.Length == 0) continue;
            var tax = invoice is not null ? Get(invoice, "AccountObjectTaxCode") : "";
            vouchers.Add(new(true, Get(voucher, "RefNoFinance"), tax, Field("InvSeries"), number, date, lines));
        }
        if (rows["SAVoucher"].Count == 0 && rows["PUVoucher"].Count == 0)
            throw new InvalidDataException("File dữ liệu xuất khẩu MISA không có chứng từ bán hàng hay mua hàng nào.");
        var catalog = items.Values.Select(item => new ReferenceItem(Get(item, "InventoryItemCode"), Get(item, "InventoryItemName"),
                Unit(Get(item, "UnitID"))))
            .Where(item => item.Code.Length > 0).ToArray();
        return ([.. vouchers.OrderBy(voucher => voucher.Date).ThenBy(voucher => voucher.Purchase)], catalog);
    }
}
