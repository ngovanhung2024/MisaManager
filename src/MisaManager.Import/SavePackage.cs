using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MisaManager.Import;

/// <summary>File names (inside the save zip) of what a save loads; a missing one is left as it is in the tool.</summary>
public sealed record SaveFiles(string? ItemCatalog = null, string? ItemGroups = null, string? Customers = null, string? Suppliers = null,
    string? OpeningStock = null, string? Reference = null, string? Purchases = null, string? Sales = null)
{
    [JsonIgnore]
    public IEnumerable<string> Names => new[] { ItemCatalog, ItemGroups, Customers, Suppliers, OpeningStock, Reference, Purchases, Sales }
        .OfType<string>().Where(name => name.Length > 0);
}

/// <summary>
/// <c>save.json</c> of a save. <see cref="ClearHistory"/>: start with no invoice entered (the tool's history and the posted lists
/// are emptied). <see cref="PreferReferenceCodes"/>: "Chọn mã dùng khi trùng tên" follows the reference MISA data.
/// </summary>
public sealed record SaveManifest(int SchemaVersion, string Name, string Company, SaveFiles Files, bool AllowItemCreation = true,
    bool AllowPartyCreation = true, bool PreferReferenceCodes = true, bool ClearHistory = true);

/// <summary>
/// A "save": one zip holding <c>save.json</c> and every file the tool loads for one company (catalogs, opening stock, the reference
/// MISA data and both invoice files), so a single menu click sets the tool up to enter everything from the first invoice.
/// </summary>
public sealed record SavePackage(SaveManifest Manifest, string Folder)
{
    public const string ManifestName = "save.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Full path of a file of the save; null when the save does not carry it.</summary>
    public string? PathOf(Func<SaveFiles, string?> pick) => pick(Manifest.Files) is { Length: > 0 } name ? Path.Combine(Folder, name) : null;

    public static SaveManifest ReadManifest(string zipPath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        return ReadManifest(archive);
    }

    /// <summary>Unpacks the save into <paramref name="folder"/>, replacing what an earlier copy left there.</summary>
    public static SavePackage Extract(string zipPath, string folder)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var manifest = ReadManifest(archive);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        foreach (var name in manifest.Files.Names.Distinct(StringComparer.OrdinalIgnoreCase))
            Entry(archive, name).ExtractToFile(Path.Combine(folder, name), overwrite: true);
        return new(manifest, folder);
    }

    public static void Write(string zipPath, SaveManifest manifest, string sourceFolder)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var name in manifest.Files.Names.Distinct(StringComparer.OrdinalIgnoreCase))
            archive.CreateEntryFromFile(Path.Combine(sourceFolder, Plain(name)), name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(archive.CreateEntry(ManifestName).Open());
        writer.Write(JsonSerializer.Serialize(manifest, Json));
    }

    private static SaveManifest ReadManifest(ZipArchive archive)
    {
        using var reader = new StreamReader(Entry(archive, ManifestName).Open());
        SaveManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<SaveManifest>(reader.ReadToEnd(), Json); }
        catch (JsonException error) { throw new InvalidDataException("File save.json của bộ save bị hỏng: " + error.Message); }
        if (manifest is null || manifest.SchemaVersion != 1 || string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.Company)
            || manifest.Files is null)
            throw new InvalidDataException("File save.json của bộ save thiếu tên, công ty hoặc danh sách file.");
        foreach (var name in manifest.Files.Names) Entry(archive, Plain(name));
        return manifest;
    }

    // Files sit at the root of the zip: a path would let a save write outside its folder.
    private static string Plain(string name)
        => name.IndexOfAny(['/', '\\', ':']) < 0 && name != "." && name != ".." && name.Trim().Length > 0
            ? name : throw new InvalidDataException($"Tên file '{name}' trong bộ save không hợp lệ.");

    private static ZipArchiveEntry Entry(ZipArchive archive, string name)
        => archive.Entries.SingleOrDefault(entry => string.Equals(entry.FullName, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Bộ save thiếu file '{name}'.");
}
