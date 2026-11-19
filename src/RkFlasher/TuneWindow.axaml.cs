using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace RkFlasher;

/// <summary>
/// The tuning workbench: an image plus a defs file on the left list, the
/// selected scalar or table on the right. Edits go through RkTuneImage's
/// ROM-address setters only (Apply buttons -- nothing writes on keystroke),
/// so every change is logged and every save is checksum-balanced the same
/// way the flash path demands. Purely file-side; the CAN buttons live in
/// the main window.
/// </summary>
public partial class TuneWindow : Window
{
    private sealed record Entry(RkCalDefs.Scalar Scalar, RkCalDefs.TableDef Table)
    {
        public bool IsScalar => Scalar is not null;
        public string Label => Scalar is { } s
            ? string.Format("{0}  [{1:X6}]", s.Name, s.Rom)
            : string.Format("{0}  [{1:X6}]  {2}×{3}", Table.Name, Table.DataRom, Table.Cols, Table.Rows);
    }

    private RkCalDefs _defs;
    private RkTuneImage _image;
    private List<Entry> _entries = new();
    private List<Entry> _shown = new();
    private Entry _selected;
    private bool _dirty;                                   // unapplied edits in the editor

    // Rebuilt when a table is selected: cell (row, col) -> its TextBox.
    private Dictionary<(int Row, int Col), TextBox> _cells;

    public TuneWindow()
    {
        InitializeComponent();
        TryAutoLoadDefs();
    }

    private void Log(string line)
    {
        LogBox.Text += line + Environment.NewLine;
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    private void SetStatus(string text) => StatusText.Text = text;

    // ---------------------------------------------------------- loading ----

    /// <summary>Walks up from the working directory for defs/*.json, the way dotnet run leaves it.</summary>
    private void TryAutoLoadDefs()
    {
        // next to the app first (a published app carries its defs)
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        {
            var defsDir = Path.Combine(dir.FullName, "defs");
            if (!Directory.Exists(defsDir))
                continue;
            var json = Directory.GetFiles(defsDir, "*.json").OrderBy(p => p).FirstOrDefault();
            if (json is not null)
            {
                LoadDefs(json);
                return;
            }
        }
    }

    private void LoadDefs(string path)
    {
        try
        {
            _defs = RkCalDefs.Load(path);
            Log(string.Format("defs: {0} — {1} scalars, {2} tables",
                Path.GetFileName(path), _defs.Scalars.Count, _defs.Tables.Count));
            RebuildList();
        }
        catch (Exception ex)
        {
            Log("defs refused: " + ex.Message);
            _defs = null;
            RebuildList();
        }
    }

    private async void OnOpenDefs(object sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Pick a definitions file",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Definitions") { Patterns = new[] { "*.json" } },
                new FilePickerFileType("All files") { Patterns = new[] { "*" } },
            },
        });
        string path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (path is not null)
            LoadDefs(path);
    }

    private async void OnOpenImage(object sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Pick an image to tune",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Calibration images") { Patterns = new[] { "*.bin", "*.rwd", "*.gz" } },
                new FilePickerFileType("All files") { Patterns = new[] { "*" } },
            },
        });
        string path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (path is null)
            return;

        OpenImageButton.IsEnabled = false;
        try
        {
            RkTuneImage image = await Task.Run(() => path.EndsWith(".rwd", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? RkTuneImage.OpenRwd(path)
                : RkTuneImage.OpenBin(path));
            _image = image;
            _dirty = false;
            Log("image: " + Path.GetFileName(path)
                + (image.Source is null ? " (bin)" : " (rewrite file — save .rwd stays available)"));
            if (image.Source is null)
                Log("checksum " + image.ChecksumState());
            RebuildEditor(null);
            RefreshSaveButtons();
        }
        catch (Exception ex)
        {
            Log("image refused: " + ex.Message);
        }
        finally
        {
            OpenImageButton.IsEnabled = true;
        }
    }

    private void RefreshSaveButtons()
    {
        SaveBinButton.IsEnabled = _image is not null;
        SaveRwdButton.IsEnabled = _image?.Source is not null;
    }

    // ------------------------------------------------------------ listing ----

    private void RebuildList()
    {
        _entries.Clear();
        if (_defs is not null)
        {
            _entries.AddRange(_defs.Scalars.Select(s => new Entry(s, null)));
            _entries.AddRange(_defs.Tables.Select(t => new Entry(null, t)));
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = (SearchBox.Text ?? "").Trim().ToLowerInvariant();
        IEnumerable<Entry> source = _entries;
        if (q.Length > 0)
            source = _entries.Where(e => e.Label.ToLowerInvariant().Contains(q)
                || (e.Scalar?.Id ?? e.Table.Id).ToLowerInvariant().Contains(q));
        _shown = source.ToList();
        EntryList.ItemsSource = _shown.Select(e => e.Label).ToList();
        if (_shown.Count > 0)
            EntryList.SelectedIndex = 0;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnEntrySelected(object sender, SelectionChangedEventArgs e)
    {
        if (_dirty)
            Log("switched away with unapplied edits -- they are NOT in the image");
        _dirty = false;
        _selected = EntryList.SelectedIndex >= 0 && EntryList.SelectedIndex < _shown.Count
            ? _shown[EntryList.SelectedIndex]
            : null;
        RebuildEditor(_selected);
    }

    // ------------------------------------------------------------ editing ----

    private void RebuildEditor(Entry entry)
    {
        EditorPanel.Children.Clear();
        _cells = null;
        if (entry is null || _image is null)
            return;

        if (entry.IsScalar)
            BuildScalarEditor(entry.Scalar);
        else
            BuildTableEditor(entry.Table);
    }

    private TextBlock Heading(string text)
    {
        return new TextBlock { Text = text, FontWeight = FontWeight.Bold,
            Margin = new Avalonia.Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
    }

    private TextBlock Note(string text)
    {
        return new TextBlock { Text = text, Opacity = 0.7, Margin = new Avalonia.Thickness(0, 0, 0, 6),
            TextWrapping = TextWrapping.Wrap };
    }

    private void BuildScalarEditor(RkCalDefs.Scalar s)
    {
        bool ascii = s.Type == "ascii14";
        string current = ascii ? _image.GetAscii(s.Rom, 14) : _image.GetU16(s.Rom).ToString();
        var box = new TextBox { Text = current, Width = 220, HorizontalAlignment = HorizontalAlignment.Left,
            FontFamily = new FontFamily("JetBrains Mono, Menlo, monospace") };
        var apply = new Button { Content = "Apply", Margin = new Avalonia.Thickness(0, 8, 0, 0) };

        EditorPanel.Children.Add(Heading(string.Format("{0}  [{1:X6}]  {2}", s.Name, s.Rom, s.Confidence)));
        string stock = s.Peers is { Count: > 0 }
            ? " · peers " + string.Join(", ", s.Peers.Select(p => p.Key + " " + p.Value))
            : "";
        string readers = string.IsNullOrEmpty(s.ReadBy) ? "" : " · read by " + s.ReadBy;
        EditorPanel.Children.Add(Note(string.Format("stock {0} {1}{2}{3}",
            s.StockText ?? s.Stock.ToString(), s.Unit, stock, readers)));
        EditorPanel.Children.Add(box);
        EditorPanel.Children.Add(apply);

        box.TextChanged += (_, _) => { _dirty = true; apply.Content = "Apply *"; };
        apply.Click += (_, _) =>
        {
            if (ascii)
            {
                try { _image.SetAscii(s.Rom, 14, box.Text.Trim()); }
                catch (Exception ex) { Log("refused: " + ex.Message); return; }
            }
            else
            {
                if (!TryNum(box.Text, out ushort value))
                {
                    Log("not a number: " + box.Text);
                    return;
                }
                _image.SetU16(s.Rom, value);
            }
            _dirty = false;
            apply.Content = "Apply";
            LogApplied();
        };
    }

    private void BuildTableEditor(RkCalDefs.TableDef t)
    {
        (ushort[] axis, ushort[] data) = _image.ReadTable(t);
        // calmap reads the belt values signed when the table dips below zero.
        bool signed = t.ValueMin < 0;

        EditorPanel.Children.Add(Heading(string.Format("{0}  [{1:X6}]  {2}×{3}  {4}",
            t.Name, t.DataRom, t.Rows, t.Cols, t.Confidence)));
        EditorPanel.Children.Add(Note(string.Format("axis [{0:X6}] {1} ×{2} · values {3}..{4}{5}{6}",
            t.AxisRom, t.AxisUnit, t.AxisN, t.ValueMin, t.ValueMax, signed ? " (signed)" : "",
            string.IsNullOrEmpty(t.ReadBy) ? "" : " · read by " + t.ReadBy)));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });   // row index
        for (int c = 0; c < t.Cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });           // axis header
        for (int r = 0; r < t.Rows; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var mono = new FontFamily("JetBrains Mono, Menlo, monospace");
        for (int c = 0; c < t.Cols; c++)
        {
            var head = new TextBlock { Text = c < t.AxisN ? axis[c].ToString() : "",
                FontFamily = mono, Margin = new Avalonia.Thickness(4, 2),
                TextAlignment = TextAlignment.Right };
            Grid.SetColumn(head, c + 1);
            Grid.SetRow(head, 0);
            grid.Children.Add(head);
        }

        _cells = new Dictionary<(int, int), TextBox>();
        var apply = new Button { Content = "Apply table", Margin = new Avalonia.Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left };
        for (int r = 0; r < t.Rows; r++)
        {
            var index = new TextBlock { Text = r.ToString(), FontFamily = mono, Opacity = 0.6,
                Margin = new Avalonia.Thickness(2), TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(index, 0);
            Grid.SetRow(index, r + 1);
            grid.Children.Add(index);

            for (int c = 0; c < t.Cols; c++)
            {
                ushort v = data[r * t.Cols + c];
                var box = new TextBox { Text = signed ? ((short)v).ToString() : v.ToString(),
                    Width = 62, Margin = new Avalonia.Thickness(2, 1), Padding = new Avalonia.Thickness(3),
                    FontFamily = mono, TextAlignment = TextAlignment.Right,
                    HorizontalAlignment = HorizontalAlignment.Left };
                Grid.SetColumn(box, c + 1);
                Grid.SetRow(box, r + 1);
                grid.Children.Add(box);
                _cells[(r, c)] = box;
                box.TextChanged += (_, _) => { _dirty = true; apply.Content = "Apply table *"; };
            }
        }

        EditorPanel.Children.Add(grid);
        EditorPanel.Children.Add(apply);
        apply.Click += (_, _) =>
        {
            int applied = 0;
            for (int r = 0; r < t.Rows; r++)
                for (int c = 0; c < t.Cols; c++)
                {
                    if (!TryNum(_cells[(r, c)].Text, out ushort value))
                    {
                        Log(string.Format("cell {0},{1} is not a number: {2}", r, c, _cells[(r, c)].Text));
                        return;
                    }
                    int before = _image.Changes.Count;
                    _image.SetU16((uint)(t.DataRom + 2 * (r * t.Cols + c)), value);
                    applied += _image.Changes.Count - before;
                }
            _dirty = false;
            apply.Content = "Apply table";
            LogApplied();
        };
    }

    private void LogApplied()
    {
        Log(string.Format("checksum now {0}", _image.ChecksumState()));
        if (_image.Source is null)
            Log("this is a bin-backed image; Save .rwd needs a rewrite file as the source");
    }

    /// <summary>Accepts decimal, or hex with a 0x prefix -- the two ways people write these values.</summary>
    private static bool TryNum(string text, out ushort value)
    {
        string t = (text ?? "").Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ushort.TryParse(t[2..], System.Globalization.NumberStyles.HexNumber, null, out value);
        return ushort.TryParse(t, out value);
    }

    // ------------------------------------------------------------ saving ----

    private async void OnSaveBin(object sender, RoutedEventArgs e)
    {
        if (_image is null || _dirty)
        {
            if (_dirty)
                Log("apply the pending edits first");
            return;
        }
        string suggested = Path.GetFileNameWithoutExtension(_image.OpenedFrom) + ".tuned.bin";
        IStorageFile file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = "Save tuned image (.bin)", SuggestedFileName = suggested });
        string path = file?.TryGetLocalPath();
        if (path is null)
            return;
        try
        {
            string sha = _image.SaveBin(path);
            Log("saved " + path);
            Log("sha256 " + sha);
            RefreshSaveButtons();
        }
        catch (Exception ex)
        {
            Log("save refused: " + ex.Message);
        }
    }

    private async void OnSaveRwd(object sender, RoutedEventArgs e)
    {
        if (_image?.Source is null || _dirty)
        {
            if (_dirty)
                Log("apply the pending edits first");
            return;
        }
        string suggested = Path.GetFileNameWithoutExtension(_image.OpenedFrom) + ".tuned.rwd";
        IStorageFile file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { Title = "Save tuned rewrite file (.rwd)", SuggestedFileName = suggested });
        string path = file?.TryGetLocalPath();
        if (path is null)
            return;
        try
        {
            string sha = _image.SaveRwd(path);
            Log("saved " + path + " — flashable, payload re-scrambled with the file's own keys");
            Log("sha256 " + sha);
        }
        catch (Exception ex)
        {
            Log("save refused: " + ex.Message);
        }
    }
}
