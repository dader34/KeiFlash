using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace KeiFlash;

/// <summary>The Tune, Live and Codes tabs.</summary>
public partial class MainWindow
{
    // ---- shared ---------------------------------------------------------

    private readonly object _obdLock = new();          // one OBD exchange at a time on the link
    private List<ushort> _dtcWanted = new();           // monitors the armed flash will switch off

    private static readonly IBrush Ready = new SolidColorBrush(Color.Parse("#4C9A66"));
    private static readonly IBrush Located = new SolidColorBrush(Color.Parse("#C93578"));
    private static readonly IBrush Todo = new SolidColorBrush(Color.Parse("#B48AA0"));

    private void InitTabs()
    {
        BuildTune();
        BuildLive();
    }

    /// <summary>A diagnostic channel to the identified ECM, or null (with a log line) when there is none to use.</summary>
    private IsoTp ObdChannel(string what)
    {
        if (_link is null || _ecu is not byte ecu)
        {
            Log(what + ": connect and identify an ECM first");
            return null;
        }
        if (_recovery)
        {
            Log(what + ": the ECM is in recovery mode");
            return null;
        }
        if (_dumpCts is not null || _flashCts is not null)
        {
            Log(what + ": wait for the read or flash to finish");
            return null;
        }
        return new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
    }

    // ---- Tune -----------------------------------------------------------

    private sealed record TuneRow(string Label, string Value, string Unit, string Note);

    private sealed record TuneSection(string Name, int Status, string Blurb, bool Editor, params TuneRow[] Rows);

    private static TuneRow None(string label, string note = "Not located in the program yet.") =>
        new(label, "—", "", note);

    // Status: 0 working today, 1 located (edit it in the table editor), 2 not located yet.
    private static readonly TuneSection[] TuneSections =
    {
        new("Spark & Fuel Tables", 1, "The base ignition tables are located and open in the table editor. The fuel tables are not located yet.", true,
            new TuneRow("Ignition table A", "20 × 10", "cells", "500–5,550 rpm by manifold pressure."),
            new TuneRow("Ignition table B", "20 × 10", "cells", "1,300–6,900 rpm by manifold pressure."),
            None("Fuel tables")),
        new("Spark Compensation", 2, "Adjustments the computer adds to base timing for temperature and other conditions.", false,
            None("Coolant temperature trim"), None("Intake air temperature trim"), None("Idle spark control")),
        new("Fuel Compensation", 2, "Adjustments to fuelling for temperature, start-up and acceleration.", false,
            None("Warm-up enrichment"), None("Acceleration enrichment"), None("Injector scaling")),
        new("Fuel Feedback", 2, "When the computer trims fuel from the oxygen sensors and what mixture it aims for.", false,
            None("Target mixture table"), None("Feedback exit by load"), None("Rear sensor trim")),
        new("Knock Control", 2, "How strongly the computer listens for knock and how much timing it removes.", false,
            None("Sensitivity by rpm"), None("Maximum retard"), None("Recovery rate")),
        new("Cam Switch Points", 2, "Where the high-lift cam profile engages and releases.", false,
            None("Engage rpm"), None("Release rpm"), None("Minimum load to engage")),
        new("Pedal Response", 2, "How far the throttle opens for a given pedal position.", false,
            None("Pedal to throttle table"), None("Throttle opening limit")),
        new("Idle", 2, "Target idle speed and how the computer holds it.", false,
            None("Target idle by temperature"), None("Idle with air conditioning on")),
        new("Rev Limits", 1, "Where fuel is cut at high engine speed and where it returns.", true,
            new TuneRow("Fuel cut", "6,500", "rpm", "Stock value."),
            new TuneRow("Fuel returns", "6,000", "rpm", "Stock value.")),
        new("Launch Limiter", 2, "A lower rev limit that applies only while the car is standing still. This is new code, not a stock table.", false,
            None("Launch rpm", "Not built yet."), None("Active below this speed", "Not built yet.")),
        new("Speed Limit", 1, "The road-speed limiter. The automatic transmission has its own limits and may still upshift.", true,
            new TuneRow("Limiter", "163.8", "km/h", "Stock value in 37805-RK2-A960.")),
        new("Overrun Fuel Cut", 2, "When fuel is switched off as you lift off the pedal, and when it comes back.", false,
            None("Cut entry rpm"), None("Fuel resume rpm"), None("Delay before cut")),
        new("Map Slots", 0, "Two calibrations in one program, for images built with the map switch. Hold CANCEL for two seconds with cruise main on and cruise not engaged to swap. The car returns to slot 1 after the key is switched off.", false,
            new TuneRow("Slot 1", "stock", "", "Stock ignition timing everywhere."),
            new TuneRow("Slot 2", "−10.5", "°", "Stock, except with the throttle closed above 800 rpm.")),
    };

    private static readonly string[] StatusWords = { "ready", "located", "to do" };
    private static readonly string[] StatusLong = { "Working today", "Located: edit it in the table editor", "Not located yet" };

    private static IBrush StatusBrush(int status) => status == 0 ? Ready : status == 1 ? Located : Todo;

    private void BuildTune()
    {
        foreach (TuneSection s in TuneSections)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock { Text = s.Name, VerticalAlignment = VerticalAlignment.Center });
            var tag = new TextBlock
            {
                Text = StatusWords[s.Status], Foreground = StatusBrush(s.Status), FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(tag, 1);
            row.Children.Add(tag);
            TuneList.Items.Add(new ListBoxItem { Content = row, Tag = s });
        }
        TuneList.SelectedIndex = 0;
    }

    private void OnTuneSection(object sender, SelectionChangedEventArgs e)
    {
        if (TuneList.SelectedItem is not ListBoxItem { Tag: TuneSection s })
            return;
        TuneTitle.Text = s.Name;
        TuneStatus.Text = StatusLong[s.Status];
        TuneStatus.Foreground = StatusBrush(s.Status);
        TuneBlurb.Text = s.Blurb;
        TuneButton.IsVisible = s.Editor;
        TuneRows.Children.Clear();
        foreach (TuneRow r in s.Rows)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 8) };
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock { Text = r.Label, FontWeight = FontWeight.Medium });
            left.Children.Add(new TextBlock { Text = r.Note, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
            g.Children.Add(left);
            var value = new TextBlock
            {
                Text = r.Unit.Length > 0 ? r.Value + " " + r.Unit : r.Value, FontSize = 16,
                FontFamily = new FontFamily("JetBrains Mono, Menlo, monospace"),
                Opacity = r.Value == "—" ? 0.5 : 1, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 0, 0),
            };
            Grid.SetColumn(value, 1);
            g.Children.Add(value);
            TuneRows.Children.Add(g);
        }
        TuneRowsBorder.IsVisible = s.Rows.Length > 0;
    }

    // ---- Live -----------------------------------------------------------

    private readonly Dictionary<string, TextBlock> _liveCells = new();
    private CancellationTokenSource _liveCts;
    private Task _liveTask;

    private void BuildLive()
    {
        var tiles = new List<(string Key, string Label, string Unit)>();
        foreach (RkDataList.Field f in RkDataList.Fields)
            tiles.Add((f.Key, f.Label, f.Unit));
        foreach (RkObd.Value o in RkObd.Values)
            if (tiles.All(t => t.Key != o.Key))
                tiles.Add((o.Key, o.Label, o.Unit));
        foreach (var v in tiles)
        {
            var value = new TextBlock
            {
                Text = "—", FontSize = 22, FontFamily = new FontFamily("avares://KeiFlash/Assets/Fonts#DotGothic16"),
            };
            var unit = new TextBlock { Text = v.Unit, FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5, 0, 0, 3) };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(value);
            line.Children.Add(unit);
            var cell = new StackPanel { Spacing = 3, Margin = new Thickness(12, 9) };
            cell.Children.Add(new TextBlock { Text = v.Label, FontSize = 12, Opacity = 0.65 });
            cell.Children.Add(line);
            LivePanel.Children.Add(new Border
            {
                Width = 190, Margin = new Thickness(0, 0, 8, 8), Classes = { "tile" }, Child = cell,
            });
            _liveCells[v.Key] = value;
        }
    }

    private void OnLiveFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(RkLiveLog.DefaultDirectory);
        OpenInSystem(RkLiveLog.DefaultDirectory);
    }

    private void OnLiveToggle(object sender, RoutedEventArgs e)
    {
        if (_liveCts is not null)
        {
            StopLive();
            return;
        }
        IsoTp uds = ObdChannel("live data");
        if (uds is null)
        {
            LiveNote.Text = "Connect and identify an ECM first.";
            return;
        }
        bool record = LiveRecordBox.IsChecked == true;
        var cts = new CancellationTokenSource();
        _liveCts = cts;
        LiveButton.Content = "Stop";
        LiveRecordBox.IsEnabled = false;
        LiveNote.Text = "starting…";
        _liveTask = Task.Run(() => LiveLoop(uds, record, cts.Token));
    }

    private void LiveLoop(IsoTp uds, bool record, CancellationToken stop)
    {
        RkLiveLog log = null;
        string ended = "stopped";
        try
        {
            // The data list carries most values in one request; an ECM that
            // answers it is read that way, with the standard requests kept
            // only for what the data list does not cover.
            // The data list's layout is the TL 3.7's; another family's blocks would decode as nonsense.
            Dictionary<ushort, byte[]> probe = null;
            if (RkFamily.Of(_ecuVersion)?.Full != false)
                lock (_obdLock)
                    probe = RkDataList.ReadBlocks(uds);
            bool blocks = probe is not null;
            // every key the data list can supply, reported or not at this moment
            var first = RkDataList.Fields.ToDictionary(f => f.Key, _ => 0.0);
            var have = new List<RkObd.Value>();
            foreach (RkObd.Value v in RkObd.Values)
            {
                if (stop.IsCancellationRequested)
                    return;
                if (blocks && first.ContainsKey(v.Key))
                    continue;
                lock (_obdLock)
                    if (RkObd.Read(uds, v, 200) is not null)
                        have.Add(v);
            }
            if (!blocks && have.Count == 0)
            {
                ended = "the ECM answered none of the live values";
                return;
            }
            var columns = new List<(string Key, string Format)>();
            if (blocks)
                columns.AddRange(RkDataList.Fields.Select(f => (f.Key, f.Format)));
            columns.AddRange(have.Select(v => (v.Key, v.Format)));
            if (record)
                log = new RkLiveLog(columns);
            string file = (blocks ? "data list · " : "standard values · ")
                + (log is null ? "not recording" : "recording to " + Path.GetFileName(log.FilePath));
            var latest = new Dictionary<string, double>();
            var clock = Stopwatch.StartNew();
            for (long round = 0; !stop.IsCancellationRequested; round++)
            {
                if (blocks)
                {
                    Dictionary<ushort, byte[]> raw;
                    lock (_obdLock)
                        raw = RkDataList.ReadBlocks(uds);
                    if (raw is not null)
                    {
                        // a field with nothing to report goes blank; it does not keep its last value
                        foreach (RkDataList.Field f in RkDataList.Fields)
                            latest.Remove(f.Key);
                        foreach (var kv in RkDataList.Decode(raw))
                            latest[kv.Key] = kv.Value;
                        log?.WriteBlocks(clock.Elapsed.TotalSeconds, RkDataList.Fast, raw);
                    }
                }
                foreach (RkObd.Value v in have)
                {
                    if (stop.IsCancellationRequested)
                        break;
                    // beside the data list the standard values are extras: one in ten rounds
                    if ((v.Slow || blocks) && round % 10 != 0)
                        continue;
                    double? x;
                    lock (_obdLock)
                        x = RkObd.Read(uds, v);
                    if (x is double value)
                        latest[v.Key] = value;
                }
                log?.Write(clock.Elapsed.TotalSeconds, latest);
                if (round % 4 == 0)
                {
                    var shown = columns.ToDictionary(c => c.Key, c => latest.TryGetValue(c.Key, out double x)
                        ? x.ToString(c.Format, System.Globalization.CultureInfo.InvariantCulture) : "—");
                    string note = file + " · " + clock.Elapsed.ToString(@"m\:ss");
                    Dispatcher.UIThread.Post(() =>
                    {
                        foreach (var kv in shown)
                            _liveCells[kv.Key].Text = kv.Value;
                        LiveNote.Text = note;
                    });
                }
            }
            if (log is not null)
                ended = "saved " + Path.GetFileName(log.FilePath);
        }
        catch (Exception ex)
        {
            ended = "stopped: " + ex.Message;
        }
        finally
        {
            log?.Dispose();
            string text = ended;
            Dispatcher.UIThread.Post(() =>
            {
                if (_liveCts is not null && _liveCts.Token == stop)
                    _liveCts = null;
                LiveButton.Content = "Start";
                LiveRecordBox.IsEnabled = true;
                LiveNote.Text = text;
            });
        }
    }

    /// <summary>Ends a live session and waits for its last exchange, so the link is free for whatever comes next.</summary>
    private void StopLive()
    {
        CancellationTokenSource cts = _liveCts;
        if (cts is null)
            return;
        cts.Cancel();
        try
        {
            _liveTask?.Wait(2000);
        }
        catch (AggregateException)
        {
        }
        _liveCts = null;
    }

    // ---- Codes ----------------------------------------------------------

    /// <summary>
    /// The monitors the next flash is asked to switch off. The Codes tab no
    /// longer has switches for this, so none are; RkDtcOff and the flash
    /// step that applies it are still in place for when a control returns.
    /// </summary>
    private static List<ushort> MonitorsWantedOff() => new();

    private async void OnCodesRead(object sender, RoutedEventArgs e)
    {
        IsoTp uds = ObdChannel("read codes");
        if (uds is null)
        {
            CodesView.Text = "Connect and identify an ECM first.";
            return;
        }
        CodesReadButton.IsEnabled = false;
        try
        {
            var (stored, pending) = await Task.Run(() =>
            {
                lock (_obdLock)
                    return RkObd.ReadCodes(uds);
            });
            var lines = new List<string> { "read " + DateTime.Now.ToString("HH:mm:ss"), "" };
            lines.AddRange(Describe("stored", stored));
            lines.AddRange(Describe("pending", pending));
            CodesView.Text = string.Join(Environment.NewLine, lines);
            Log("trouble codes: stored " + Summary(stored) + "; pending " + Summary(pending));
        }
        catch (Exception ex)
        {
            CodesView.Text = "could not read codes: " + ex.Message;
            Log("read codes failed: " + ex.Message);
        }
        finally
        {
            CodesReadButton.IsEnabled = true;
        }
    }

    private static string Summary(List<string> codes) =>
        codes is null ? "no answer" : codes.Count == 0 ? "none" : string.Join(", ", codes);

    private static IEnumerable<string> Describe(string kind, List<string> codes)
    {
        if (codes is null)
            return new[] { kind.PadRight(9) + "no answer" };
        if (codes.Count == 0)
            return new[] { kind.PadRight(9) + "none" };
        return codes.Select(c => kind.PadRight(9) + c);
    }

    private async void OnCodesClear(object sender, RoutedEventArgs e)
    {
        IsoTp uds = ObdChannel("clear codes");
        if (uds is null)
            return;
        int answer = await ChoiceWindow.Ask(this, "Clear codes", "Clear the stored trouble codes?",
            "This also resets the ECM's monitor results. Do it with the ignition on and the engine off.",
            "Clear", "Cancel");
        if (answer != 0)
            return;
        CodesClearButton.IsEnabled = false;
        try
        {
            bool ok = await Task.Run(() =>
            {
                lock (_obdLock)
                    return RkObd.ClearCodes(uds);
            });
            Log(ok ? "trouble codes cleared" : "the ECM did not confirm clearing the codes");
            CodesView.Text = ok ? "cleared " + DateTime.Now.ToString("HH:mm:ss") : "The ECM did not confirm. Try with the engine off.";
        }
        catch (Exception ex)
        {
            Log("clear codes failed: " + ex.Message);
        }
        finally
        {
            CodesClearButton.IsEnabled = true;
        }
    }
}
