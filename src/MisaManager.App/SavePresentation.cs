using System.IO;
using System.Windows;
using Microsoft.Win32;
using MisaManager.Automation;
using MisaManager.Core;
using MisaManager.Import;

namespace MisaManager.App;

// ••• → Nạp save 21/12/2026: one zip (save.json + every file) sets the company up to enter everything from the first invoice.
public partial class MainWindow
{
    private const string SaveName = "21/12/2026";
    private const string SaveFilePrefix = "MisaManager save 21-12-2026";

    private static string AppDataRoot => ((App)Application.Current).Services.Companies.Root;
    private static string SaveRoot => Path.Combine(AppDataRoot, "saves");
    private static string KeptSavePath => Path.Combine(SaveRoot, SaveFilePrefix + ".zip");
    // Written before the restart into the save's company; the new window applies the save once and deletes it.
    private static string PendingSavePath => Path.Combine(AppDataRoot, "pending-save.txt");

    private async void LoadSave_Click(object sender, RoutedEventArgs e)
    {
        if (!workflow.CanEditSource || importModel.IsBusy) return;
        var zip = FindSave() ?? PickSave();
        if (zip is null) return;
        var services = ((App)Application.Current).Services;
        try
        {
            var manifest = SavePackage.ReadManifest(zip);
            var companies = services.Companies;
            var company = companies.Companies.FirstOrDefault(item => item.Id == manifest.Company)
                ?? throw new InvalidDataException($"Bộ save dành cho công ty '{manifest.Company}' chưa có trong tool.");
            if (MessageBox.Show(this,
                    $"Nạp save {manifest.Name} cho công ty {company.Name}?\n\n"
                    + "• Thay danh mục mã hàng, nhóm VTHH, khách hàng, nhà cung cấp, tồn kho đầu kỳ và dữ liệu MISA mẫu bằng file trong save\n"
                    + "• Mở hóa đơn mua vào và bán ra của save, lấy mã hàng theo dữ liệu MISA mẫu (không cân đối kho), tick sẵn mọi hóa đơn\n"
                    + "• Bật Tự thêm mã hàng mới và Tự thêm khách hàng mới; chọn mã dùng khi trùng tên theo MISA mẫu\n"
                    + (manifest.ClearHistory ? "• Chạy từ đầu: xóa lịch sử nhập của tool (mọi công ty) và danh sách hóa đơn đã ghi sổ\n" : "")
                    + "\nChỉ dùng với MISA chưa nhập hóa đơn nào của save này. Sau đó bấm Thêm vào MISA ở Mua hàng, xong chuyển sang Bán hàng và bấm lại."
                    + (company.Id == companies.Active.Id ? "" : $"\n\nTool sẽ chuyển sang công ty {company.Name} và mở lại."),
                    "Nạp save " + manifest.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            var kept = KeepSave(zip);
            if (company.Id != companies.Active.Id)
            {
                File.WriteAllText(PendingSavePath, kept);
                companies.Select(company.Id);
                Restart();
                return;
            }
            await ApplySaveAsync(kept);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            StatusLabel.Text = "Không nạp được save: " + error.Message;
        }
    }

    /// <summary>The kept copy, else the newest downloaded save in Downloads, Desktop or Documents.</summary>
    private static string? FindSave()
    {
        if (File.Exists(KeptSavePath)) return KeptSavePath;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] folders = [Path.Combine(profile, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)];
        return folders.Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, SaveFilePrefix + "*.zip"))
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    private string? PickSave()
    {
        var dialog = new OpenFileDialog { Filter = "Bộ save MisaManager (*.zip)|*.zip", CheckFileExists = true, Multiselect = false,
            Title = $"Chọn file bộ save {SaveName} ({SaveFilePrefix}.zip)",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    // Kept with the app data, so the next load needs no file.
    private static string KeepSave(string zip)
    {
        Directory.CreateDirectory(SaveRoot);
        if (!string.Equals(Path.GetFullPath(zip), Path.GetFullPath(KeptSavePath), StringComparison.OrdinalIgnoreCase))
            File.Copy(zip, KeptSavePath, overwrite: true);
        return KeptSavePath;
    }

    /// <summary>A save the previous window asked for before restarting into its company; removed so it applies once.</summary>
    private static string? TakePendingSave()
    {
        if (!File.Exists(PendingSavePath)) return null;
        var path = File.ReadAllText(PendingSavePath).Trim();
        File.Delete(PendingSavePath);
        return path.Length > 0 && File.Exists(path) ? path : null;
    }

    private async Task ApplySaveAsync(string zip)
    {
        var services = ((App)Application.Current).Services;
        if (!workflow.CanEditSource || importModel.IsBusy)
        {
            StatusLabel.Text = "Đang chạy: dừng lần nhập hiện tại rồi nạp lại save.";
            return;
        }
        StatusLabel.ToolTip = null;
        try
        {
            StatusLabel.Text = "Đang giải nén bộ save...";
            var save = await Task.Run(() => SavePackage.Extract(zip, Path.Combine(SaveRoot, SaveFilePrefix)));
            var manifest = save.Manifest;
            if (manifest.Company != services.Companies.Active.Id)
                throw new InvalidDataException($"Bộ save dành cho công ty '{manifest.Company}', tool đang chọn {services.Companies.Active.Name}.");
            var reader = services.WorkbookReader;
            importModel.Reset();
            ClearImportResult();
            workflow.SetCheckedMany([]);
            services.ImportSessions.Clear();
            services.PurchaseImportSessions.Clear();
            if (manifest.ClearHistory)
            {
                StatusLabel.Text = "Đang xóa lịch sử nhập để chạy từ đầu...";
                await workflow.DeleteAllProfileHistoryAsync();
                await Task.Run(services.PostedInvoices.Clear);
                await Task.Run(services.PostedPurchases.Clear);
            }
            StatusLabel.Text = "Đang nạp danh mục của save...";
            if (save.PathOf(files => files.ItemCatalog) is { } catalog)
            {
                var items = await ItemCatalogWorkbook.ReadAsync(reader, catalog);
                await Task.Run(() => services.ItemCatalog.Import(items, catalog));
            }
            if (save.PathOf(files => files.ItemGroups) is { } groups)
            {
                var entries = await ItemGroupWorkbook.ReadAsync(reader, groups);
                await Task.Run(() => services.ItemGroups.Replace(entries, groups));
            }
            foreach (var (role, path) in new[] { (PartyRole.Customer, save.PathOf(files => files.Customers)),
                         (PartyRole.Supplier, save.PathOf(files => files.Suppliers)) })
            {
                if (path is null) continue;
                var entries = await PartyCatalogWorkbook.ReadAsync(reader, path, role);
                await Task.Run(() => services.PartyCatalog.Replace(role, entries, path));
            }
            if (save.PathOf(files => files.OpeningStock) is { } opening)
            {
                var (entries, asOf) = await OpeningStockWorkbook.ReadAsync(reader, opening);
                await Task.Run(() => services.OpeningStock.Replace(entries, asOf, opening));
            }
            if (save.PathOf(files => files.Reference) is { } reference)
            {
                StatusLabel.Text = "Đang đọc dữ liệu MISA mẫu...";
                var (vouchers, items) = await Task.Run(() => MisaDataExport.Read(reference));
                await Task.Run(() => services.ReferenceVouchers.Replace(vouchers, items, reference));
            }
            if (manifest.PreferReferenceCodes)
            {
                var (vouchers, items) = (services.ReferenceVouchers.Snapshot(), services.ReferenceVouchers.Items);
                services.ItemCatalog.SetPreferred(await Task.Run(() => ReferenceCoding.PreferredCodes(services.ItemCatalog, vouchers, items)));
            }
            services.AllowItemCreation = manifest.AllowItemCreation;
            services.AllowPartyCreation = manifest.AllowPartyCreation;
            RefreshCatalogLabel();
            RefreshPartyLabel();
            // Purchases first: MISA needs the goods bought before they are sold.
            var purchases = await OpenSaveInvoicesAsync(VoucherKind.Purchase, save.PathOf(files => files.Purchases));
            var sales = await OpenSaveInvoicesAsync(VoucherKind.Sales, save.PathOf(files => files.Sales));
            if (purchases.Count > 0) await SwitchModeAsync(VoucherKind.Purchase, cost: false);
            StatusLabel.Text = $"Đã nạp save {manifest.Name}: {purchases.Count:N0} hóa đơn mua vào và {sales.Count:N0} hóa đơn bán ra đã tick, "
                + "mã hàng theo dữ liệu MISA mẫu. Bấm Thêm vào MISA ở Mua hàng; xong chuyển sang Bán hàng và bấm lại (rê chuột để xem chi tiết).";
            StatusLabel.ToolTip = string.Join("\n\n", new[] { purchases.Detail, sales.Detail }.Where(detail => detail.Length > 0));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            StatusLabel.Text = "Không nạp được save: " + error.Message;
        }
    }

    /// <summary>Opens the save's invoice file in that mode (the reference data codes it) and ticks every invoice not yet entered.</summary>
    private async Task<(int Count, string Detail)> OpenSaveInvoicesAsync(VoucherKind kind, string? path)
    {
        if (path is null) return (0, "");
        await SwitchModeAsync(kind, cost: false);
        if (mode != kind || fuelCostMode) throw new InvalidOperationException("Không chuyển được sang " + Label(kind) + ".");
        await OpenWorkbookAsync(path);
        var note = StatusLabel.Text;
        if (importModel.Result is not { } loaded || !IsCodedWorkbook(loaded.Source.FilePath))
            throw new InvalidDataException($"Không lấy được mã hàng cho hóa đơn {Label(kind)} ({Path.GetFileName(path)}): {note}");
        workflow.SetCheckedMany(workflow.PendingInvoices.Select(invoice => invoice.Fingerprint));
        await ImportSessions.SaveCheckedAsync(CheckedFingerprints());
        RefreshChecked();
        var detail = StatusLabel.ToolTip as string ?? "";
        return (workflow.CheckedCount, $"{char.ToUpperInvariant(Label(kind)[0])}{Label(kind)[1..]}: {note}" + (detail.Length > 0 ? "\n" + detail : ""));
    }

    private static string Label(VoucherKind kind) => kind == VoucherKind.Purchase ? "mua vào" : "bán ra";
}
