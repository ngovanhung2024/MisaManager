using System.IO.Compression;
using System.Text;
using MisaManager.Core.Tests.TestData;
using MisaManager.Import;

namespace MisaManager.Core.Tests;

public sealed class ReferenceVoucherTests : IDisposable
{
    private readonly TempDirectory temp = new();
    private static readonly DateOnly Day = new(2026, 1, 15);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => temp.Dispose();

    private const string Units = "33333333-0000-0000-0000-0000000000";

    /// <summary>Shape of MISA's "Xuất khẩu dữ liệu" file: the schema first, then one element per table row.</summary>
    private static string Export(string rows) => """
        <?xml version="1.0" standalone="yes"?>
        <DataSetImportExport xmlns="http://tempuri.org/DataSetImportExport.xsd">
          <xs:schema id="DataSetImportExport" xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Unit" /></xs:schema>
          <Unit><UnitID>u-kg</UnitID><UnitName>kg</UnitName></Unit>
          <Unit><UnitID>u-tan</UnitID><UnitName>Tấn</UnitName></Unit>
          <Unit><UnitID>u-chai</UnitID><UnitName>Chai</UnitName></Unit>
          <InventoryItem><InventoryItemID>i-95</InventoryItemID><InventoryItemCode>HH_95</InventoryItemCode><InventoryItemName>Phân Ure Đạm Phú Mỹ</InventoryItemName><UnitID>u-tan</UnitID></InventoryItem>
          <InventoryItem><InventoryItemID>i-69</InventoryItemID><InventoryItemCode>HH_69</InventoryItemCode><InventoryItemName>Chani 300EC - 100ml</InventoryItemName><UnitID>u-chai</UnitID></InventoryItem>
          <Account><AccountNumber>1561</AccountNumber></Account>
        """ + rows + "\n</DataSetImportExport>";

    private const string SalesRows = """
          <SAVoucherDetail><RefID>s-1</RefID><InventoryItemID>i-69</InventoryItemID><Description>Chani 300EC - 100ml</Description><UnitID>u-chai</UnitID><Quantity>18.00000000</Quantity><UnitPrice>20952.380000</UnitPrice><Amount>377143.0000</Amount><SortOrder>2</SortOrder></SAVoucherDetail>
          <SAVoucherDetail><RefID>s-1</RefID><InventoryItemID>i-95</InventoryItemID><Description>Phân Ure Đạm Phú Mỹ</Description><UnitID>u-kg</UnitID><Quantity>250.00000000</Quantity><UnitPrice>12400.000000</UnitPrice><Amount>3100000.0000</Amount><MainQuantity>0.25000000</MainQuantity><SortOrder>1</SortOrder></SAVoucherDetail>
          <SAVoucher><RefID>s-1</RefID><RefNoFinance>PT06433</RefNoFinance><InvNo>1786</InvNo><InvSeries>C26MLV</InvSeries><PostedDate>2026-10-01T00:00:00</PostedDate></SAVoucher>
          <PUInvoice><RefID>pi-1</RefID><AccountObjectTaxCode>0400100305</AccountObjectTaxCode><InvNo>1470</InvNo></PUInvoice>
          <PUVoucher><RefID>p-1</RefID><RefNoFinance>NK00713</RefNoFinance><PUInvoiceRefID>pi-1</PUInvoiceRefID><PostedDate>2026-12-16T00:00:00</PostedDate></PUVoucher>
          <PUVoucherDetail><RefID>p-1</RefID><InventoryItemID>i-95</InventoryItemID><Description>Phân Ure</Description><UnitID>u-tan</UnitID><Quantity>2.00000000</Quantity><UnitPrice>12000000.000000</UnitPrice><Amount>24000000.0000</Amount><MainQuantity>2.00000000</MainQuantity><InvSeries>C26TNT</InvSeries><SortOrder>1</SortOrder></PUVoucherDetail>
        """;

    [Fact]
    public void MisaExportGivesEveryGoodsLineWithItsCodeUnitAndMainQuantity()
    {
        var path = temp.Combine("Du lieu xuat khau.xml");
        File.WriteAllText(path, Export(SalesRows), new UTF8Encoding(false));

        var (vouchers, items) = MisaDataExport.Read(path, Token);

        var sale = Assert.Single(vouchers, voucher => !voucher.Purchase);
        Assert.Equal(("PT06433", "C26MLV", "1786", new DateOnly(2026, 10, 1)), (sale.Voucher, sale.Series, sale.Number, sale.Date));
        Assert.Equal([new ReferenceLine("HH_95", "Phân Ure Đạm Phú Mỹ", "kg", 250, 12400, 3_100_000, 0.25m),
            new ReferenceLine("HH_69", "Chani 300EC - 100ml", "Chai", 18, 20952.38m, 377_143, 18)], sale.Lines);
        var purchase = Assert.Single(vouchers, voucher => voucher.Purchase);
        // PUInvoice has no series here; the detail row carries it.
        Assert.Equal(("0400100305", "C26TNT", "1470", "HH_95"), (purchase.TaxCode, purchase.Series, purchase.Number, purchase.Lines[0].Code));
        Assert.Contains(new ReferenceItem("HH_69", "Chani 300EC - 100ml", "Chai"), items);
    }

    [Fact]
    public void ZippedExportIsReadLikeTheXml()
    {
        var path = temp.Combine("Du lieu xuat khau.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("Du lieu xuat khau.xml").Open(), new UTF8Encoding(false)))
            writer.Write(Export(SalesRows));

        Assert.Equal(2, MisaDataExport.Read(path, Token).Vouchers.Count);
    }

    [Fact]
    public void FileWithoutVouchersIsRejected()
    {
        var path = temp.Combine("x.xml");
        File.WriteAllText(path, Export(""), new UTF8Encoding(false));

        Assert.Throws<InvalidDataException>(() => MisaDataExport.Read(path, Token));
    }

    [Fact]
    public void StoreSurvivesReloadAndClear()
    {
        var path = temp.Combine("state", "reference-vouchers.json");
        new ReferenceVoucherStore(path).Replace([Voucher("1786", 0, Held("HH_95", "kg", 250, 0.25m))], [new("HH_95", "Phân Ure", "Tấn")],
            "Du lieu xuat khau.zip");

        var reloaded = new ReferenceVoucherStore(path);
        Assert.Equal(("Du lieu xuat khau.zip", "HH_95", "Phân Ure"),
            (reloaded.Source, reloaded.Snapshot().Single().Lines.Single().Code, reloaded.Items.Single().Name));
        reloaded.Clear();
        Assert.Equal(0, new ReferenceVoucherStore(path).Count);
    }

    private static ReferenceLine Held(string code, string unit, decimal quantity, decimal? stock = null, string name = "", decimal amount = 0)
        => new(code, name, unit, quantity, 0, amount, stock ?? quantity);

    private static ReferenceVoucher Voucher(string number, int day, params ReferenceLine[] lines)
        => new(false, "BH" + number, "", "1C26MLV", number, Day.AddDays(day), lines);

    private static InvoiceDocument Invoice(string number, int day, params (string Name, string Unit, decimal Quantity)[] lines)
    {
        var date = Day.AddDays(day);
        var built = new InvoiceBuilder().WithNumber(number).WithIssued(date)
            .WithLines([.. lines.Select((line, index) => InvoiceBuilder.Line(index, line.Name, line.Unit, line.Quantity, 10_000m))]).Build();
        return built with { InvoiceId = "invoice-" + number };
    }

    [Fact]
    public void LinesPairByPositionThenByQuantity()
    {
        // MISA holds 760 and its adjustment 1425 as one voucher without the 1 kg line they cancel.
        var codes = new ReferenceCodes([Voucher("760+1425", 0, Held("HH_150", "kg", 250), Held("HH_129", "kg", 150))], purchase: false);
        var invoice = Invoice("0760", 0, ("Đầu Trâu NPK 16-16-8+6S", "Kg", 250), ("Phân NPK 16-16-8+13S+TE Phú Mỹ", "kg", 1),
            ("Phân NPK Việt Nhật 16-16-8+13S", "Kg", 150));

        var held = codes.Match(invoice);

        Assert.Equal("HH_150", held[invoice.Lines[0].LineId].Code);
        Assert.False(held.ContainsKey(invoice.Lines[1].LineId));
        Assert.Equal("HH_129", held[invoice.Lines[2].LineId].Code);
    }

    [Fact]
    public void WeightInAnotherUnitIsTheSameQuantity()
    {
        var codes = new ReferenceCodes([Voucher("31", 0, Held("HH_307", "Tấn", 0.1m))], purchase: false);
        var invoice = Invoice("31", 0, ("Phân NPK 20-5-5+TE Phú Mỹ(bao 25kg)", "kg", 100));

        Assert.Equal("HH_307", codes.Match(invoice)[invoice.Lines[0].LineId].Code);
    }

    [Fact]
    public void VoucherForTwoInvoicesGivesItsLinesOnce()
    {
        var codes = new ReferenceCodes([Voucher("1550+1889", 0, Held("HH_150", "kg", 150))], purchase: false);
        var first = Invoice("1550", 0, ("Đầu Trâu NPK 16-16-8+6S", "Kg", 150));
        var second = Invoice("1889", 60, ("Đầu Trâu NPK 16-16-8+6S", "Kg", 150));

        Assert.Single(codes.Match(first));
        Assert.Empty(codes.Match(second));
    }

    [Fact]
    public void OtherSeriesOrSellerIsAnotherInvoice()
    {
        var sales = new ReferenceCodes([Voucher("31", 0, Held("HH_307", "kg", 100)) with { Series = "C25MLV" }], purchase: false);
        Assert.Empty(sales.Match(Invoice("31", 0, ("Phân NPK 20-5-5", "kg", 100))));

        var purchase = Invoice("31", 0, ("Phân NPK 20-5-5", "kg", 100));
        var seller = purchase.Seller.TaxCode;
        var purchases = new ReferenceCodes([Voucher("31", 0, Held("HH_307", "kg", 100)) with { Purchase = true, TaxCode = "0400100305" },
            Voucher("31", 0, Held("HH_308", "kg", 100)) with { Purchase = true, TaxCode = seller + "-001" }], purchase: true);
        Assert.Equal("HH_308", Assert.Single(purchases.Match(purchase)).Value.Code);
    }

    private ItemCatalogStore Catalog(params ItemCatalogEntry[] entries)
    {
        var store = new ItemCatalogStore(temp.Combine("state", "item-catalog.json"));
        store.Import(entries, temp.Combine("export.xlsx"));
        return store;
    }

    [Fact]
    public void ReferenceCodeWinsOverTheNameWithoutLookingAtStock()
    {
        var catalog = Catalog(new ItemCatalogEntry("HH_150", "Đầu Trâu NPK 16-16-8+6S", "kg"),
            new ItemCatalogEntry("HH_151", "Đầu Trâu NPK 16-16-8+6S (ĐN)", "kg"),
            new ItemCatalogEntry("HH_307", "Phân NPK 20-5-5+TE Phú Mỹ (Bao 25kg)", "Tấn", "kg", ConversionRate: 1, ConversionOperation: "/"));
        var sales = new[]
        {
            Invoice("10", 1, ("Đầu Trâu NPK 16-16-8+6S", "kg", 100), ("Phân NPK 20-5-5+TE Phú Mỹ (Bao 25kg)", "kg", 100)),
            Invoice("11", 2, ("Đầu Trâu NPK 16-16-8+6S", "kg", 50))
        };

        var plan = ReferenceCoding.Plan(catalog, sales,
            [Voucher("10", 1, Held("HH_151", "kg", 100), Held("HH_307", "Tấn", 0.1m)), Voucher("12", 5, Held("HH_150", "kg", 10))], purchase: false);

        Assert.Equal(2, plan.Lines.Count);
        Assert.All(plan.Lines, line => Assert.Equal(StockAllocationKind.Reference, line.Kind));
        Assert.Equal(("HH_151", "kg", 100m), (plan.Lines[0].Code, plan.Lines[0].Unit, plan.Lines[0].Quantity));
        // MISA holds 100 kg of a tấn item registered "1 kg = 1 tấn" as 0,1 Tấn: same amount, price per tấn.
        Assert.Equal(("HH_307", "Tấn", 0.1m, 10_000_000m), (plan.Lines[1].Code, plan.Lines[1].Unit, plan.Lines[1].Quantity, plan.Lines[1].UnitPrice));
        // Invoice 11 lies within the reference period but is not in it: untouched, the tool picks its code by name as usual.
        Assert.Equal(["11"], plan.Missing.Select(invoice => invoice.Identity.Number));
    }

    [Fact]
    public void CodeMissingFromTheCatalogGoesToTheNewCodeStepUnderMisasName()
    {
        var catalog = Catalog(new ItemCatalogEntry("HH_150", "Đầu Trâu NPK 16-16-8+6S", "kg"));

        var plan = ReferenceCoding.Plan(catalog, [Invoice("10", 1, ("Phân NPK 10.10.5 ba màu", "kg", 100))],
            [Voucher("10", 1, Held("HH_345", "kg", 100, name: "Phân NPK 10.10.5(3 màu)"))], purchase: false);

        var line = Assert.Single(plan.Lines);
        Assert.True(line.NewItem);
        Assert.Equal(("HH_345", "Phân NPK 10.10.5(3 màu)", "kg", 100m), (line.Code, line.Name, line.Unit, line.Quantity));
        Assert.Equal(["HH_345"], plan.NewCodes);
    }

    [Fact]
    public void ReferenceCodeOfOtherGoodsInTheCatalogGoesByName()
    {
        // The catalog was exported before codes changed: HH_340 is another item there, the goods are "CM GOLD 20.10.10".
        var catalog = Catalog(new ItemCatalogEntry("HH_340", "FUJI ONE 40EC-450CC PET", "Chai"),
            new ItemCatalogEntry("CM GOLD 20.10.10", "Phân NPK Cà Mau Gold 20-10-10-25kg", "Tấn", "kg", ConversionRate: 1000, ConversionOperation: "/"),
            new ItemCatalogEntry("HH_312", "Phân NPK Cà Mau 20-10-15+1Mg+TE-25kg", "Tấn", "kg", ConversionRate: 1, ConversionOperation: "/"));
        ReferenceItem[] items = [new("HH_340", "Phân NPK Cà Mau Gold 20-10-10-25kg", "Tấn"), new("HH_344", "Phân NPK Cà Mau 20-10-15+1Mg+TE-25kg", "Tấn")];

        var plan = ReferenceCoding.Plan(catalog, [Invoice("10", 1, ("Phân NPK Cà Mau Gold 20-10-10", "kg", 50), ("NPK Cà Mau 20-10-15+1Mg+TE", "kg", 100))],
            [Voucher("10", 1, Held("HH_340", "kg", 50, 0.05m), Held("HH_344", "kg", 100, 0.1m))], purchase: false, items);

        Assert.Equal([("HH_340", "CM GOLD 20.10.10"), ("HH_344", "HH_312")], plan.Renamed);
        Assert.Empty(plan.NewCodes);
        Assert.Equal(("CM GOLD 20.10.10", "kg", 50m), (plan.Lines[0].Code, plan.Lines[0].Unit, plan.Lines[0].Quantity));
        // HH_312 registers "1 kg = 1 tấn": the line goes in its main unit so MISA does not count 100 tấn.
        Assert.Equal(("HH_312", "Tấn", 0.1m, 10_000_000m), (plan.Lines[1].Code, plan.Lines[1].Unit, plan.Lines[1].Quantity, plan.Lines[1].UnitPrice));
    }

    [Fact]
    public void SalesLinesTheVoucherDoesNotHoldAreLeftOut()
    {
        var catalog = Catalog(new ItemCatalogEntry("HH_150", "Đầu Trâu NPK 16-16-8+6S", "kg"));
        var first = Invoice("1550", 0, ("Đầu Trâu NPK 16-16-8+6S", "Kg", 150));
        var second = Invoice("1889", 60, ("Đầu Trâu NPK 16-16-8+6S", "Kg", 150));

        var plan = ReferenceCoding.Plan(catalog, [second, first], [Voucher("1550+1889", 30, Held("HH_150", "kg", 150))], purchase: false);

        Assert.Equal([("1550", StockAllocationKind.Reference), ("1889", StockAllocationKind.Skipped)],
            plan.Lines.Select(line => (line.InvoiceNumber, line.Kind)));
        Assert.Equal("1889", Assert.Single(plan.Dropped).InvoiceNumber);
    }

    [Fact]
    public async Task CodedSalesWorkbookImportsWithReferenceCodesAndWithoutDroppedLines()
    {
        var day = new DateOnly(2026, 2, 3);
        var book = new WorkbookBuilder();
        var sheet = book.Sheet("HoaDon");
        sheet.Row(1, InvoiceSheet.Headers.Cast<object?>().ToArray());
        sheet.Row(2, InvoiceSheet.Line("1000", day, "Lê Thị Hương", null, null, "Chani 300EC - 100ml (ĐN Nicotex)", "Chai", 10, 20_000m));
        sheet.Row(3, InvoiceSheet.Line("1000", day, "Lê Thị Hương", null, null, "Phân NPK 10.10.5 ba màu", "kg", 100, 9_000m));
        sheet.Row(4, InvoiceSheet.Line("1000", day, "Lê Thị Hương", null, null, "Hesman 60WG 18g", "Gói", 2, 16_000m));
        var source = book.Save(temp.Combine("ban_ra.xlsx"));
        var reader = new WorkbookReader();
        var imported = await new InvoiceWorkbookImporter(reader).ImportAsync(source, null, Token);
        var catalog = Catalog(new ItemCatalogEntry("HH_69", "Chani 300EC - 100ml (ĐN)", "Chai"),
            new ItemCatalogEntry("HH_339", "Chani 300EC - 100ml (ĐN Nicotex)", "Chai"));
        var reference = new ReferenceVoucher(false, "PT1", "", "", "1000", day,
            [Held("HH_69", "Chai", 10), Held("HH_345", "kg", 100, name: "Phân NPK 10.10.5(3 màu)")]);
        var plan = ReferenceCoding.Plan(catalog, imported.Invoices, [reference], purchase: false);
        var coded = temp.Combine("ban_ra_ma_hang_misa.xlsx");

        Assert.Equal((1, true), StockBalanceWorkbook.WriteReference(await reader.ReadAsync(source, Token), imported, plan, coded, purchase: false));
        var again = await new InvoiceWorkbookImporter(reader).ImportAsync(coded, null, Token);

        var invoice = Assert.Single(again.Invoices);
        Assert.False(invoice.IsBlocked);
        Assert.Equal([("HH_69", "Chani 300EC - 100ml (ĐN Nicotex)"), ("", "Phân NPK 10.10.5(3 màu)")],
            invoice.Lines.Select(line => (line.ItemCode, line.Name)));
    }
}
