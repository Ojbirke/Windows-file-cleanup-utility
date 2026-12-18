using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MessageBox = System.Windows.MessageBox;
using Point = System.Windows.Point;

namespace Byteroom;

/// <summary>
/// Utvalgsvisning: bla raskt gjennom en mappe, merk bilder som behold/forkast og flytt de
/// forkastede til karantenemappen. Ingenting flyttes før brukeren ber om det.
/// </summary>
public partial class CullWindow : Window
{
    private readonly string _folder;
    private readonly bool _recursive;
    private readonly ObservableCollection<CullItem> _items = new();
    private readonly Dictionary<CullItem, BitmapSource> _cache = new();
    private readonly CancellationTokenSource _cts = new();
    private int _index = -1;
    private int _showGen, _thumbGen;
    private bool _syncing, _loaded;

    private bool _zoom;
    private Point _zoomRel = new(0.5, 0.5);   // hvor i bildet 100 %-visningen er sentrert
    private CullItem? _fullFor;
    private BitmapSource? _full;
    private Point? _dragFrom;
    private Point _dragOffset;

    public CullWindow(string folder, bool recursive)
    {
        InitializeComponent();
        _folder = folder;
        _recursive = recursive;
        Title = Loc.T("Cu_Title") + " — " + folder;
        Strip.ItemsSource = _items;
        UpdateCounts();
        Loaded += async (_, _) => await LoadAsync();
    }

    private int DecodeWidth => (int)Math.Clamp(SystemParameters.PrimaryScreenWidth * VisualTreeHelper.GetDpi(this).DpiScaleX, 1600, 3000);

    // ---- Last inn mappen ----

    private async Task LoadAsync()
    {
        CenterText.Text = Loc.T("Cu_Loading");
        var progress = new Progress<(int Done, int Total)>(p =>
            CenterText.Text = Loc.T("Cu_Loading") + $"  {p.Done:N0} / {p.Total:N0}");
        CullSet set;
        try { set = await Task.Run(() => PhotoCull.Load(_folder, _recursive, progress, _cts.Token)); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { CenterText.Text = ex.Message; return; }

        PhotoCull.LoadMarks(_folder, set.Items);
        foreach (var it in set.Items) _items.Add(it);
        _loaded = true;
        if (_items.Count == 0)
        {
            CenterText.Text = Loc.T("Cu_Empty")
                + (set.CloudSkipped > 0 ? "\n\n" + string.Format(Loc.T("Cu_CloudSkipped"), set.CloudSkipped.ToString("N0")) : "");
            return;
        }
        CenterText.Text = "";
        if (set.CloudSkipped > 0) _cloudNote = string.Format(Loc.T("Cu_CloudSkipped"), set.CloudSkipped.ToString("N0"));
        UpdateCounts();
        // Fortsett der det første umerkede bildet er.
        int first = _items.ToList().FindIndex(i => i.Mark == CullMark.None);
        Show(first < 0 ? 0 : first);
    }

    private string? _cloudNote;

    // ---- Vis et bilde ----

    private CullItem? Current => _index >= 0 && _index < _items.Count ? _items[_index] : null;

    private async void Show(int index)
    {
        if (_items.Count == 0) { _index = -1; FitImage.Source = null; ZoomImage.Source = null; RenderInfo(); return; }
        index = Math.Clamp(index, 0, _items.Count - 1);
        _index = index;
        var item = _items[index];
        int gen = ++_showGen;

        _syncing = true;
        Strip.SelectedIndex = index;
        Strip.ScrollIntoView(item);
        _syncing = false;
        RenderInfo();
        EnsureThumbs();

        if (_cache.TryGetValue(item, out var cached)) FitImage.Source = cached;
        else
        {
            if (item.Thumb is BitmapSource t) FitImage.Source = t;   // noe å se på mens det store lastes
            var bmp = await LoadFit(item);
            if (gen != _showGen) return;
            FitImage.Source = bmp;
            CenterText.Text = bmp is null ? Loc.T("Cu_CannotOpen") : "";
        }
        if (_zoom) await ShowZoom(item, gen);
        Preload(index);
    }

    private async Task<BitmapSource?> LoadFit(CullItem item)
    {
        if (_cache.TryGetValue(item, out var have)) return have;
        int w = DecodeWidth;
        var bmp = await Task.Run(() => CullImage.Load(item.DisplayPath, item.DisplayIsRaw, w));
        if (bmp is not null) _cache[item] = bmp;
        return bmp;
    }

    private void Preload(int index)
    {
        foreach (int i in new[] { index + 1, index + 2, index - 1 })
            if (i >= 0 && i < _items.Count) _ = LoadFit(_items[i]);
        // Hold bare på naboene, så minnebruken ikke vokser.
        foreach (var far in _cache.Keys.Where(k => Math.Abs(_items.IndexOf(k) - index) > 4).ToList()) _cache.Remove(far);
    }

    private async void EnsureThumbs()
    {
        int gen = ++_thumbGen, center = _index;
        for (int i = 0; i < _items.Count; i++)
            if (Math.Abs(i - center) > 400) _items[i].Thumb = null;
        var todo = Enumerable.Range(Math.Max(0, center - 60), Math.Min(_items.Count, center + 61) - Math.Max(0, center - 60))
            .Where(i => _items[i].Thumb is null).OrderBy(i => Math.Abs(i - center)).Select(i => _items[i]).ToList();
        foreach (var it in todo)
        {
            if (gen != _thumbGen || _cts.IsCancellationRequested) return;
            var bmp = await Task.Run(() => CullImage.Load(it.DisplayPath, it.DisplayIsRaw, 160));
            it.Thumb = bmp;
        }
    }

    private void RenderInfo()
    {
        var item = Current;
        PosText.Text = item is null ? "" : $"{_index + 1:N0} / {_items.Count:N0}";
        SeriesBadge.Visibility = item is { SeriesCount: > 1 } ? Visibility.Visible : Visibility.Collapsed;
        if (item is { SeriesCount: > 1 }) SeriesText.Text = string.Format(Loc.T("Cu_Series"), item.SeriesIndex, item.SeriesCount);
        BestButton.IsEnabled = item is { SeriesCount: > 1 };
        KeepButton.IsEnabled = RejectButton.IsEnabled = ZoomButton.IsEnabled = item is not null;
        InfoText.Text = item is null ? "" : $"{item.Name}   ·   {item.Taken:g}   ·   {SizeConverter.Format(item.Size)}"
            + (_cloudNote is null ? "" : "   ·   " + _cloudNote);

        if (item is null || item.Mark == CullMark.None) MarkBadge.Visibility = Visibility.Collapsed;
        else
        {
            MarkBadge.Visibility = Visibility.Visible;
            MarkBadge.Background = item.Mark == CullMark.Keep ? KeepBrush : RejectBrush;
            MarkText.Text = Loc.T(item.Mark == CullMark.Keep ? "Cu_Kept" : "Cu_Rejected");
        }
        if (item is null && _loaded) CenterText.Text = Loc.T("Cu_Empty");
    }

    private static readonly SolidColorBrush KeepBrush = Frozen("#2EA043"), RejectBrush = Frozen("#D93025");
    private static SolidColorBrush Frozen(string hex)
    {
        var b = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private void UpdateCounts()
    {
        int keep = _items.Count(i => i.Mark == CullMark.Keep), reject = _items.Count(i => i.Mark == CullMark.Reject);
        CountText.Text = string.Format(Loc.T("Cu_Counts"), keep.ToString("N0"), reject.ToString("N0"), (_items.Count - keep - reject).ToString("N0"));
        QuarantineButton.Content = string.Format(Loc.T("Cu_BtnQuarantine"), reject.ToString("N0"));
        QuarantineButton.IsEnabled = reject > 0;
    }

    // ---- Merking ----

    private void SetMark(CullMark mark, bool advance)
    {
        var item = Current;
        if (item is null) return;
        item.Mark = mark;
        AfterMark();
        if (advance && _index < _items.Count - 1) Show(_index + 1); else RenderInfo();
    }

    /// <summary>Behold dette bildet og forkast resten av serien, og gå til neste serie.</summary>
    private void KeepBestOfSeries()
    {
        var item = Current;
        if (item is null || item.SeriesCount < 2) return;
        int last = _index;
        for (int i = 0; i < _items.Count; i++)
        {
            if (_items[i].Series != item.Series) continue;
            _items[i].Mark = i == _index ? CullMark.Keep : CullMark.Reject;
            last = i;
        }
        AfterMark();
        if (last < _items.Count - 1) Show(last + 1); else RenderInfo();
    }

    private void AfterMark()
    {
        UpdateCounts();
        PhotoCull.SaveMarks(_folder, _items);
    }

    private void OnKeepClick(object sender, RoutedEventArgs e) => SetMark(CullMark.Keep, true);
    private void OnRejectClick(object sender, RoutedEventArgs e) => SetMark(CullMark.Reject, true);
    private void OnBestClick(object sender, RoutedEventArgs e) => KeepBestOfSeries();
    private void OnZoomClick(object sender, RoutedEventArgs e) => ToggleZoom(null);

    private void OnKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (!_loaded) { if (e.Key == Key.Escape) Close(); return; }
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Right: case Key.Down: Show(_index + 1); break;
            case Key.Left: case Key.Up: Show(_index - 1); break;
            case Key.PageDown: Show(_index + 10); break;
            case Key.PageUp: Show(_index - 10); break;
            case Key.Home: Show(0); break;
            case Key.End: Show(_items.Count - 1); break;
            case Key.P: case Key.K: SetMark(CullMark.Keep, true); break;
            case Key.X: case Key.Delete: SetMark(CullMark.Reject, true); break;
            case Key.U: SetMark(CullMark.None, false); break;
            case Key.B: KeepBestOfSeries(); break;
            case Key.Z: case Key.Space: ToggleZoom(null); break;
            case Key.Escape: if (_zoom) ToggleZoom(null); else Close(); break;
            default: e.Handled = false; break;
        }
    }

    private void OnStripSelection(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_syncing && Strip.SelectedIndex >= 0 && Strip.SelectedIndex != _index) Show(Strip.SelectedIndex);
    }

    // ---- 100 % ----

    private async void ToggleZoom(Point? relative)
    {
        var item = Current;
        if (item is null) return;
        _zoom = !_zoom;
        if (relative is not null) _zoomRel = relative.Value;
        if (!_zoom)
        {
            ZoomScroll.Visibility = ZoomBadge.Visibility = Visibility.Collapsed;
            FitImage.Visibility = Visibility.Visible;
            return;
        }
        await ShowZoom(item, _showGen);
    }

    private async Task ShowZoom(CullItem item, int gen)
    {
        if (!ReferenceEquals(_fullFor, item))
        {
            var bmp = await Task.Run(() => CullImage.Load(item.DisplayPath, item.DisplayIsRaw, 0));
            if (gen != _showGen || !_zoom) return;
            _full = bmp;
            _fullFor = item;
        }
        if (_full is null) return;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        ZoomImage.Source = _full;
        ZoomImage.Width = _full.PixelWidth / dpi;      // én bildepiksel = én skjermpiksel
        ZoomImage.Height = _full.PixelHeight / dpi;
        FitImage.Visibility = Visibility.Collapsed;
        ZoomScroll.Visibility = ZoomBadge.Visibility = Visibility.Visible;
        ZoomText.Text = $"100 %   ·   {_full.PixelWidth} × {_full.PixelHeight}" + (item.DisplayIsRaw ? "   ·   " + Loc.T("Cu_ZoomPreview") : "");
        ZoomScroll.UpdateLayout();
        ZoomScroll.ScrollToHorizontalOffset(_zoomRel.X * ZoomImage.Width - ZoomScroll.ViewportWidth / 2);
        ZoomScroll.ScrollToVerticalOffset(_zoomRel.Y * ZoomImage.Height - ZoomScroll.ViewportHeight / 2);
    }

    private void OnFitClick(object sender, MouseButtonEventArgs e)
    {
        if (FitImage.Source is null || FitImage.ActualWidth <= 0) return;
        var p = e.GetPosition(FitImage);
        ToggleZoom(new Point(p.X / FitImage.ActualWidth, p.Y / FitImage.ActualHeight));
    }

    private void OnZoomDown(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = e.GetPosition(Stage);
        _dragOffset = new Point(ZoomScroll.HorizontalOffset, ZoomScroll.VerticalOffset);
        ZoomScroll.CaptureMouse();
    }

    private void OnZoomMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragFrom is null) return;
        var p = e.GetPosition(Stage);
        ZoomScroll.ScrollToHorizontalOffset(_dragOffset.X - (p.X - _dragFrom.Value.X));
        ZoomScroll.ScrollToVerticalOffset(_dragOffset.Y - (p.Y - _dragFrom.Value.Y));
    }

    private void OnZoomUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragFrom is null) return;
        var moved = e.GetPosition(Stage) - _dragFrom.Value;
        _dragFrom = null;
        ZoomScroll.ReleaseMouseCapture();
        if (ZoomImage.Width > 0 && ZoomImage.Height > 0)
            _zoomRel = new Point((ZoomScroll.HorizontalOffset + ZoomScroll.ViewportWidth / 2) / ZoomImage.Width,
                                 (ZoomScroll.VerticalOffset + ZoomScroll.ViewportHeight / 2) / ZoomImage.Height);
        if (moved.Length < 4) ToggleZoom(null);   // et klikk uten å dra går tilbake til hele bildet
    }

    /// <summary>Musehjulet blar også i 100 %, så skarpheten kan sammenlignes på samme sted i bildene.</summary>
    private void OnZoomWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        Show(_index + (e.Delta < 0 ? 1 : -1));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_loaded && !e.Handled && Stage.IsMouseOver) Show(_index + (e.Delta < 0 ? 1 : -1));
    }

    // ---- Flytt forkastede til karantene ----

    private async void OnQuarantine(object sender, RoutedEventArgs e)
    {
        var rejected = _items.Where(i => i.Mark == CullMark.Reject).ToList();
        if (rejected.Count == 0) return;
        var files = rejected.SelectMany(i => i.Files).Where(File.Exists).Select(p => new FileInfo(p))
            .Select(fi => new PhotoFile { FullPath = fi.FullName, Directory = fi.DirectoryName!, Name = fi.Name, Size = fi.Length }).ToList();
        string root = Path.GetPathRoot(_folder) ?? "";
        string msg = string.Format(Loc.T("Cu_ConfirmQuarantine"), rejected.Count.ToString("N0"), files.Count.ToString("N0"),
            SizeConverter.Format(files.Sum(f => f.Size)), Path.Combine(root, PhotoScanner.QuarantineFolderName));
        if (MessageBox.Show(this, msg, AppLinks.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        IsEnabled = false;
        try
        {
            int failed = 0;
            var moved = await Task.Run(() => PhotoScanner.MoveToQuarantine(files, out failed));
            var current = Current;
            foreach (var it in rejected.Where(i => !File.Exists(i.DisplayPath)))
            {
                _cache.Remove(it);
                _items.Remove(it);
            }
            PhotoCull.AssignSeries(_items);
            PhotoCull.SaveMarks(_folder, _items);
            UpdateCounts();
            int at = current is null ? 0 : _items.IndexOf(current);
            Show(at >= 0 ? at : Math.Min(_index, _items.Count - 1));
            MessageBox.Show(this, string.Format(Loc.T("Ph_Quarantined"), moved.Count.ToString("N0"),
                    SizeConverter.Format(moved.Sum(f => f.Size)), PhotoScanner.QuarantineFolderName)
                + (failed > 0 ? "\n" + string.Format(Loc.T("Ph_Failed"), failed.ToString("N0")) : ""),
                AppLinks.AppName, MessageBoxButton.OK, failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        finally { IsEnabled = true; }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _cts.Cancel();
        if (_loaded) PhotoCull.SaveMarks(_folder, _items);
    }
}
