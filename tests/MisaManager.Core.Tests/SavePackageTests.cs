using System.IO.Compression;
using MisaManager.Core.Tests.TestData;
using MisaManager.Import;

namespace MisaManager.Core.Tests;

public sealed class SavePackageTests : IDisposable
{
    private readonly TempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    private static readonly SaveManifest Manifest = new(1, "21/12/2026", CompanyProfileStore.LaVietId,
        new SaveFiles(ItemCatalog: "Vat_tu.xlsx", Reference: "Du lieu xuat khau.zip", Sales: "ban_ra.xlsx"));

    private string Source()
    {
        var folder = temp.Combine("source");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Vat_tu.xlsx"), "catalog");
        File.WriteAllText(Path.Combine(folder, "Du lieu xuat khau.zip"), "reference");
        File.WriteAllText(Path.Combine(folder, "ban_ra.xlsx"), "sales");
        return folder;
    }

    [Fact]
    public void SaveRoundTripsItsManifestAndFiles()
    {
        var zip = temp.Combine("MisaManager save 21-12-2026.zip");
        SavePackage.Write(zip, Manifest, Source());
        var folder = temp.Combine("extracted");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "old.xlsx"), "left from an earlier copy");

        var save = SavePackage.Extract(zip, folder);

        Assert.Equal(Manifest, SavePackage.ReadManifest(zip));
        Assert.Equal(Manifest, save.Manifest);
        Assert.Equal("sales", File.ReadAllText(save.PathOf(files => files.Sales)!));
        Assert.Null(save.PathOf(files => files.Purchases));
        Assert.Equal(["ban_ra.xlsx", "Du lieu xuat khau.zip", "Vat_tu.xlsx"],
            Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void SaveMissingAFileItNamesIsRejected()
    {
        var zip = temp.Combine("broken.zip");
        SavePackage.Write(zip, Manifest with { Files = Manifest.Files with { Sales = null } }, Source());
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            archive.GetEntry(SavePackage.ManifestName)!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(SavePackage.ManifestName).Open());
            writer.Write("""{"schemaVersion":1,"name":"x","company":"la-viet","files":{"sales":"ban_ra.xlsx"}}""");
        }

        Assert.Contains("ban_ra.xlsx", Assert.Throws<InvalidDataException>(() => SavePackage.ReadManifest(zip)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../evil.xlsx")]
    [InlineData("sub/file.xlsx")]
    [InlineData("C:file.xlsx")]
    public void FileNamesWithPathsAreRejected(string name)
    {
        var zip = temp.Combine("evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry(name).Open().Dispose();
            using var writer = new StreamWriter(archive.CreateEntry(SavePackage.ManifestName).Open());
            writer.Write("{\"schemaVersion\":1,\"name\":\"x\",\"company\":\"la-viet\",\"files\":{\"sales\":\"" + name + "\"}}");
        }

        Assert.Throws<InvalidDataException>(() => SavePackage.Extract(zip, temp.Combine("out")));
        Assert.False(File.Exists(temp.Combine("evil.xlsx")));
    }

    [Fact]
    public void PreferredCodeOfDuplicateNamesIsTheOneTheReferenceUsedMost()
    {
        var catalog = new ItemCatalogStore(temp.Combine("state", "item-catalog.json"));
        catalog.Import([new("HH_03", "Phân kali", "kg"), new("HH_50", "Phân kali", "kg"), new("HH_120", "FUJI ONE 40EC 100CC PET", "Chai"),
            new("HH_203", "FUJI ONE 40EC-100CC PET", "Chai")], temp.Combine("export.xlsx"));
        ReferenceLine Line(string code) => new(code, "", "kg", 1, 0, 0, 1);
        var reference = new[] { new ReferenceVoucher(false, "BH1", "", "", "1", new(2026, 1, 2), [Line("HH_50"), Line("HH_50"), Line("HH_03")]) };

        var preferred = ReferenceCoding.PreferredCodes(catalog, reference, []);

        // FUJI ONE is not in the reference: it keeps the default (smallest code).
        Assert.Equal(["HH_50"], preferred);
    }

    [Fact]
    public void EmptyLineOfAReferencedInvoiceIsLeftOut()
    {
        var catalog = new ItemCatalogStore(temp.Combine("state", "item-catalog.json"));
        catalog.Import([new("HH_305", "PB_NPK 5-10-3 -25kg (bao ảnh)", "kg")], temp.Combine("export.xlsx"));
        var invoice = new InvoiceBuilder().WithNumber("199").WithIssued(new(2026, 2, 3)).WithLines(
            InvoiceBuilder.Line(0, "PB_NPK 5-10-3 -25kg (bao ảnh)", "kg", 400, 6_000m),
            InvoiceBuilder.LineRaw(1, "Phân HC Vi sinh Quế Lâm 01", "kg", 0, 3_333.33m, 0, "5%", 0, 0)).Build();
        var reference = new ReferenceVoucher(false, "PT1", "", "", "199", new(2026, 2, 3), [new("HH_305", "", "kg", 400, 6_000, 2_400_000, 400)]);

        var plan = ReferenceCoding.Plan(catalog, [invoice], [reference], purchase: false);

        Assert.Equal([("HH_305", StockAllocationKind.Reference), (null, StockAllocationKind.Skipped)], plan.Lines.Select(line => (line.Code, line.Kind)));
    }
}
