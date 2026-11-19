using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace RkFlasher;

/// <summary>
/// The installed stock programs for one ECM address. Closes with the chosen
/// file's path, "" for "let me pick another file", or null for cancel.
/// </summary>
public partial class StockPickerWindow : Window
{
    public const string OtherFile = "";

    public StockPickerWindow() : this(new List<RkStockLibrary.Entry>(), 0)
    {
    }

    public StockPickerWindow(List<RkStockLibrary.Entry> entries, byte ecu)
        : this("Recover with a stock program",
            string.Format("The ECM at 0x{0:X2} is in recovery mode. Pick the stock program to write; the newest is first.", ecu),
            entries.Select(e => (e.Installs, RkStockLibrary.PathOf(e))).ToList())
    {
    }

    /// <summary>Any list of files to pick one from: what is shown, and the path it stands for.</summary>
    public StockPickerWindow(string title, string head, List<(string Label, string Path)> items)
    {
        InitializeComponent();
        Title = title;
        _paths = items.Select(i => i.Path).ToList();
        HeadText.Text = head;
        List.ItemsSource = items.Select(i => i.Label).ToList();
        List.SelectedIndex = items.Count > 0 ? 0 : -1;
        UseButton.IsEnabled = items.Count > 0;
    }

    private readonly List<string> _paths;

    private void OnUse(object sender, RoutedEventArgs e)
    {
        if (List.SelectedIndex >= 0)
            Close(_paths[List.SelectedIndex]);
    }

    private void OnOther(object sender, RoutedEventArgs e) => Close(OtherFile);

    private void OnCancel(object sender, RoutedEventArgs e) => Close((string)null);
}
