using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using MessageBox = System.Windows.MessageBox;
using Clipboard = System.Windows.Clipboard;

namespace Byteroom;

public partial class MainWindow : Window
{
    private const int MaxRows = 2000;                 // Vis maks så mange rader i lista
    private readonly ObservableCollection<FileItem> _items = new();
    private CancellationTokenSource? _cts;
    private Safety? _filter;                           // null = vis alle

    public MainWindow()
    {
        InitializeComponent();
        Grid.ItemsSource = _items;
        LoadDrives();
        // Snarvei: «Byteroom.exe --photos» åpner bildemodulen direkte.
        if (Environment.GetCommandLineArgs().Contains("--photos", StringComparer.OrdinalIgnoreCase))
            Loaded += (_, _) => OnOpenPhotos(this, new RoutedEventArgs());

        VersionText.Text = "v" + AppLinks.Version;
        UpdateAutoCheck.IsChecked = AppSettings.Current.CheckUpdatesAtStartup;
        Loaded += async (_, _) =>
        {
            Updater.CleanupAfterUpdate();
            if (Updater.StartupCheckDue) await CheckForUpdate(silent: true);
        };
    }

    // ---- Oppdatering ----

    private UpdateInfo? _update;
    private CancellationTokenSource? _updateCts;

    private async void OnCheckUpdate(object sender, RoutedEventArgs e) => await CheckForUpdate(silent: false);

    /// <summary>Ser etter ny versjon. Stille = vis bare noe hvis det faktisk finnes en ny.</summary>
    private async Task CheckForUpdate(bool silent)
    {
        if (_updateCts is not null) return;   // nedlasting pågår
        if (!silent) ShowUpdateBanner(Loc.T("Up_Checking"), canUpdate: false);
        try
        {
            _update = await Updater.CheckAsync();
            if (Updater.IsNewer(_update))
                ShowUpdateBanner(string.Format(Loc.T("Up_Available"), _update.Latest, AppLinks.Version), canUpdate: true);
            else if (!silent)
                ShowUpdateBanner(string.Format(Loc.T("Up_Latest"), AppLinks.Version), canUpdate: false);
        }
        catch
        {
            if (!silent) ShowUpdateBanner(Loc.T("Up_CheckFailed"), canUpdate: false);
        }
    }

    private void ShowUpdateBanner(string text, bool canUpdate)
    {
        UpdateText.Text = text;
        UpdateNowButton.Visibility = UpdateNotesButton.Visibility = canUpdate ? Visibility.Visible : Visibility.Collapsed;
        UpdateNowButton.IsEnabled = true;
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void OnUpdateNotes(object sender, RoutedEventArgs e) => OpenUrl(_update?.PageUrl ?? Updater.ReleasesPage);

    private void OnUpdateClose(object sender, RoutedEventArgs e)
    {
        _updateCts?.Cancel();
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    private void OnUpdateAutoToggle(object sender, RoutedEventArgs e)
    {
        bool on = UpdateAutoCheck.IsChecked == true;
        if (AppSettings.Current.CheckUpdatesAtStartup == on) return;   // settes også når vinduet åpnes
        AppSettings.Current.CheckUpdatesAtStartup = on;
        AppSettings.Current.Save();
    }

    private async void OnUpdateNow(object sender, RoutedEventArgs e)
    {
        if (_update is null || _updateCts is not null) return;
        var asset = Updater.AssetFor(_update);
        if (asset is null) { OpenUrl(_update.PageUrl); return; }   // utgivelsen mangler fila vi trenger

        bool installed = Updater.IsInstalled;
        string target = installed ? Updater.SetupDownloadPath(_update) : Updater.PortableDownloadPath;
        _updateCts = new CancellationTokenSource();
        UpdateNowButton.IsEnabled = false;
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateText.Text = string.Format(Loc.T("Up_Downloading"), _update.Latest, SizeConverter.Format(asset.Size));
        try
        {
            var progress = new Progress<double>(p => UpdateProgress.Value = p);
            await Updater.DownloadAsync(asset, target, progress, _updateCts.Token);
            UpdateText.Text = Loc.T("Up_Installing");
            if (installed) Updater.RunInstaller(target);
            else Updater.SwapPortableAndRestart(target);
            System.Windows.Application.Current.Shutdown();
        }
        catch (OperationCanceledException) { /* brukeren lukket varselet */ }
        catch (System.ComponentModel.Win32Exception)
        {
            // Brukeren svarte nei på Windows-spørsmålet om tillatelse.
            ShowUpdateBanner(Loc.T("Up_Declined"), canUpdate: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && !installed)
        {
            // Mappen kan ikke skrives til — la brukeren laste ned selv.
            ShowUpdateBanner(Loc.T("Up_ManualNeeded"), canUpdate: true);
            OpenUrl(_update.PageUrl);
        }
        catch (Exception ex)
        {
            ShowUpdateBanner(string.Format(Loc.T("Up_Failed"), ex.Message), canUpdate: true);
        }
        finally { _updateCts = null; }
    }

    // ---- Bildemodul ----

    private PhotoWindow? _photoWindow;

    private void OnOpenPhotos(object sender, RoutedEventArgs e)
    {
        if (_photoWindow is { IsLoaded: true })
        {
            _photoWindow.Activate();
            return;
        }
        // Start i valgt mappe hvis brukeren har pekt på en; ellers alle disker.
        string path = PathBox.Text.Trim();
        bool isDriveRoot = path.Length > 0 && Path.GetPathRoot(path) == path;
        _photoWindow = new PhotoWindow(isDriveRoot ? null : path) { Owner = this };
        _photoWindow.Show();
    }

    // ---- Diskliste ----

    private record DriveEntry(string RootPath, string Label, double UsedPercent, string FreeText);

    private void LoadDrives()
    {
        var entries = new List<DriveEntry>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady) continue;
            try
            {
                long total = d.TotalSize, free = d.TotalFreeSpace;
                double used = total > 0 ? (total - free) * 100.0 / total : 0;
                string name = string.IsNullOrWhiteSpace(d.VolumeLabel) ? Loc.T("Drive_LocalDisk") : d.VolumeLabel;
                string label = $"{name} ({d.Name.TrimEnd('\\')})";
                string freeText = string.Format(Loc.T("Drive_Free"), SizeConverter.Format(free), SizeConverter.Format(total));
                entries.Add(new DriveEntry(d.RootDirectory.FullName, label, used, freeText));
            }
            catch { /* hopp over disker vi ikke får lest */ }
        }
        DriveList.ItemsSource = entries;
    }

    private void OnDriveSelected(object sender, SelectionChangedEventArgs e)
    {
        if (DriveList.SelectedItem is DriveEntry d)
            PathBox.Text = d.RootPath;
    }

    // ---- Bla gjennom ----

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = Loc.T("Browse_Desc"),
            UseDescriptionForTitle = true,
        };
        if (!string.IsNullOrWhiteSpace(PathBox.Text) && Directory.Exists(PathBox.Text))
            dlg.SelectedPath = PathBox.Text;
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            PathBox.Text = dlg.SelectedPath;
    }

    // ---- Skanning ----

    private long SelectedMinBytes()
    {
        if (MinSizeBox.SelectedItem is ComboBoxItem item && long.TryParse(item.Tag?.ToString(), out long v))
            return v;
        return 0;
    }

    private async void OnScan(object sender, RoutedEventArgs e)
    {
        string root = PathBox.Text.Trim();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            MessageBox.Show(this, Loc.T("Dlg_InvalidPath_Msg"), AppLinks.AppName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        long minBytes = SelectedMinBytes();
        _items.Clear();
        _cts = new CancellationTokenSource();
        SetScanning(true);

        var found = new List<FileItem>();
        long totalBytes = 0;
        var sw = Stopwatch.StartNew();

        var progress = new Progress<(int folders, int matches, long bytes, string current)>(p =>
        {
            ScanStats.Text = string.Format(Loc.T("Scan_Progress"),
                p.folders.ToString("N0"), p.matches.ToString("N0"), SizeConverter.Format(p.bytes));
            ScanCurrent.Text = p.current;
        });
        var reporter = (IProgress<(int, int, long, string)>)progress;

        try
        {
            await Task.Run(() =>
            {
                int folders = 0, matches = 0;
                long scannedFiles = 0, lastReportAt = 0;
                var stack = new Stack<string>();
                stack.Push(root);

                while (stack.Count > 0)
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    string dir = stack.Pop();
                    folders++;

                    try
                    {
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                            stack.Push(sub);
                    }
                    catch { /* ingen tilgang — hopp over */ }

                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(dir))
                        {
                            scannedFiles++;
                            try
                            {
                                var fi = new FileInfo(file);
                                if (fi.Length >= minBytes)
                                {
                                    var item = FileItem.FromInfo(fi);
                                    item.Analysis = FileAnalyzer.Analyze(item);
                                    found.Add(item);
                                    totalBytes += fi.Length;
                                    matches++;
                                }
                            }
                            catch { /* fil forsvant eller ingen tilgang */ }
                        }
                    }
                    catch { /* ingen tilgang til mappa */ }

                    // Rapporter ofte så brukeren ser at det jobbes: hver 10. mappe eller 2000. fil
                    if (folders % 10 == 0 || scannedFiles - lastReportAt >= 2000)
                    {
                        lastReportAt = scannedFiles;
                        reporter.Report((folders, matches, totalBytes, dir));
                    }
                }
            }, _cts.Token);

            // Sorter største først og vis toppen
            found.Sort((a, b) => b.Size.CompareTo(a.Size));
            foreach (var f in found.Take(MaxRows))
                _items.Add(f);

            SortGridBySize();
            ApplyFilter();
            string secs = sw.Elapsed.TotalSeconds.ToString("0.0");
            if (found.Count == 0)
            {
                StatusText.Text = SelectedMinBytes() > 0
                    ? string.Format(Loc.T("Done_Empty_Limited"), secs, SizeConverter.Format(SelectedMinBytes()))
                    : string.Format(Loc.T("Done_Empty"), secs);
            }
            else
            {
                string shown = found.Count > MaxRows
                    ? string.Format(Loc.T("Shown_Top"), MaxRows.ToString("N0"), found.Count.ToString("N0"))
                    : string.Format(Loc.T("Shown_Count"), found.Count.ToString("N0"));
                StatusText.Text = string.Format(Loc.T("Done"), secs, shown, SizeConverter.Format(totalBytes));
            }
        }
        catch (OperationCanceledException)
        {
            found.Sort((a, b) => b.Size.CompareTo(a.Size));
            foreach (var f in found.Take(MaxRows))
                _items.Add(f);
            SortGridBySize();
            ApplyFilter();
            StatusText.Text = string.Format(Loc.T("Stopped"), _items.Count.ToString("N0"), SizeConverter.Format(totalBytes));
        }
        finally
        {
            SetScanning(false);
        }
    }

    private void SortGridBySize()
    {
        var view = CollectionViewSource.GetDefaultView(_items);
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(nameof(FileItem.Size), ListSortDirection.Descending));
        // Speil sorteringspilen i kolonneoverskriften
        foreach (var col in Grid.Columns)
            col.SortDirection = col.SortMemberPath == nameof(FileItem.Size) ? ListSortDirection.Descending : null;
    }

    private void OnStop(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetScanning(bool on)
    {
        ScanButton.IsEnabled = !on;
        StopButton.IsEnabled = on;
        ScanBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            ScanStats.Text = Loc.T("Scan_Starting");
            ScanCurrent.Text = "";
        }
    }

    // ---- Handlinger på filer ----

    private List<FileItem> Selected() => Grid.SelectedItems.Cast<FileItem>().ToList();

    private void OnRowDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => RevealInExplorer(Grid.SelectedItem as FileItem);

    private void OnOpenInExplorer(object sender, RoutedEventArgs e)
        => RevealInExplorer(Grid.SelectedItem as FileItem);

    private void RevealInExplorer(FileItem? item)
    {
        if (item is null) return;
        try
        {
            if (File.Exists(item.FullPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FullPath}\"") { UseShellExecute = true });
            else if (Directory.Exists(item.Directory))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Directory}\"") { UseShellExecute = true });
        }
        catch { /* ignorer */ }
    }

    // ---- Hurtigfilter ----

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;   // hopp over støy under oppstart
        _filter = (FilterBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "Safe" => Safety.Safe,
            "Caution" => Safety.Caution,
            "Unsafe" => Safety.Unsafe,
            "Unknown" => Safety.Unknown,
            _ => null,
        };
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var view = CollectionViewSource.GetDefaultView(_items);
        if (view is null) return;
        view.Filter = _filter is null ? null : o => o is FileItem f && f.Analysis?.Safety == _filter;
        view.Refresh();
        UpdateCountLabel();
    }

    private void UpdateCountLabel()
    {
        if (_items.Count == 0) { CountLabel.Text = ""; return; }
        int shown = _filter is null ? _items.Count : _items.Count(f => f.Analysis?.Safety == _filter);
        CountLabel.Text = shown == _items.Count
            ? string.Format(Loc.T("Count_Files"), _items.Count.ToString("N0"))
            : string.Format(Loc.T("Count_Showing"), shown.ToString("N0"), _items.Count.ToString("N0"));
    }

    // ---- Analyse / detaljpanel ----

    private void OnGridSelectionChanged(object sender, SelectionChangedEventArgs e)
        => ShowAnalysis(Grid.SelectedItem as FileItem);

    private void OnAnalyze(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is FileItem f)
            ShowAnalysis(f);
        else
            MessageBox.Show(this, Loc.T("Dlg_Analyze_Msg"), Loc.T("Dlg_Analyze_Title"),
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShowAnalysis(FileItem? f)
    {
        if (f is null)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        var a = f.Analysis ?? FileAnalyzer.Analyze(f);
        EmptyHint.Visibility = Visibility.Collapsed;
        DetailPanel.Visibility = Visibility.Visible;

        var brush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(a.Color)!;
        VerdictBadge.Background = brush;
        VerdictIcon.Text = a.Glyph;
        VerdictText.Text = a.Verdict;
        CategoryText.Text = a.Category;

        DName.Text = f.Name;
        DSize.Text = SizeConverter.Format(f.Size);
        DApp.Text = string.IsNullOrEmpty(a.App) ? "—" : a.App;
        DExplain.Text = a.Explanation;
        DPath.Text = f.FullPath;
    }

    private void OnDonate(object sender, RoutedEventArgs e) => OpenUrl(AppLinks.Donation);
    private void OnOpenWebsite(object sender, RoutedEventArgs e) => OpenUrl(AppLinks.Website);

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* ingen nettleser tilgjengelig */ }
    }

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) return;
        try { Clipboard.SetText(string.Join(Environment.NewLine, sel.Select(f => f.FullPath))); }
        catch { /* utklippstavla kan være opptatt */ }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var sel = Selected();
        if (sel.Count == 0) return;

        long total = sel.Sum(f => f.Size);
        string msg = sel.Count == 1
            ? string.Format(Loc.T("Dlg_Delete_One"), sel[0].Name, SizeConverter.Format(sel[0].Size))
            : string.Format(Loc.T("Dlg_Delete_Many"), sel.Count, SizeConverter.Format(total));

        if (MessageBox.Show(this, msg, Loc.T("Dlg_Delete_Title"), MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        bool ok = NativeMethods.DeleteToRecycleBin(sel.Select(f => f.FullPath));

        // Fjern de som faktisk ble borte fra lista
        long freed = 0;
        foreach (var f in sel)
        {
            if (!File.Exists(f.FullPath))
            {
                _items.Remove(f);
                freed += f.Size;
            }
        }

        LoadDrives();
        StatusText.Text = ok
            ? string.Format(Loc.T("Deleted"), SizeConverter.Format(freed))
            : Loc.T("Delete_Partial");
    }

    // ---- Språk ----

    private void OnToggleLang(object sender, RoutedEventArgs e)
    {
        Loc.I.Toggle();
        // Oppdater ting som ikke er bundet direkte til Loc:
        LoadDrives();                       // "ledig av" / "Local disk"
        Grid.Items.Refresh();               // Type-kolonne + trygghets-tooltip
        UpdateCountLabel();                 // teller-tekst
        if (Grid.SelectedItem is FileItem f) ShowAnalysis(f);   // detaljpanel
    }
}
