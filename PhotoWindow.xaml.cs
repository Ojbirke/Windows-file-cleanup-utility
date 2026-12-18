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
    private bool _bulk;   // undertrykk teller-oppdatering mens mange kryss endres

    public PhotoWindow(string? initialPath = null)
    {
        InitializeComponent();
        DupGrid.ItemsSource = _dups;
        RootsBox.Text = !string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath)
            ? initialPath : AllDrives();
        UpdateSelectionLabel();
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
        _dups.Clear();
        FolderGrid.ItemsSource = null;
        _result = null;
        UpdateSelectionLabel();
        _cts = new CancellationTokenSource();
        SetScanning(true);
        var sw = Stopwatch.StartNew();

        var progress = new Progress<PhotoProgress>(p =>
        {
            switch (p.Phase)
            {
                case "find":
                    Progress.IsIndeterminate = true;
                    ScanStats.Text = string.Format(Loc.T("Ph_ProgFind"), p.Folders.ToString("N0"), p.Files.ToString("N0"));
                    break;
                case "compare":
                    Progress.IsIndeterminate = false;
                    Progress.Maximum = Math.Max(1, p.BytesTotal);
                    Progress.Value = p.BytesDone;
                    ScanStats.Text = string.Format(Loc.T("Ph_ProgCompare"), p.BytesDone.ToString("N0"), p.BytesTotal.ToString("N0"));
                    break;
                default:
                    Progress.IsIndeterminate = false;
                    Progress.Maximum = Math.Max(1, p.BytesTotal);
                    Progress.Value = p.BytesDone;
                    ScanStats.Text = string.Format(Loc.T("Ph_ProgVerify"), SizeConverter.Format(p.BytesDone), SizeConverter.Format(p.BytesTotal));
                    break;
            }
            ScanCurrent.Text = p.Current;
        });

        try
        {
            var token = _cts.Token;
            _result = await Task.Run(() => PhotoScanner.Scan(roots, findDup, progress, token), token);
            ShowResult(_result);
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

    private void OnStop(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetScanning(bool on)
    {
        ScanButton.IsEnabled = !on;
        StopButton.IsEnabled = on;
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
        string dup = r.GroupCount == 0
            ? Loc.T("Ph_SummaryNoDup")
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
        }
        UpdateSelectionLabel();
    }
}
