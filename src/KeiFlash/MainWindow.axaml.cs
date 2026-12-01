using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace KeiFlash;

public partial class MainWindow : Window
{
    private ICanLink _link;
    private string _ecuVersion;                          // what it reported then; null if it refused the read
    private byte? _ecu;                                  // the address that answered the last identify
    private CancellationTokenSource _dumpCts;
    private RkFlashImage _flashImage;                    // armed by the file picker; the confirm click writes it
    private string _flashPath;
    private CancellationTokenSource _flashCts;
    private byte[] _knownApp;                            // the app image this session last read or wrote; null = unknown
    private string _knownVin;                            // the ECM (by VIN) that image belongs to
    private RkFastPatch _fastPatch;                      // the patch that fits the armed image, if any
    private readonly List<RkFastPatch> _fastPatches = new();   // defs/*fastpatch*.json, one per program version
    private bool _fastPatchLooked;

    /// <summary>gs_usb adapters first (candleLight firmware, no serial port), then slcan serial ports.</summary>
    private const string GsUsbPrefix = "gs_usb ";

    public MainWindow()
    {
        InitializeComponent();
        // The footer status is red while no adapter is open and green once
        // one is; it follows every change of the text.
        StatusText.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
                ColourStatus();
        };
        RefreshPorts();
        ColourStatus();
        InitTabs();
    }

    private static readonly IBrush Disconnected = new SolidColorBrush(Color.Parse("#D6334F"));
    private static readonly IBrush Connected = new SolidColorBrush(Color.Parse("#4C9A66"));

    private void ColourStatus()
    {
        IBrush brush = _link is null ? Disconnected : Connected;
        StatusText.Foreground = brush;
        StatusDot.Fill = brush;
    }

    private void Log(string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            StopWritingDots();                          // whatever comes next ends the animation
            foreach (string part in (line ?? "").Split('\n'))
            {
                string text = part.TrimEnd('\r');
                // "log: <file>": the name is a link that opens the file
                if (text.StartsWith(LogLinePrefix, StringComparison.Ordinal)
                    && File.Exists(Path.Combine(RkFlashLog.DefaultDirectory, text[LogLinePrefix.Length..])))
                {
                    LogBox.Inlines.Add(new Run(LogLinePrefix));
                    LogBox.Inlines.Add(new InlineUIContainer
                    {
                        Child = LogLink(text[LogLinePrefix.Length..]),
                        BaselineAlignment = BaselineAlignment.TextBottom,
                    });
                }
                else
                    LogBox.Inlines.Add(new Run(text));
                LogBox.Inlines.Add(new LineBreak());
                // The transfer says nothing for a minute and a half: a
                // "Writing" line with moving dots shows it is alive.
                if (text.StartsWith("download accepted:", StringComparison.Ordinal))
                    StartWritingDots();
            }
            LogScroll.ScrollToEnd();
        });
    }

    private Run _writingDots;                            // the dots of a live "Writing" line
    private DispatcherTimer _writingTimer;

    /// <summary>Adds "Writing." to the log and steps its dots 1, 2, 3, 1, ... until the next line.</summary>
    private void StartWritingDots()
    {
        _writingDots = new Run(".");
        LogBox.Inlines.Add(new Run("Writing"));
        LogBox.Inlines.Add(_writingDots);
        LogBox.Inlines.Add(new LineBreak());
        _writingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _writingTimer.Tick += (_, _) =>
        {
            if (_writingDots is not null)
                _writingDots.Text = new string('.', _writingDots.Text.Length % 3 + 1);
        };
        _writingTimer.Start();
    }

    /// <summary>Stops the animation and leaves the line as "Writing...".</summary>
    private void StopWritingDots()
    {
        if (_writingDots is null)
            return;
        _writingTimer?.Stop();
        _writingTimer = null;
        _writingDots.Text = "...";
        _writingDots = null;
    }

    /// <summary>
    /// Security check: each of the four levels is asked for a seed and
    /// given its stock key, once. It shows which levels a tuner has
    /// changed. Only level 41 opens the memory read; the others are checked
    /// to see how far a lock goes.
    /// </summary>
    private async void OnSecurityCheck(object sender, RoutedEventArgs e)
    {
        if (_link is null || _ecu is not byte ecu || _dumpCts is not null || _flashCts is not null)
            return;
        int answer = await ChoiceWindow.Ask(this, "Security check",
            "Check which security levels take their stock key?",
            "Each of the four levels (03, 05, 01, 41) is asked for a seed and answered with the stock key, "
            + "one attempt each. Nothing is read, written or erased. A level whose key has been changed "
            + "refuses it; the ECM may then make that level wait before it accepts another attempt.",
            "Cancel", "Check");
        if (answer != 1 || _link is null)
            return;
        SecurityButton.IsEnabled = false;
        try
        {
            var results = await Task.Run(() =>
            {
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                return RkSecurity.CheckLevels(uds, RkFlashImage.Rk2SecurityKeys, Log);
            });
            var l41 = results.FirstOrDefault(r => r.Level == 0x41);
            Log(l41 is { Accepted: true }
                ? "security check: level 41 takes the stock key -- Read ECM will work"
                : "security check: level 41 does not take the stock key -- Read ECM is locked out on this ECM");
            int others = results.Count(r => r.Level != 0x41 && r.Accepted);
            Log(string.Format("security check: {0} of the 3 other levels take their stock keys", others));
        }
        catch (Exception ex)
        {
            Log("security check failed: " + ex.Message);
        }
        finally
        {
            SecurityButton.IsEnabled = _ecu != null && !_recovery;
        }
    }

    // ---- Logs tab ----------------------------------------------------------

    private sealed record LogFile(string Path, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>Lists the log files, newest first: "18 Nov 15:30  flash  12 KB".</summary>
    private void RefreshLogs()
    {
        string keep = (LogsList.SelectedItem as LogFile)?.Path;
        var items = new List<LogFile>();
        try
        {
            if (Directory.Exists(RkFlashLog.DefaultDirectory))
                foreach (var f in new DirectoryInfo(RkFlashLog.DefaultDirectory).GetFiles("*.log")
                             .OrderByDescending(f => f.LastWriteTime))
                {
                    string kind = f.Name.StartsWith("dump-", StringComparison.Ordinal) ? "read " : "flash";
                    string size = f.Length >= 1 << 20 ? string.Format("{0:F1} MB", f.Length / 1048576.0)
                                                      : string.Format("{0:N0} KB", Math.Max(1, f.Length / 1024));
                    items.Add(new LogFile(f.FullName,
                        string.Format("{0:d MMM HH:mm}  {1}  {2}", f.LastWriteTime, kind, size)));
                }
        }
        catch (Exception ex)
        {
            LogView.Text = "the log folder could not be read: " + ex.Message;
        }
        LogsList.ItemsSource = items;
        LogsList.SelectedItem = items.FirstOrDefault(i => i.Path == keep);
    }

    /// <summary>Shows the selected log: the lines the window showed, plus the CAN traffic when asked.</summary>
    private void ShowSelectedLog()
    {
        LogOpenButton.IsEnabled = LogsList.SelectedItem is LogFile;
        if (LogsList.SelectedItem is not LogFile log)
        {
            LogView.Text = "";
            return;
        }
        try
        {
            bool wire = LogWireBox.IsChecked == true;
            const int MaxLines = 20000;
            var text = new System.Text.StringBuilder();
            int shown = 0, hidden = 0;
            foreach (string line in File.ReadLines(log.Path))
            {
                // wire lines are set in by four spaces after the time stamp
                bool isWire = line.Length > 18 && line.AsSpan(14, 4).SequenceEqual("    ");
                if (isWire && !wire)
                {
                    hidden++;
                    continue;
                }
                if (shown++ < MaxLines)
                    text.AppendLine(line);
            }
            if (shown > MaxLines)
                text.AppendLine(string.Format("… {0:N0} more lines: use Open to see the whole file", shown - MaxLines));
            if (hidden > 0)
                text.AppendLine(string.Format("({0:N0} lines of CAN traffic hidden)", hidden));
            LogView.Text = text.ToString();
        }
        catch (Exception ex)
        {
            LogView.Text = "this log could not be read: " + ex.Message;
        }
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogsList is not null && ReferenceEquals(e.Source, Tabs) && Tabs.SelectedIndex == 4)
            RefreshLogs();
    }

    private void OnLogsRefresh(object sender, RoutedEventArgs e) => RefreshLogs();

    private void OnLogSelected(object sender, SelectionChangedEventArgs e) => ShowSelectedLog();

    private void OnLogWireChanged(object sender, RoutedEventArgs e)
    {
        if (LogsList is not null)
            ShowSelectedLog();
    }

    private void OnLogOpen(object sender, RoutedEventArgs e)
    {
        if (LogsList.SelectedItem is LogFile log)
            OpenInSystem(log.Path);
    }

    private void OnLogsFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(RkFlashLog.DefaultDirectory);
        OpenInSystem(RkFlashLog.DefaultDirectory);
    }

    private void OpenInSystem(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log("could not open " + Path.GetFileName(path) + ": " + ex.Message);
        }
    }

    private const string LogLinePrefix = "log: ";

    /// <summary>A log file's name as a link: click opens it in the system's default app.</summary>
    private Control LogLink(string fileName)
    {
        var link = new TextBlock
        {
            Text = fileName,
            FontFamily = LogBox.FontFamily,
            TextDecorations = TextDecorations.Underline,
            Foreground = new SolidColorBrush(Color.Parse("#FF9CC4")),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        ToolTip.SetTip(link, "Open " + fileName);
        link.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            string path = Path.Combine(RkFlashLog.DefaultDirectory, fileName);
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log("could not open " + fileName + ": " + ex.Message);
            }
        };
        return link;
    }

    /// <summary>What the status line shows for an identified ECM: its calibration ID, nothing else.</summary>
    private string Calibration() =>
        string.IsNullOrEmpty(_ecuVersion) ? "connected" : _ecuVersion.Trim('\0', ' ', '.');

    private void SetStatus(string text)
    {
        Dispatcher.UIThread.Post(() => StatusText.Text = text);
    }

    private void RefreshPorts()
    {
        var adapters = GsUsbLink.List().Concat(SlcanLink.ListPorts().Select(p => "slcan " + p)).ToList();
        PortBox.ItemsSource = adapters;
        PortBox.SelectedIndex = adapters.Count > 0 ? 0 : -1;
        if (_link is null)
            StatusText.Text = "not connected";
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshPorts();

    /// <summary>The tune workbench is file-side only; it needs no adapter, so it is always reachable.</summary>
    private void OnTune(object sender, RoutedEventArgs e) => new TuneWindow().Show(this);

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        StopLive();
        _knownApp = null;                            // a different ECM may be on the cable now
        _knownVin = null;
        if (_link is not null)
        {
            _link.Dispose();
            _link = null;
            ConnectButton.Content = "Connect";
            IdentifyButton.IsEnabled = false;
            DumpButton.IsEnabled = false;
            FlashButton.IsEnabled = false;
            _ecu = null;
            _ecuVersion = null;
            _fastSeen = false;
            SecurityButton.IsEnabled = false;
            ShowFastOptions();
            ResetFlashArm();
            StatusText.Text = "not connected";
            Log("closed");
            return;
        }

        if (PortBox.SelectedItem is not string adapter)
        {
            StatusText.Text = "not connected · select a CAN adapter first";
            return;
        }

        try
        {
            if (adapter.StartsWith(GsUsbPrefix))
            {
                var parts = adapter[GsUsbPrefix.Length..].Split(':');
                var gs = new GsUsbLink(s => Log(s));
                _link = gs;
                gs.Open(500_000, (Convert.ToUInt16(parts[0], 16), Convert.ToUInt16(parts[1], 16)));
            }
            else
            {
                var sl = new SlcanLink(adapter["slcan ".Length..], s => Log(s));
                _link = sl;
                sl.Open();                               // 500 kbps
            }
            ConnectButton.Content = "Disconnect";
            IdentifyButton.IsEnabled = true;
            StatusText.Text = "connected · " + adapter + " · 500 kbps";
            Log("open " + adapter);
        }
        catch (Exception ex)
        {
            _link?.Dispose();
            _link = null;
            StatusText.Text = "not connected · connect failed";
            Log("connect failed: " + ex.Message);
        }
    }

    private async void OnIdentify(object sender, RoutedEventArgs e)
    {
        if (_link is null)
            return;

        IdentifyButton.IsEnabled = false;
        StatusText.Text = "identifying…";
        try
        {
            var found = await Task.Run(() =>
            {
                var r = RkIdentify.Probe(_link, RkIdentify.EcuCandidates, line => Log(line))
                        // An ECM that answers but refuses the version read still counts:
                        // an erased ECM is exactly that, and recovery flashing needs its
                        // address, not a readable version.
                        .Where(x => x.Error == null || x.Error.StartsWith("ECU refused")).ToList();
                bool recovery = false;
                if (r.Count > 0 && r[0].Error == null)
                {
                    // same task: read the ECM's identifiers right after
                    var items = ReadIdentifiers(r[0].Ecu);
                    _vin = items.FirstOrDefault(i => i.Did == 0xF190)?.Text;
                    RkBackup.RememberSeen(r[0].Ecu, _vin);   // recovery mode has no VIN to ask for
                    try
                    {
                        recovery = RkIdentify.InRecovery(_link, r[0].Ecu, items);
                    }
                    catch (Exception)
                    {
                    }
                }
                _recovery = recovery;
                _fastSeen = r.Count > 0 && r[0].Error == null && !recovery && QueryFast(r[0].Ecu);
                return r;
            });
            if (found.Count == 0)
            {
                Log("no ECM answered on 0x0E, 0x10 or 0x11: check ignition, power and the CAN wiring");
                SetStatus("no ECM found · 500 kbps");
            }
            else if (found[0].Error == null && _recovery)
            {
                // The boot block is answering (with its own version), not a
                // program: only a flash gets the ECM running again.
                _ecu = found[0].Ecu;
                _ecuVersion = found[0].Version;
                Log("ECM is in recovery mode");
                SetStatus("ECM is in recovery mode");
            }
            else if (found[0].Error == null)
            {
                _ecu = found[0].Ecu;
                _ecuVersion = found[0].Version;
                SetStatus(Calibration());
            }
            else
            {
                _ecu = found[0].Ecu;
                _ecuVersion = null;
                _recovery = true;
                Log("ECM is in recovery mode");
                SetStatus("ECM is in recovery mode");
            }
        }
        catch (Exception ex)
        {
            Log("identify failed: " + ex.Message);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                IdentifyButton.IsEnabled = true;
                // nothing to read in recovery mode: the boot block has no read service
                // Read, flash and the security check are the TL 3.7's procedures. In
                // recovery the boot block reports its own version, which is the TL's.
                RkFamily fam = RkFamily.Of(_ecuVersion);
                bool full = _recovery || fam?.Full != false;
                DumpButton.IsEnabled = _ecu != null && !_recovery && (full || fam?.Reads == true);
                FlashButton.IsEnabled = _ecu != null && (full || fam.StockFlash);
                FlashButton.Content = _recovery ? "Recover…" : "Flash ECM…";
                SecurityButton.IsEnabled = _ecu != null && !_recovery && full;
            });
            ShowFastOptions();
        }
    }

    /// <summary>A stock-only family's file was confirmed although it does not list the ECM's version.</summary>
    private bool _stockOnlyRecovery;

    /// <summary>The last Identify found the boot block answering instead of a program.</summary>
    private volatile bool _recovery;

    /// <summary>The identified ECM answered the fast patch's own request.</summary>
    private volatile bool _fastSeen;

    /// <summary>
    /// Asks the ECM the fast patch's read-only map query (23 4D): only an
    /// image with the current patch answers 63 4D. It needs no unlock and
    /// changes nothing; a stock ECM refuses it.
    /// </summary>
    private bool QueryFast(byte ecu)
    {
        try
        {
            var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
            uds.Send(new byte[] { 0x23, 0x4D, 0, 0, 0, 0, 0 });
            long deadline = Environment.TickCount64 + 700;
            while (true)
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0)
                    return false;
                byte[] r = uds.Receive((int)left);
                if (r is null)
                    return false;
                if (r.Length >= 3 && r[0] == 0x7F && r[2] == 0x78)
                    continue;
                return r.Length == 5 && r[0] == 0x63 && r[1] == 0x4D;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void ShowFastOptions()
    {
        Dispatcher.UIThread.Post(() =>
        {
            bool show = _fastSeen && _link is not null && !_recovery;
            FastBox.IsVisible = show;
            RateBox.IsVisible = show;
        });
    }

    /// <summary>The identified ECM's VIN, when it gave one (it ties a backup to its ECM).</summary>
    private volatile string _vin;

    /// <summary>A read to run without asking what or where: the backup a flash needs first.</summary>
    private (ReadRangeWindow.Range Range, string Path)? _presetRead;

    /// <summary>Service 22 only: the ECM's identification values. Enabled once Identify has found an ECM.</summary>
    /// <summary>
    /// Reads the ECM's identification values (service 22) and logs them. Called
    /// on the identify background task right after an ECM answers; safe to call
    /// off the UI thread (Log marshals itself).
    /// </summary>
    private List<RkDataRead.Item> ReadIdentifiers(byte ecu)
    {
        try
        {
            return RkDataRead.ReadAll(_link, ecu, line => Log(line));
        }
        catch (Exception ex)
        {
            Log("read failed: " + ex.Message);
            return new List<RkDataRead.Item>();
        }
    }

    /// <summary>
    /// Read ECM: asks which part of the flash, then where to save it, and
    /// reads it -- packed when the ECM's image has the fast-read patch,
    /// four bytes per request otherwise.
    /// </summary>
    private async void OnDump(object sender, RoutedEventArgs e)
    {
        StopLive();
        if (_dumpCts is not null)                    // a dump is running: this click stops it
        {
            _dumpCts.Cancel();
            return;
        }
        if (_link is null || _ecu is not byte ecu)
            return;

        var preset = _presetRead;
        _presetRead = null;
        // The Civic 1.8 reads with its own level-41 key and its 1 MB map; everything else is the TL's procedure.
        RkFamily readFamily = RkFamily.Of(_ecuVersion);
        bool civic = !_recovery && readFamily is { Full: false, Reads: true };
        RkSecurity.Level41 readKeys = civic ? readFamily.ReadKeys : RkSecurity.Rk2Level41;
        uint readEnd = civic ? readFamily.ReadEnd : RkRead.FlashEnd;
        ReadRangeWindow.Range range;
        string path;
        if (preset is not null)
        {
            (range, path) = preset.Value;            // the backup read: whole ECM, into the backup folder
        }
        else
        {
            // Asked at the click: which part of the flash to read.
            range = await new ReadRangeWindow(civic).ShowDialog<ReadRangeWindow.Range>(this);
            if (range is null)
                return;
            if (_dumpCts is not null || _link is null)   // things changed while the question was up
                return;
            string suggested = string.Format("{0}-{1}-{2:yyyyMMdd-HHmmss}.bin",
                civic ? "civic-rna" : "rk2", range.Label, DateTime.Now);
            IStorageFile file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the read",
                SuggestedFileName = suggested,
            });
            if (file is null)
                return;
            path = file.TryGetLocalPath();
            if (path is null)
            {
                Log("no local path for the chosen file");
                return;
            }
        }
        uint start = range.Start, end = range.End;
        string label = range.Label;
        bool backupRead = preset is not null;

        // The two options are only on screen for an ECM known to have the
        // fast patch. Hidden, the fast paths are still tried (their own
        // probes decide), and 1 Mbit/s is never used.
        bool wantFast = !civic && (!FastBox.IsVisible || FastBox.IsChecked == true);
        bool wantHigh = RateBox.IsVisible && RateBox.IsChecked == true;
        _dumpCts = new CancellationTokenSource();
        DumpProgressRow.IsVisible = true;
        DumpProgress.Value = 0;
        DumpProgressText.Text = "0% · starting…";
        DumpButton.Content = "Stop";
        IdentifyButton.IsEnabled = false;
        FlashButton.IsEnabled = false;
        var sw = Stopwatch.StartNew();
        long reported = 0;
        // A dump leaves a file behind too: the window's lines, every request
        // and reply, and -- when a reply breaks -- the frames around it plus
        // whatever the adapter reported, so a lost frame can be traced.
        RkFlashLog dumpLog = null;
        try
        {
            dumpLog = new RkFlashLog(kind: "dump");
            this.Log("log: " + Path.GetFileName(dumpLog.FilePath));
        }
        catch (Exception ex)
        {
            this.Log("no log file for this dump (" + ex.Message + ")");
        }
        void Said(string line)
        {
            this.Log(line);
            dumpLog?.Line(line);
        }
        var health = _link as ILinkHealth;
        long errors0 = health?.BusErrors ?? 0, overflows0 = health?.AdapterOverflows ?? 0;
        if (health is not null && dumpLog is not null)
            health.HealthTrace = dumpLog.Wire;
        try
        {
            RkRead.DumpResult result = await Task.Run(() =>
            {
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                if (dumpLog is not null)
                    uds.Trace = dumpLog.Wire;
                // Re-unlock inside this dump so the read runs in the same unlocked session.
                // A 10 03 session change RESETS security access, so the dump must own the
                // whole 10 03 -> 27 41 -> 27 42 -> 23 sequence, not re-enter the session
                // after an earlier unlock (that was the NRC 33 "access denied" bug).
                // Always unlock at the start of a dump: the grant may have lapsed
                // since the UI's Unlock click (session timeout between clicks), and
                // a repeat unlock is cheap and harmless (zero-seed = already granted).
                RkSecurity.EnterSession(uds);
                RkSecurity.Unlock41(uds, readKeys);
                // An image with the fast-read annex answers packed reads: one
                // reply carries about 2 KB of stream instead of 4 bytes. A stock
                // image refuses the probe and gets the ordinary walk.
                bool fast = wantFast && RkFastRead.IsSupported(uds);
                if (fast && !_fastSeen)
                {
                    _fastSeen = true;                   // an older patch: found by its packed read
                    ShowFastOptions();
                }
                Said(fast ? "fast read: this ECM answers packed reads"
                         : wantFast ? "fast read: not in this ECM's image -- reading 4 bytes per request"
                                    : "reading 4 bytes per request");
                Action<long, long> report = (done, total) =>
                {
                    if (done - reported < 4096 && done != total)
                        return;
                    reported = done;
                    double fraction = (double)done / total;
                    double bytesPerSec = sw.Elapsed.TotalSeconds > 0
                        ? done / sw.Elapsed.TotalSeconds : 0;
                    Dispatcher.UIThread.Post(() =>
                    {
                        DumpProgress.Value = fraction;
                        DumpProgressText.Text = string.Format("{0:0}%  {1:N0}/{2:N0} B  {3:N0} B/s",
                            fraction * 100, done, total, bytesPerSec);
                    });
                };
                if (!fast)
                    return RkRead.DumpRom(uds, start, end, fs, trace: Said, progress: report, cancel: _dumpCts.Token,
                        flashEnd: readEnd);
                // Bench only: the app retimes its CAN controller for the dump
                // and is put back afterwards, whatever happens in between.
                bool high = wantHigh && RkFastRate.SwitchApp(uds, _link, RkFastRate.High, Said);
                try
                {
                    return RkFastRead.DumpRom(uds, start, end, fs, report, _dumpCts.Token, Said);
                }
                finally
                {
                    if (high)
                    {
                        try
                        {
                            if (!RkFastRate.SwitchApp(uds, _link, RkFastRate.Normal, Said))
                                Said("the ECM did not go back to 500 kbit/s -- cycle ECM power");
                        }
                        catch (Exception ex)
                        {
                            Said(ex.Message);
                            RkFastRate.AdapterToNormal(_link);
                        }
                    }
                }
            });
            sw.Stop();
            if (!civic && start <= RkRomChecksum.Base && end == RkRead.FlashEnd)
            {
                // A dump that covers the whole app is what a later fast write
                // compares against.
                byte[] all = File.ReadAllBytes(path);
                _knownApp = all[(int)(RkRomChecksum.Base - start)..];
                _knownVin = _vin;
                // The first read of an ECM that covers its program is kept
                // as its backup; a flash is not started without one.
                try
                {
                    if (RkBackup.For(ecu, _vin) is null)
                    {
                        RkBackup.Entry saved = RkBackup.Save(all, start, ecu, _vin, _ecuVersion);
                        Said("backup saved: " + saved.Path);
                    }
                }
                catch (Exception ex)
                {
                    Said("WARNING: the backup could not be saved (" + ex.Message + ")");
                }
            }

            Said(string.Format("dumped {0:N0} bytes in {1:F1} s ({2:F0} B/s) → {3}",
                result.Bytes, sw.Elapsed.TotalSeconds, result.Bytes / sw.Elapsed.TotalSeconds, path));
            Said("sha256 " + result.Sha256);
            SetStatus(Calibration());
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Said(string.Format("dump stopped after {0:N0} bytes — partial file at {1}", reported, path));
            SetStatus(Calibration());
        }
        catch (Exception ex)
        {
            Said("dump failed: " + ex.Message);
            SetStatus(Calibration());
        }
        finally
        {
            if (health is not null)
            {
                health.HealthTrace = null;
                long errors = health.BusErrors - errors0, overflows = health.AdapterOverflows - overflows0;
                if (errors != 0 || overflows != 0)
                    Said(string.Format("adapter reported {0} bus error frame(s) and {1} receive overflow(s) during the dump",
                        errors, overflows));
                else
                    dumpLog?.Line("adapter reported no bus errors and no receive overflows");
            }
            dumpLog?.Dispose();
            if (backupRead)
            {
                // the working file of a backup read: kept only as the backup itself
                try { File.Delete(path); } catch (Exception) { }
            }
            _dumpCts.Dispose();
            _dumpCts = null;
            Dispatcher.UIThread.Post(() =>
            {
                DumpButton.Content = "Read ECM…";
                DumpProgressRow.IsVisible = false;
                DumpButton.IsEnabled = true;
                IdentifyButton.IsEnabled = true;
                FlashButton.IsEnabled = _ecu != null;
            });
        }
    }

    /// <summary>
    /// The flash: pick a Honda rewrite file, check it, then confirm. The
    /// first click only arms (file decoded, problems listed, target named);
    /// the second click runs the sequence that erases and rewrites the ECM.
    /// A stopped or failed flash leaves the ECM erased; its boot block still
    /// answers the version read, so the same file simply runs again.
    /// </summary>
    private async void OnFlash(object sender, RoutedEventArgs e)
    {
        StopLive();
        if (_flashCts is not null)                   // a flash is running: this click stops it
        {
            _flashCts.Cancel();
            return;
        }
        if (_link is null || _ecu is not byte ecu)
            return;

        if (_flashImage is null)                     // first click: pick and arm
        {
            // In recovery mode the installed stock programs for this ECM are
            // offered first; "Other file" falls through to the file picker.
            string stockPath = null;
            // A family KeiFlash can only flash with Honda's own files (the Civic 1.8) cannot
            // be read, so there is no backup to make or offer: the stock file is the way back.
            RkFamily family = _recovery ? null : RkFamily.Of(_ecuVersion);
            bool stockOnly = family is not null && !family.Full && family.StockFlash;
            _stockOnlyRecovery = false;
            if (!_recovery && !stockOnly && RkBackup.For(ecu, _vin) is null)
            {
                // No flash without a backup of what the ECM holds now.
                int answer = await ChoiceWindow.Ask(this, "Backup required",
                    "This ECM has not been backed up yet",
                    "Before anything is written, KeiFlash reads the whole ECM and keeps the copy in its "
                    + "backup folder, so it can be put back. The read takes about ten minutes. "
                    + "Flash ECM is available once it has finished.",
                    "Cancel", "Back up now");
                if (answer != 1 || _dumpCts is not null || _link is null)
                    return;
                Directory.CreateDirectory(RkBackup.DefaultDirectory);
                _presetRead = (new ReadRangeWindow.Range(0, RkRead.FlashEnd, "backup"),
                    Path.Combine(RkBackup.DefaultDirectory, "reading.tmp"));
                OnDump(this, null);
                return;
            }
            if (!_recovery && !stockOnly)
            {
                // What to write: a backup of this ECM, a stock program, or a file of the user's own.
                var backups = RkBackup.AllFor(ecu, _vin);
                var stockForThis = RkStockLibrary.For(ecu)
                    .Where(e => _ecuVersion is null || e.AppliesTo.Contains(_ecuVersion.Trim('\0', ' ', '.')))
                    .ToList();
                int source = await ChoiceWindow.Ask(this, "Flash ECM",
                    "What do you want to write to the ECM?",
                    string.Format("A backup puts back what this ECM held when it was read ({0} saved). "
                        + "A stock program is an original file for this ECM ({1} installed). "
                        + "Your own file is any rewrite file or bin you pick.",
                        backups.Count, stockForThis.Count),
                    "Cancel", "Stock program…", "Backup…", "My own file…");
                if (source < 1)
                    return;
                if (source == 2)
                {
                    stockPath = await new StockPickerWindow("Flash a backup",
                        "Backups of this ECM, newest first.",
                        backups.Select(b => (string.Format("{0}{1}", b.When,
                            string.IsNullOrEmpty(b.Version) ? "" : "  ·  " + b.Version), b.Path)).ToList())
                        .ShowDialog<string>(this);
                    if (stockPath is null)
                        return;
                    if (stockPath == StockPickerWindow.OtherFile)
                        stockPath = null;
                }
                else if (source == 1)
                {
                    stockPath = await new StockPickerWindow("Flash a stock program",
                        stockForThis.Count > 0
                            ? "Stock programs that apply to this ECM's version, newest first."
                            : "No installed stock program applies to this ECM's version.",
                        stockForThis.Select(e => (e.Installs, RkStockLibrary.PathOf(e))).ToList())
                        .ShowDialog<string>(this);
                    if (stockPath is null)
                        return;
                    if (stockPath == StockPickerWindow.OtherFile)
                        stockPath = null;
                }
                if (_flashCts is not null || _link is null)   // things changed while the questions were up
                    return;
            }
            var (backup, backupIsOwn) = _recovery ? RkBackup.ForRecovery(ecu) : (null, false);
            if (backup is not null)
            {
                // Recovery mode cannot read the VIN. The backup of the ECM last
                // seen at this address is offered; failing that the newest one,
                // with a note to check whose it is.
                int answer = await ChoiceWindow.Ask(this, "Restore backup",
                    "Put your backup back on the ECM?",
                    string.Format("Backup from {0}\n{1}{2}\n\n{3}",
                        backup.When,
                        string.IsNullOrEmpty(backup.Version) ? "" : backup.Version,
                        string.IsNullOrEmpty(backup.Vin) ? "" : "  ·  VIN " + backup.Vin,
                        backupIsOwn
                            ? "This is the backup of the ECM KeiFlash last talked to at this address."
                            : "An ECM in recovery mode does not say which one it is, and this is simply the "
                              + "newest backup. Check that the VIN is this car's before restoring."),
                    "Cancel", "Other options…", "Restore backup");
                if (answer < 1)
                    return;
                if (answer == 2)
                    stockPath = backup.Path;
            }
            if (_recovery && stockPath is null)
            {
                var stock = RkStockLibrary.For(ecu);
                if (stock.Count > 0)
                {
                    stockPath = await new StockPickerWindow(stock, ecu).ShowDialog<string>(this);
                    if (stockPath is null)
                        return;
                    if (stockPath == StockPickerWindow.OtherFile)
                        stockPath = null;
                }
            }
            var files = stockPath is not null ? null : await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Pick a rewrite file or a bin",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Rewrite file or bin") { Patterns = new[] { "*.rwd", "*.gz", "*.bin" } },
                    new FilePickerFileType("All files") { Patterns = new[] { "*" } },
                },
            });
            if (files is not null && files.Count == 0)
                return;
            string path = stockPath ?? files[0].TryGetLocalPath();
            if (path is null)
            {
                Log("no local path for the chosen file");
                return;
            }

            RkFlashImage image;
            try
            {
                // A .bin is the plain image itself (app slice or full dump):
                // no rewrite-file header, checksum words corrected on load.
                image = path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                    ? RkFlashImage.FromBin(path)
                    : new RkFlashImage(path);
            }
            catch (Exception ex)
            {
                Log("image refused: " + ex.Message);
                return;
            }
            var problems = image.Problems();
            if (problems.Count > 0)
            {
                Log("image refused:\n  - " + string.Join("\n  - ", problems));
                return;
            }

            // A file that does not list this ECM's version is turned away
            // here, at the pick. (The flash itself reads the version again
            // and refuses the same way before it touches anything.)
            // In recovery mode the ECM reports its boot block's version, which
            // no file lists: there the file only has to be for this ECM address.
            if (_recovery && image.Ecu != ecu)
            {
                Log(string.Format("file refused: {0} is for the ECM at 0x{1:X2}, this one is at 0x{2:X2}",
                    Path.GetFileName(path), image.Ecu, ecu));
                return;
            }
            if (stockOnly)
            {
                // This family's layout only: Honda's own files, or a Civic image whose bytes sum to zero.
                if (!image.IsRnaLayout || image.Ecu != ecu)
                {
                    Log(string.Format("file refused: not a {0} image (a Honda rewrite file for it, or its 0xF8000-byte bin)",
                        family.Name));
                    return;
                }
                if (image.FromBareBin || image.Modified)
                {
                    // Not Honda's file as shipped: say so, since this ECM cannot be read back first.
                    int go = await ChoiceWindow.Ask(this, "Modified program",
                        "Flash a modified program?",
                        string.Format("{0} is not one of Honda's own files: it installs a changed {1}.\n\n"
                            + "No backup is made first: use Read ECM beforehand if you want this ECM's own copy. "
                            + "Honda's stock rewrite file is the way back if the result is not what you want.",
                            Path.GetFileName(path), image.Versions[image.Versions.Count - 1]),
                        "Cancel", "Flash it");
                    if (go != 1)
                        return;
                }
                if (image.KeysFor(_ecuVersion) is null)
                {
                    // The version is not one this file updates. After a flash that stopped part-way the ECM
                    // answers with its boot block's version, which no file lists: then the file is still right.
                    int go = await ChoiceWindow.Ask(this, "Version not listed",
                        "This file does not list the ECM's current version",
                        string.Format("The ECM reports {0}; {1} updates {2}.\n\nThat is expected only if an "
                            + "earlier flash of this ECM stopped part-way. Otherwise pick a file that lists {0}.",
                            _ecuVersion.Trim('\0', ' ', '.'), Path.GetFileName(path),
                            string.Join(", ", image.Versions.Take(image.Versions.Count - 1))),
                        "Cancel", "Flash anyway");
                    if (go != 1)
                        return;
                    _stockOnlyRecovery = true;
                }
            }
            else if (!_recovery && _ecuVersion != null && image.KeysFor(_ecuVersion) is null)
            {
                Log(string.Format("file refused: {0} is not for this ECM ({1})",
                    Path.GetFileName(path), _ecuVersion.Trim('\0', ' ', '.')));
                return;
            }

            _flashImage = image;
            _flashPath = path;
            Log("file: " + Path.GetFileName(path) + (image.Modified ? " · MODIFIED image" : ""));
            if (image.FromBareBin)
                Log("bin: installs " + image.Versions[0] + ", for any " + image.Versions[0][..10] + "xxxx ECM");
            if (image.ChecksumNote is not null)
                Log(image.ChecksumNote);
            if (!_fastPatchLooked)
            {
                _fastPatchLooked = true;
                try
                {
                    foreach (string patchPath in RkFastPatch.FindAll())
                        _fastPatches.Add(RkFastPatch.Load(patchPath));
                }
                catch (Exception ex)
                {
                    Log("fast patch file ignored: " + ex.Message);
                }
            }
            // one patch file per program version: the one for this image, if any
            string noPatch = null;
            _fastPatch = stockOnly ? null : RkFastPatch.For(_fastPatches, image.Plain, out noPatch);
            PatchBox.IsChecked = false;
            PatchBox.IsVisible = _fastPatch is not null && !_fastPatch.IsInstalled(image.Plain);
            // The monitors switched off on the Codes tab, less those this image already has off.
            List<ushort> already = stockOnly ? new List<ushort>() : RkDtcOff.OffIn(image.Plain);
            _dtcWanted = stockOnly ? new List<ushort>() : MonitorsWantedOff().Where(c => !already.Contains(c)).ToList();
            bool canOff = _dtcWanted.Count > 0 && RkDtcOff.IsSupported(image.Plain, _dtcWanted);
            DtcBox.Content = "Switch off " + string.Join(", ", _dtcWanted.Select(RkDtcOff.Name)) + " (chosen on the Codes tab)";
            DtcBox.IsChecked = canOff;
            DtcBox.IsVisible = canOff;
            if (already.Count > 0)
                Log("this image has these monitors off: " + string.Join(", ", already.Select(RkDtcOff.Name)));
            if (_dtcWanted.Count > 0 && !canOff)
                Log("the monitors chosen on the Codes tab were not found in this program; they stay on");
            if (_fastPatch is not null && _fastPatch.IsInstalled(image.Plain))
                Log("this image carries the fast read/write patch");
            else if (_fastPatch is null && noPatch is not null)
                Log("fast read/write is not available for this program version");
            FlashButton.Content = "Confirm flash";
            FlashFileText.Text = Path.GetFileName(path);
            FlashHintText.Text = "Erases and rewrites the ECM. Click Confirm flash to start.";
            return;
        }

        // Second click: confirmed.
        bool recovery = _recovery || _stockOnlyRecovery;   // the boot block's version is in no file's list
        bool stockOnlyFlash = !_recovery && RkFamily.Of(_ecuVersion) is { Full: false, StockFlash: true };
        RkFlashImage armed = _flashImage;
        string armedPath = _flashPath;
        _flashImage = null;                          // the arm is spent; re-pick for the next flash
        _flashPath = null;
        // The two options are only on screen for an ECM known to have the
        // fast patch. Hidden, the fast paths are still tried (their own
        // probes decide), and 1 Mbit/s is never used.
        bool wantFast = !stockOnlyFlash && (!FastBox.IsVisible || FastBox.IsChecked == true);
        bool wantHigh = RateBox.IsVisible && RateBox.IsChecked == true;
        bool addPatch = PatchBox.IsVisible && PatchBox.IsChecked == true;
        PatchBox.IsVisible = false;
        bool dtcOff = DtcBox.IsVisible && DtcBox.IsChecked == true;
        DtcBox.IsVisible = false;
        // What this session knows the ECM to hold is only good for the ECM it
        // was learned from. A fast write sends only the blocks that differ
        // from it, so a stale image here writes an incomplete program.
        byte[] known = KnownImage.For(_knownApp, _knownVin, _vin);
        _knownApp = null;                            // unknown again until this write is verified
        if (dtcOff)
        {
            try
            {
                armed.ReplacePlain(RkDtcOff.Apply(armed.Plain, _dtcWanted));
                Log("monitors switched off in the image: " + string.Join(", ", _dtcWanted.Select(RkDtcOff.Name)) + " (checksums rebalanced)");
            }
            catch (Exception ex)
            {
                Log("flash not started: " + ex.Message);
                ResetFlashArm();
                return;
            }
        }
        if (addPatch)
        {
            try
            {
                armed.ReplacePlain(_fastPatch.Apply(armed.Plain));
                Log("fast read/write patch added to the image (checksums rebalanced)");
            }
            catch (Exception ex)
            {
                Log("flash not started: " + ex.Message);
                ResetFlashArm();
                return;
            }
        }

        _flashCts = new CancellationTokenSource();
        DumpProgressRow.IsVisible = true;
        DumpProgress.Value = 0;
        DumpProgressText.Text = "0% · erasing…";
        FlashButton.Content = "Stop";
        FlashFileText.Text = "";
        FlashHintText.Text = "";
        IdentifyButton.IsEnabled = false;
        DumpButton.IsEnabled = false;
        var sw = Stopwatch.StartNew();
        long reported = 0;

        // Every write leaves a file behind: what the window shows plus the
        // wire, flushed line by line. A log that cannot be opened is said
        // out loud but does not block the write -- a recovery flash matters
        // more than its record.
        RkFlashLog flashLog = null;
        try
        {
            flashLog = new RkFlashLog();
            Log("log: " + Path.GetFileName(flashLog.FilePath));
        }
        catch (Exception ex)
        {
            Log("WARNING: no log file for this write (" + ex.Message + ") -- the window is the only record");
        }
        void Both(string line)
        {
            Log(line);
            flashLog?.Line(line);
        }
        flashLog?.Line(string.Format("file {0} -> ECM 0x{1:X2}{2}", armedPath, ecu,
            armed.Modified ? " · MODIFIED image" : ""));
        flashLog?.Line(string.Format("applies to [{0}] -> installs {1} · 0x{2:X}+0x{3:X}",
            string.Join(", ", armed.Versions), armed.Versions[armed.Versions.Count - 1],
            armed.Start, armed.Size));
        try
        {
            long sent = await Task.Run(() =>
            {
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                if (flashLog is not null)
                    uds.Trace = flashLog.Wire;
                if (wantFast && !recovery)
                {
                    // The fast path needs the running app (it holds the trigger)
                    // and its 27 41 grant. Anything short of that -- an ECM in
                    // its boot block, an image without the annex -- is the
                    // ordinary flash below, with nothing changed on the way.
                    bool entered = false;
                    string version = null;
                    try
                    {
                        version = RkIdentify.ReadVersion(uds, 2000);
                        if (version != null && armed.KeysFor(version) is null)
                            throw new KeiFlashException(string.Format(
                                "ECM version '{0}' is not in the file's list [{1}] -- this file does not apply to it",
                                version, string.Join(", ", armed.Versions)));
                        if (version != null)
                        {
                            RkSecurity.EnterSession(uds);
                            RkSecurity.Unlock41(uds);
                            entered = RkFastWrite.Enter(uds, Both, cancel: _flashCts.Token);
                            if (entered && !_fastSeen)
                            {
                                _fastSeen = true;
                                ShowFastOptions();
                            }
                            if (!entered)
                                Both("fast write: not in this ECM's image -- using the ordinary flash");
                        }
                    }
                    catch (KeiFlashException ex) when (ex.Message.Contains("does not apply")
                        || ex.Message.Contains("engine") || ex.Message.Contains("never announced"))
                    {
                        throw;
                    }
                    catch (KeiFlashException ex)
                    {
                        Both("fast write not available (" + ex.Message + ") -- using the ordinary flash");
                    }
                    if (entered && known is not null && !KnownImage.Matches(known, version))
                    {
                        Both("the ECM reports " + version + ", not the program this session last saw on it -- writing every block");
                        known = null;
                    }
                    if (entered)
                    {
                        RkFastWrite.Result r = RkFastWrite.Flash(uds, armed, known, Both, (done, total) =>
                        {
                            double fraction = (double)done / total;
                            Dispatcher.UIThread.Post(() =>
                            {
                                DumpProgress.Value = fraction;
                                DumpProgressText.Text = string.Format("{0:0}%  {1:N0}/{2:N0} pages", fraction * 100, done, total);
                            });
                        }, cancel: _flashCts.Token, highSpeedLink: wantHigh ? _link : null);
                        reported = armed.Size;
                        return (long)r.Pages * RkFastWrite.Page;
                    }
                }
                return RkFlash.Flash(uds, armed, recovery, Both, (done, total) =>
                {
                    if (done - reported < 65536 && done != total)
                        return;
                    reported = done;
                    double fraction = (double)done / total;
                    double bytesPerSec = sw.Elapsed.TotalSeconds > 0
                        ? done / sw.Elapsed.TotalSeconds : 0;
                    Dispatcher.UIThread.Post(() =>
                    {
                        DumpProgress.Value = fraction;
                        DumpProgressText.Text = string.Format("{0:0}%  {1:N0}/{2:N0} B  {3:N0} B/s",
                            fraction * 100, done, total, bytesPerSec);
                    });
                }, cancel: _flashCts.Token);
            });
            Both(string.Format("wrote {0:N0} bytes in {1:F1} s ({2:F0} B/s)",
                sent, sw.Elapsed.TotalSeconds, sent / sw.Elapsed.TotalSeconds));
            // Honda's tool ends the same way: ignition off, on again within
            // 60 s, then the version is asked once a second until it answers.
            _knownApp = armed.Plain;
            _knownVin = _vin;
            // The kernel is asked to restart; if it does not take the
            // request, the ignition has to be cycled as after Honda's tool.
            bool restarting = await Task.Run(() =>
            {
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                if (flashLog is not null)
                    uds.Trace = flashLog.Wire;
                bool ok = RkFlash.RequestRestart(uds, Both);
                // A 1 Mbit/s session ends with the restart; the ECM comes
                // back at its own rate, so the adapter goes back too.
                RkFastRate.AdapterToNormal(_link);
                return ok;
            });
            if (restarting)
            {
                Both("written and verified.");
                Dispatcher.UIThread.Post(() => DumpProgressText.Text = "ECM restarting · waiting for the version…");
            }
            else
            {
                Both("written and verified. Now cycle ECM power (off, then on) -- waiting up to "
                    + (RkFlash.ConfirmTries * RkFlash.ConfirmIntervalMs / 1000) + " s for it to report its version");
                Dispatcher.UIThread.Post(() => DumpProgressText.Text = "cycle ECM power · waiting for the version…");
            }
            string confirmed = await Task.Run(() =>
            {
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                if (flashLog is not null)
                    uds.Trace = flashLog.Wire;
                return RkFlash.ConfirmVersion(uds, armed, Both, cancel: _flashCts.Token);
            });
            _recovery = false;                          // a program is running again
            Both("ECM flash complete: " + confirmed);
            _fastSeen = await Task.Run(() => QueryFast(ecu));
            ShowFastOptions();
            _ecuVersion = confirmed;
            SetStatus(Calibration());
        }
        catch (OperationCanceledException) when (reported >= (long)armed.Size)
        {
            Both("stopped while waiting for the version -- the image was written and verified;"
                + "\ncycle ECM power and identify to see it.");
            SetStatus("flashed · version not confirmed");
        }
        catch (OperationCanceledException)
        {
            Both("flash STOPPED -- if the erase had begun the ECM holds no complete image. Leave it"
                + "\npowered and run the same file again.");
            SetStatus("flash stopped -- recover with the same file");
        }
        catch (Exception ex)
        {
            Both("flash failed: " + ex.Message);
            SetStatus("flash failed -- run the same file again");
        }
        finally
        {
            try { RkFastRate.AdapterToNormal(_link); } catch (Exception) { }
            flashLog?.Dispose();
            _flashCts.Dispose();
            _flashCts = null;
            Dispatcher.UIThread.Post(() =>
            {
                FlashButton.Content = _recovery ? "Recover…" : "Flash ECM…";
                DumpProgressRow.IsVisible = false;
                FlashButton.IsEnabled = true;
                IdentifyButton.IsEnabled = true;
                DumpButton.IsEnabled = _ecu != null && !_recovery;
            });
        }
    }

    private void ResetFlashArm()
    {
        _flashImage = null;
        _flashPath = null;
        Dispatcher.UIThread.Post(() =>
        {
            PatchBox.IsVisible = false;
            DtcBox.IsVisible = false;
            FlashButton.Content = _recovery ? "Recover…" : "Flash ECM…";
            FlashFileText.Text = "";
            FlashHintText.Text = "";
        });
    }
}
