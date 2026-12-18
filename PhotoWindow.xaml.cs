using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using MessageBox = System.Windows.MessageBox;

namespace Byteroom;

/// <summary>Bildemodul: oversikt over hvor bildene ligger, og opprydding i identiske kopier.</summary>
public partial class PhotoWindow : Window
{
    private readonly ObservableCollection<PhotoFile> _dups = new();
    private CancellationTokenSource? _cts;
    private PhotoScanResult? _result;
    private bool _searchedDuplicates;
    private bool _bulk;   // undertrykk teller-oppdatering mens mange kryss endres

    public PhotoWindow(string? initialPath = null)
    {
        InitializeComponent();
        DupGrid.ItemsSource = _dups;
        RootsBox.Text = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
            ? initialPath : AllDrives();
        UpdateSelectionLabel();

        var st = PhotoSettings.Current;
        StLibraryBox.Text = st.Library;
        StWatchBox.Text = st.WatchFolders;
        StBackupBox.Text = st.BackupTarget;
        ImLibraryBox.Text = st.Library;
        PreferBox.Text = st.Library;
        BuildCloudButtons();
        RenderStatus();
        CuFolderBox.Text = st.CullFolder;
        CuSubCheck.IsChecked = st.CullSubfolders;
    }

    private static string AllDrives()
        => string.Join("; ", DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => d.RootDirectory.FullName));

    private List<string> Roots()
        => RootsBox.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Directory.Exists).ToList();

    // ---- Verktøylinje ----

    private static string? PickFolder(string? start)
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog { UseDescriptionForTitle = true, Description = Loc.T("Browse_Desc") };
        if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start)) dlg.SelectedPath = start;
        return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
    }

    private void OnAddFolder(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(null);
        if (picked is null) return;
        var roots = Roots();
        // Hele disker byttes ut når brukeren velger en bestemt mappe; ellers legges mappen til.
        bool onlyDrives = roots.All(r => Path.GetPathRoot(r) == r);
        RootsBox.Text = onlyDrives ? picked : string.Join("; ", roots.Append(picked).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private void OnAllDrives(object sender, RoutedEventArgs e) => RootsBox.Text = AllDrives();

    private void OnBrowsePrefer(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(PreferBox.Text);
        if (picked is not null) PreferBox.Text = picked;
    }

    // ---- Skanning ----

    private async void OnScan(object sender, RoutedEventArgs e)
    {
        var roots = Roots();
        if (roots.Count == 0)
        {
            MessageBox.Show(this, Loc.T("Dlg_InvalidPath_Msg"), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool findDup = DupCheck.IsChecked == true;
        _searchedDuplicates = findDup;
        _dups.Clear();
        FolderGrid.ItemsSource = null;
        _result = null;
        UpdateSelectionLabel();
        _cts = new CancellationTokenSource();
        SetScanning(true);
        var sw = Stopwatch.StartNew();

        var progress = MakeProgress();

        try
        {
            var token = _cts.Token;
            _result = await Task.Run(() => PhotoScanner.Scan(roots, findDup, progress, token), token);
            ShowResult(_result);
            if (findDup)
            {
                var st = PhotoSettings.Current;
                st.LastDupScan = DateTime.Now;
                st.DupRedundantFiles = _result.RedundantFiles;
                st.DupRedundantBytes = _result.RedundantBytes;
                st.Save();
                RenderStatus();
            }
            StatusText.Text = string.Format(Loc.T("Ph_Done"), sw.Elapsed.TotalSeconds.ToString("0"));
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.T("Ph_Stopped");
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            SetScanning(false);
        }
    }

    private Progress<PhotoProgress> MakeProgress() => new(p =>
    {
        switch (p.Phase)
        {
            case "find":
                Progress.IsIndeterminate = true;
                ScanStats.Text = string.Format(Loc.T("Ph_ProgFind"), p.Folders.ToString("N0"), p.Files.ToString("N0"));
                break;
            case "compare":
            case "plan":
                Progress.IsIndeterminate = false;
                Progress.Maximum = Math.Max(1, p.BytesTotal);
                Progress.Value = p.BytesDone;
                ScanStats.Text = string.Format(Loc.T(p.Phase == "plan" ? "Im_ProgPlan" : "Ph_ProgCompare"),
                    p.BytesDone.ToString("N0"), p.BytesTotal.ToString("N0"));
                break;
            case "backupscan":
                Progress.IsIndeterminate = true;
                ScanStats.Text = string.Format(Loc.T("Bk_ProgScan"), p.Files.ToString("N0"));
                break;
            case "backup":
                Progress.IsIndeterminate = false;
                Progress.Maximum = Math.Max(1, p.BytesTotal);
                Progress.Value = p.BytesDone;
                ScanStats.Text = string.Format(Loc.T("Bk_ProgCopy"), SizeConverter.Format(p.BytesDone), SizeConverter.Format(p.BytesTotal));
                break;
            default:   // verify / copy
                Progress.IsIndeterminate = false;
                Progress.Maximum = Math.Max(1, p.BytesTotal);
                Progress.Value = p.BytesDone;
                ScanStats.Text = string.Format(Loc.T(p.Phase == "copy" ? "Im_ProgCopy" : "Ph_ProgVerify"),
                    SizeConverter.Format(p.BytesDone), SizeConverter.Format(p.BytesTotal));
                break;
        }
        ScanCurrent.Text = p.Current;
    });

    private void OnStop(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetScanning(bool on)
    {
        ScanButton.IsEnabled = !on;
        StopButton.IsEnabled = on;
        ImPreviewButton.IsEnabled = !on;
        StRefreshButton.IsEnabled = !on;
        StBackupButton.IsEnabled = !on;
        if (on) StImportButton.IsEnabled = false; else RenderStatus();
        ImExecuteButton.IsEnabled = !on && _plan is not null && _plan.Any(i => i.Status == ImportStatus.WillCopy);
        ScanBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            Progress.IsIndeterminate = true;
            ScanStats.Text = Loc.T("Scan_Starting");
            ScanCurrent.Text = "";
        }
    }

    private void ShowResult(PhotoScanResult r)
    {
        FolderGrid.ItemsSource = r.Folders;
        _bulk = true;
        foreach (var f in r.Duplicates)
        {
            f.PropertyChanged += (_, _) => { if (!_bulk) UpdateSelectionLabel(); };
            _dups.Add(f);
        }
        _bulk = false;
        UpdateSummary();
        UpdateSelectionLabel();
    }

    private void UpdateSummary()
    {
        if (_result is null) return;
        var r = _result;
        SummaryLine.Text = string.Format(Loc.T("Ph_Summary"), r.Files.Count.ToString("N0"),
            SizeConverter.Format(r.TotalBytes), r.Folders.Count.ToString("N0"));
        string dup = !_searchedDuplicates ? Loc.T("Ph_SummaryNotSearched")
            : r.GroupCount == 0 ? Loc.T("Ph_SummaryNoDup")
            : string.Format(Loc.T("Ph_SummaryDup"), r.GroupCount.ToString("N0"), r.RedundantFiles.ToString("N0"),
                SizeConverter.Format(r.RedundantBytes));
        if (r.CloudOnlyCount > 0)
            dup += "  " + string.Format(Loc.T("Ph_SummaryCloud"), r.CloudOnlyCount.ToString("N0"));
        SummaryDup.Text = dup;
    }

    // ---- Oversikt ----

    private void OnFolderDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FolderGrid.SelectedItem is PhotoFolderStat s) OpenFolder(s.Folder);
    }

    private static void OpenFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch { /* ignorer */ }
    }

    private static void Reveal(PhotoFile f)
    {
        try
        {
            if (File.Exists(f.FullPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{f.FullPath}\"") { UseShellExecute = true });
            else OpenFolder(f.Directory);
        }
        catch { /* ignorer */ }
    }

    // ---- Duplikater ----

    private void OnDupDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Ikke åpne Utforsker når brukeren klikker i avkrysningsboksen
        if (e.OriginalSource is DependencyObject d && FindParent<System.Windows.Controls.CheckBox>(d) is not null) return;
        if (DupGrid.SelectedItem is PhotoFile f) Reveal(f);
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private void OnDupOpen(object sender, RoutedEventArgs e)
    {
        if (DupGrid.SelectedItem is PhotoFile f) Reveal(f);
    }

    private void SetMarks(IEnumerable<PhotoFile> files, bool value)
    {
        _bulk = true;
        foreach (var f in files.ToList()) f.Remove = value;
        _bulk = false;
        UpdateSelectionLabel();
    }

    private void OnMarkSelected(object sender, RoutedEventArgs e) => SetMarks(DupGrid.SelectedItems.Cast<PhotoFile>(), true);
    private void OnUnmarkSelected(object sender, RoutedEventArgs e) => SetMarks(DupGrid.SelectedItems.Cast<PhotoFile>(), false);
    private void OnClearSelection(object sender, RoutedEventArgs e) => SetMarks(_dups, false);

    private void OnAutoSelect(object sender, RoutedEventArgs e)
    {
        _bulk = true;
        PhotoScanner.AutoSelect(_dups, PreferBox.Text);
        _bulk = false;
        UpdateSelectionLabel();
    }

    private void UpdateSelectionLabel()
    {
        int n = 0; long bytes = 0;
        foreach (var f in _dups)
            if (f.Remove) { n++; bytes += f.Size; }
        SelLabel.Text = n == 0 ? "" : string.Format(Loc.T("Ph_Marked"), n.ToString("N0"), SizeConverter.Format(bytes));
    }

    /// <summary>Felles kontroll før filer fjernes. Returnerer null hvis handlingen skal avbrytes.</summary>
    private List<PhotoFile>? ConfirmRemoval(string confirmKey)
    {
        var marked = _dups.Where(f => f.Remove).ToList();
        if (marked.Count == 0)
        {
            MessageBox.Show(this, Loc.T("Ph_NothingMarked"), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        // Sikkerhetsnett: minst én kopi av hvert bilde må bli igjen.
        var losing = PhotoScanner.GroupsLosingAllCopies(_dups);
        if (losing.Count > 0)
        {
            MessageBox.Show(this, string.Format(Loc.T("Ph_AllCopiesMarked"), losing.Count.ToString("N0"), losing[0]),
                AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        string msg = string.Format(Loc.T(confirmKey), marked.Count.ToString("N0"), SizeConverter.Format(marked.Sum(f => f.Size)));
        return MessageBox.Show(this, msg, AppLinks.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
               == MessageBoxResult.Yes ? marked : null;
    }

    private async void OnQuarantine(object sender, RoutedEventArgs e)
    {
        var marked = ConfirmRemoval("Ph_ConfirmQuarantine");
        if (marked is null) return;
        IsEnabled = false;
        try
        {
            int failed = 0;
            var moved = await Task.Run(() => PhotoScanner.MoveToQuarantine(marked, out failed));
            AfterRemoval(moved);
            StatusText.Text = string.Format(Loc.T("Ph_Quarantined"), moved.Count.ToString("N0"),
                SizeConverter.Format(moved.Sum(f => f.Size)), PhotoScanner.QuarantineFolderName)
                + (failed > 0 ? "  " + string.Format(Loc.T("Ph_Failed"), failed.ToString("N0")) : "");
        }
        finally { IsEnabled = true; }
    }

    private void OnRecycle(object sender, RoutedEventArgs e)
    {
        var marked = ConfirmRemoval("Ph_ConfirmRecycle");
        if (marked is null) return;
        bool ok = NativeMethods.DeleteToRecycleBin(marked.Select(f => f.FullPath));
        var gone = marked.Where(f => !File.Exists(f.FullPath)).ToList();
        AfterRemoval(gone);
        StatusText.Text = ok
            ? string.Format(Loc.T("Deleted"), SizeConverter.Format(gone.Sum(f => f.Size)))
            : Loc.T("Delete_Partial");
    }

    /// <summary>Fjern flyttede/slettede filer fra lista, og grupper som ikke lenger har noen kopi.</summary>
    private void AfterRemoval(List<PhotoFile> removed)
    {
        if (removed.Count == 0) return;
        _bulk = true;
        var gone = new HashSet<PhotoFile>(removed);
        var remaining = _dups.Where(f => !gone.Contains(f)).ToList();
        var stillDup = remaining.GroupBy(f => f.Group).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        _dups.Clear();
        foreach (var f in stillDup) _dups.Add(f);
        _bulk = false;

        if (_result is not null)
        {
            _result.RedundantFiles = Math.Max(0, _result.RedundantFiles - removed.Count);
            _result.RedundantBytes = Math.Max(0, _result.RedundantBytes - removed.Sum(f => f.Size));
            _result.GroupCount = _dups.Select(f => f.Group).Distinct().Count();
            UpdateSummary();
            var st = PhotoSettings.Current;
            st.DupRedundantFiles = _result.RedundantFiles;
            st.DupRedundantBytes = _result.RedundantBytes;
            st.Save();
            RenderStatus();
        }
        UpdateSelectionLabel();
    }

    // ---- Status ----

    private bool _importFromStatus;
    private string? _backupNote;   // forbigående melding, f.eks. at backupdisken ikke er tilkoblet

    private static readonly System.Windows.Media.Brush DotOk = Brush("#1B8A3A"), DotWarn = Brush("#D98E04"), DotUnknown = Brush("#BBBBBB");
    private static System.Windows.Media.Brush Brush(string hex)
    {
        var b = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    private static string D(DateTime? d) => d?.ToString("dd.MM.yyyy HH:mm") ?? "";

    private void SaveStatusInputs()
    {
        var st = PhotoSettings.Current;
        st.Library = StLibraryBox.Text.Trim();
        st.WatchFolders = StWatchBox.Text.Trim();
        st.BackupTarget = StBackupBox.Text.Trim();
        st.Save();
        ImLibraryBox.Text = st.Library;
        if (string.IsNullOrWhiteSpace(PreferBox.Text)) PreferBox.Text = st.Library;
    }

    private void RenderStatus()
    {
        var st = PhotoSettings.Current;
        StChecked.Text = st.LastCheck is null ? Loc.T("St_NeverChecked") : string.Format(Loc.T("St_Checked"), D(st.LastCheck));

        // Bibliotek
        if (string.IsNullOrWhiteSpace(st.Library)) { StLibDot.Fill = DotWarn; StLibText.Text = Loc.T("St_LibNone"); }
        else if (st.LastCheck is null) { StLibDot.Fill = DotUnknown; StLibText.Text = Loc.T("St_NotChecked"); }
        else
        {
            StLibDot.Fill = DotOk;
            StLibText.Text = string.Format(Loc.T("St_LibInfo"), st.LibraryCount.ToString("N0"), SizeConverter.Format(st.LibraryBytes))
                + (st.LastImport is null ? "" : "  " + string.Format(Loc.T("St_LastImport"), D(st.LastImport)));
        }

        // Nye bilder
        if (string.IsNullOrWhiteSpace(st.WatchFolders)) { StNewDot.Fill = DotUnknown; StNewText.Text = Loc.T("St_NewNoWatch"); }
        else if (st.NewCount < 0) { StNewDot.Fill = DotUnknown; StNewText.Text = Loc.T("St_NotChecked"); }
        else if (st.NewCount == 0) { StNewDot.Fill = DotOk; StNewText.Text = Loc.T("St_NewNone"); }
        else
        {
            StNewDot.Fill = DotWarn;
            StNewText.Text = string.Format(Loc.T("St_NewSome"), st.NewCount.ToString("N0"), SizeConverter.Format(st.NewBytes));
        }
        StImportButton.IsEnabled = st.NewCount > 0 && ScanButton.IsEnabled;

        // Duplikater
        if (st.LastDupScan is null) { StDupDot.Fill = DotUnknown; StDupText.Text = Loc.T("St_DupNever"); }
        else if (st.DupRedundantFiles == 0) { StDupDot.Fill = DotOk; StDupText.Text = string.Format(Loc.T("St_DupNone"), D(st.LastDupScan)); }
        else
        {
            StDupDot.Fill = DotWarn;
            StDupText.Text = string.Format(Loc.T("St_DupSome"), st.DupRedundantFiles.ToString("N0"),
                SizeConverter.Format(st.DupRedundantBytes), D(st.LastDupScan));
        }

        // Backup
        if (string.IsNullOrWhiteSpace(st.BackupTarget)) { StBkDot.Fill = DotWarn; StBkText.Text = Loc.T("St_BkNoTarget"); }
        else
        {
            string last = st.LastBackup is null ? Loc.T("St_BkNever") : string.Format(Loc.T("St_BkLast"), D(st.LastBackup));
            string state = _backupNote ?? (st.BackupMissing < 0 ? Loc.T("St_NotChecked")
                : st.BackupMissing == 0 ? Loc.T("St_BkComplete")
                : string.Format(Loc.T("St_BkMissing"), st.BackupMissing.ToString("N0"), SizeConverter.Format(st.BackupMissingBytes)));
            StBkText.Text = last + "  " + state;
            bool ok = _backupNote is null && st.BackupMissing == 0 && st.LastBackup is not null;
            bool unknown = _backupNote is null && st.BackupMissing < 0 && st.LastBackup is not null;
            StBkDot.Fill = ok ? DotOk : unknown ? DotUnknown : DotWarn;
        }
        RenderCloudNote(st);
    }

    // ---- Utvalg ----

    private void OnCuBrowse(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(CuFolderBox.Text);
        if (picked is not null) CuFolderBox.Text = picked;
    }

    private void OnCuStart(object sender, RoutedEventArgs e)
    {
        string folder = CuFolderBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            MessageBox.Show(this, Loc.T("Cu_ErrFolder"), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var st = PhotoSettings.Current;
        st.CullFolder = folder;
        st.CullSubfolders = CuSubCheck.IsChecked == true;
        st.Save();
        new CullWindow(folder, st.CullSubfolders) { Owner = this }.Show();
    }

    // ---- Skymapper ----

    private List<CloudFolder> _clouds = new();

    private void BuildCloudButtons()
    {
        _clouds = CloudFolders.Detect();
        if (_clouds.Count == 0) return;
        foreach (var c in _clouds)
        {
            var b = new System.Windows.Controls.Button { Content = "☁  " + c.Label, Tag = c, ToolTip = c.Path, Margin = new Thickness(0, 0, 6, 4) };
            b.Click += OnStCloudPick;
            StCloudPanel.Children.Add(b);
        }
        StCloudPanel.Visibility = Visibility.Visible;
    }

    private void OnStCloudPick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CloudFolder cloud) return;
        string library = StLibraryBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(library) || !Directory.Exists(library))
        {
            MessageBox.Show(this, Loc.T("Bk_ErrLibrary"), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // Ligger biblioteket allerede i denne skymappen, gir en kopi samme sted ingen ekstra sikkerhet.
        if (ReferenceEquals(CloudFolders.Containing(library, _clouds), cloud))
        {
            MessageBox.Show(this, string.Format(Loc.T("Cl_LibraryInside"), cloud.Provider), AppLinks.AppName,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        StBackupBox.Text = CloudFolders.SuggestBackupPath(cloud, library);
        SaveStatusInputs();
        var st = PhotoSettings.Current;
        st.BackupMissing = -1;
        st.BackupMissingBytes = 0;
        st.Save();
        _backupNote = null;
        RenderStatus();
    }

    /// <summary>Forklarer hva det betyr at backupen ligger i en skymappe, og om det er plass.</summary>
    private void RenderCloudNote(PhotoSettings st)
    {
        var cloud = CloudFolders.Containing(st.BackupTarget, _clouds);
        if (cloud is null) { StBkCloudNote.Visibility = Visibility.Collapsed; return; }

        string text = string.Format(Loc.T("Cl_Note"), cloud.Provider);
        long need = st.BackupMissing >= 0 ? st.BackupMissingBytes : st.LastCheck is not null ? st.LibraryBytes : -1;
        long free = CloudFolders.FreeSpace(st.BackupTarget);
        string drive = Path.GetPathRoot(st.BackupTarget)?.TrimEnd('\\') ?? "";
        bool low = need > 0 && free >= 0 && need > free;
        if (need > 0 && free >= 0)
            text += " " + string.Format(Loc.T(low ? "Cl_SpaceLow" : "Cl_SpaceOk"), SizeConverter.Format(need), SizeConverter.Format(free), drive);
        text += " " + string.Format(Loc.T("Cl_Quota"), cloud.Provider);
        StBkCloudNote.Text = text;
        StBkCloudNote.Foreground = low ? Brush("#C62828") : (System.Windows.Media.Brush)FindResource("SubtleText");
        StBkCloudNote.Visibility = Visibility.Visible;
        if (low) StBkDot.Fill = DotWarn;
    }

    private void OnStBrowseLibrary(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(StLibraryBox.Text);
        if (picked is not null) { StLibraryBox.Text = picked; SaveStatusInputs(); RenderStatus(); }
    }

    private void OnStBrowseBackup(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(StBackupBox.Text);
        if (picked is not null) { StBackupBox.Text = picked; SaveStatusInputs(); _backupNote = null; RenderStatus(); }
    }

    private void OnStBrowseWatch(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(null);
        if (picked is null) return;
        StWatchBox.Text = string.Join("; ", SplitPaths(StWatchBox.Text).Append(picked).Distinct(StringComparer.OrdinalIgnoreCase));
        SaveStatusInputs();
        RenderStatus();
    }

    /// <summary>Mappene det ses etter nye bilder i: de som finnes, og som ikke ligger inne i biblioteket.</summary>
    private static List<string> ValidWatchFolders(PhotoSettings st)
    {
        string lib = Path.TrimEndingDirectorySeparator(st.Library) + Path.DirectorySeparatorChar;
        return SplitPaths(st.WatchFolders).Where(Directory.Exists)
            .Where(w => !(Path.TrimEndingDirectorySeparator(w) + Path.DirectorySeparatorChar).StartsWith(lib, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private async void OnStRefresh(object sender, RoutedEventArgs e)
    {
        SaveStatusInputs();
        var st = PhotoSettings.Current;
        if (string.IsNullOrWhiteSpace(st.Library) || !Directory.Exists(st.Library))
        {
            MessageBox.Show(this, Loc.T("Bk_ErrLibrary"), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var watch = ValidWatchFolders(st);
        string library = st.Library, backup = st.BackupTarget;
        _backupNote = null;
        _cts = new CancellationTokenSource();
        SetScanning(true);
        var progress = MakeProgress();
        try
        {
            var token = _cts.Token;
            string? note = null;
            await Task.Run(() =>
            {
                var lib = PhotoScanner.Scan(new[] { library }, false, progress, token);
                st.LibraryCount = lib.Files.Count;
                st.LibraryBytes = lib.TotalBytes;

                if (watch.Count > 0)
                {
                    var fresh = PhotoImporter.Plan(watch, library, false, progress, token)
                        .Where(i => i.Status == ImportStatus.WillCopy).ToList();
                    st.NewCount = fresh.Count;
                    st.NewBytes = fresh.Sum(i => i.Size);
                }
                else { st.NewCount = -1; st.NewBytes = 0; }

                st.BackupMissing = -1; st.BackupMissingBytes = 0;
                if (!string.IsNullOrWhiteSpace(backup))
                {
                    try
                    {
                        var diff = PhotoBackup.Compare(library, backup, progress, token);
                        st.BackupMissing = diff.ToCopy.Count;
                        st.BackupMissingBytes = diff.Bytes;
                    }
                    catch (ArgumentException ex) { note = Loc.T(ex.Message); }
                }
            }, token);
            _backupNote = note;
            st.LastCheck = DateTime.Now;
            st.Save();
            StatusText.Text = Loc.T("St_Done");
        }
        catch (OperationCanceledException) { StatusText.Text = Loc.T("Ph_Stopped"); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { SetScanning(false); }
    }

    private void OnStImport(object sender, RoutedEventArgs e)
    {
        var st = PhotoSettings.Current;
        ImSourceBox.Text = string.Join("; ", ValidWatchFolders(st));
        ImLibraryBox.Text = st.Library;
        ImAlbumCheck.IsChecked = false;
        Tabs.SelectedIndex = 3;
        OnImPreview(StImportButton, e);
    }

    private void OnStOpenDup(object sender, RoutedEventArgs e)
    {
        Tabs.SelectedIndex = 2;
        if (_dups.Count == 0) StatusText.Text = Loc.T("St_DupHint");
    }

    private async void OnStBackup(object sender, RoutedEventArgs e)
    {
        SaveStatusInputs();
        var st = PhotoSettings.Current;
        string library = st.Library, target = st.BackupTarget;
        try { PhotoBackup.Validate(library, target); }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, Loc.T(ex.Message), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _backupNote = null;
        _cts = new CancellationTokenSource();
        SetScanning(true);
        var progress = MakeProgress();
        try
        {
            var token = _cts.Token;
            var diff = await Task.Run(() => PhotoBackup.Compare(library, target, progress, token), token);
            st.BackupMissing = diff.ToCopy.Count;
            st.BackupMissingBytes = diff.Bytes;
            if (diff.ToCopy.Count == 0)
            {
                st.LastBackup ??= DateTime.Now;
                st.Save();
                StatusText.Text = Loc.T("St_BkComplete");
                return;
            }

            long free = CloudFolders.FreeSpace(target);
            if (free >= 0 && diff.Bytes > free)
            {
                ScanBanner.Visibility = Visibility.Collapsed;
                st.Save();
                MessageBox.Show(this, string.Format(Loc.T("Bk_NoSpace"), SizeConverter.Format(diff.Bytes), SizeConverter.Format(free),
                    Path.GetPathRoot(target)?.TrimEnd('\\')), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string msg = string.Format(Loc.T("Bk_Confirm"), diff.ToCopy.Count.ToString("N0"), SizeConverter.Format(diff.Bytes), target);
            var cloud = CloudFolders.Containing(target, _clouds);
            if (cloud is not null) msg += "\n\n" + string.Format(Loc.T("Cl_ConfirmNote"), cloud.Provider);
            else if (PhotoBackup.SameDrive(library, target)) msg += "\n\n" + Loc.T("Bk_SameDrive");
            ScanBanner.Visibility = Visibility.Collapsed;
            if (MessageBox.Show(this, msg, AppLinks.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes) { st.Save(); return; }
            ScanBanner.Visibility = Visibility.Visible;

            var result = await Task.Run(() => PhotoBackup.Run(diff, progress, token), token);
            st.BackupMissing = result.Failed;
            st.BackupMissingBytes = Math.Max(0, diff.Bytes - result.Bytes);
            if (result.Copied > 0 || result.Failed == 0) st.LastBackup = DateTime.Now;
            st.Save();
            StatusText.Text = string.Format(Loc.T("Bk_Done"), result.Copied.ToString("N0"), SizeConverter.Format(result.Bytes))
                + (result.Failed > 0 ? "  " + string.Format(Loc.T("Ph_Failed"), result.Failed.ToString("N0")) : "");
        }
        catch (OperationCanceledException) { st.BackupMissing = -1; st.Save(); StatusText.Text = Loc.T("Ph_Stopped"); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { SetScanning(false); }
    }

    // ---- Samle inn ----

    private List<ImportItem>? _plan;

    private void OnImBrowseSource(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(null);
        if (picked is null) return;
        var cur = SplitPaths(ImSourceBox.Text);
        ImSourceBox.Text = string.Join("; ", cur.Append(picked).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private void OnImBrowseLibrary(object sender, RoutedEventArgs e)
    {
        var picked = PickFolder(ImLibraryBox.Text);
        if (picked is not null) ImLibraryBox.Text = picked;
    }

    private static List<string> SplitPaths(string text)
        => text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private async void OnImPreview(object sender, RoutedEventArgs e)
    {
        var sources = SplitPaths(ImSourceBox.Text);
        string library = ImLibraryBox.Text.Trim();
        try { PhotoImporter.Validate(sources, library); }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, Loc.T(ex.Message), AppLinks.AppName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        PhotoSettings.Current.Library = library;
        PhotoSettings.Current.Save();
        StLibraryBox.Text = library;
        if (string.IsNullOrWhiteSpace(PreferBox.Text)) PreferBox.Text = library;

        bool asAlbum = ImAlbumCheck.IsChecked == true;
        _importFromStatus = ReferenceEquals(sender, StImportButton);
        _plan = null;
        ImportGrid.ItemsSource = null;
        ImSummary.Text = "";
        _cts = new CancellationTokenSource();
        SetScanning(true);
        var progress = MakeProgress();
        try
        {
            var token = _cts.Token;
            _plan = await Task.Run(() => PhotoImporter.Plan(sources, library, asAlbum, progress, token), token);
            // Det som skal kopieres vises først
            ImportGrid.ItemsSource = _plan.OrderBy(i => i.Status).ToList();
            ImSummary.Text = ImportSummary("Im_SumPlan");
            StatusText.Text = Loc.T("Im_PlanDone");
        }
        catch (OperationCanceledException) { StatusText.Text = Loc.T("Ph_Stopped"); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { SetScanning(false); }
    }

    private string ImportSummary(string key)
    {
        if (_plan is null) return "";
        int C(ImportStatus s) => _plan.Count(i => i.Status == s);
        var active = _plan.Where(i => i.Status is ImportStatus.WillCopy or ImportStatus.Done).ToList();
        string text = string.Format(Loc.T(key), active.Count.ToString("N0"), SizeConverter.Format(active.Sum(i => i.Size)),
            C(ImportStatus.Duplicate).ToString("N0"));
        if (C(ImportStatus.CloudOnly) > 0) text += "  " + string.Format(Loc.T("Im_SumCloud"), C(ImportStatus.CloudOnly).ToString("N0"));
        if (C(ImportStatus.Failed) > 0) text += "  " + string.Format(Loc.T("Im_SumFailed"), C(ImportStatus.Failed).ToString("N0"));
        return text;
    }

    private async void OnImExecute(object sender, RoutedEventArgs e)
    {
        if (_plan is null) return;
        var todo = _plan.Where(i => i.Status == ImportStatus.WillCopy).ToList();
        if (todo.Count == 0) return;
        bool move = ImMoveCheck.IsChecked == true;
        string msg = string.Format(Loc.T(move ? "Im_ConfirmMove" : "Im_ConfirmCopy"), todo.Count.ToString("N0"),
            SizeConverter.Format(todo.Sum(i => i.Size)), ImLibraryBox.Text.Trim());
        if (MessageBox.Show(this, msg, AppLinks.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes) return;

        _cts = new CancellationTokenSource();
        SetScanning(true);
        var progress = MakeProgress();
        var plan = _plan;
        try
        {
            var token = _cts.Token;
            await Task.Run(() => PhotoImporter.Execute(plan, move, progress, token), token);
            StatusText.Text = Loc.T("Im_ExecDone");
        }
        catch (OperationCanceledException) { StatusText.Text = Loc.T("Ph_Stopped"); }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally
        {
            ImSummary.Text = ImportSummary(move ? "Im_SumMoved" : "Im_SumCopied");
            var done = plan.Where(i => i.Status == ImportStatus.Done).ToList();
            if (done.Count > 0)
            {
                var st = PhotoSettings.Current;
                st.LastImport = DateTime.Now;
                st.LibraryCount += done.Count;
                st.LibraryBytes += done.Sum(i => i.Size);
                // Kom importen fra Status-fanen, vet vi hvor mange som gjenstår; ellers må det sjekkes på nytt.
                var left = plan.Where(i => i.Status is ImportStatus.WillCopy or ImportStatus.Failed).ToList();
                st.NewCount = _importFromStatus ? left.Count : -1;
                st.NewBytes = _importFromStatus ? left.Sum(i => i.Size) : 0;
                if (st.BackupMissing >= 0) { st.BackupMissing += done.Count; st.BackupMissingBytes += done.Sum(i => i.Size); }
                st.Save();
            }
            SetScanning(false);
        }
    }

    private void OnImportDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ImportGrid.SelectedItem is not ImportItem i) return;
        string path = File.Exists(i.Source) ? i.Source : i.Target;
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { /* ignorer */ }
    }
}

/// <summary>Oversetter status- og datokilde-koder fra importplanen til tekst i valgt språk.</summary>
public class ImportTextConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        string code = value?.ToString() ?? "";
        return code.Length == 0 ? "" : Loc.T(parameter + code);
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
