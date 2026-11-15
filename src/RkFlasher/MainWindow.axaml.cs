using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace RkFlasher;

public partial class MainWindow : Window
{
    private ICanLink _link;
    private byte? _ecu;                                  // the address that answered the last identify
    private bool _unlocked;                              // 27 42 accepted by that ECM
    private CancellationTokenSource _dumpCts;

    /// <summary>gs_usb adapters first (candleLight firmware, no serial port), then slcan serial ports.</summary>
    private const string GsUsbPrefix = "gs_usb ";

    public MainWindow()
    {
        InitializeComponent();
        RefreshPorts();
    }

    private void Log(string line)
    {
        Dispatcher.UIThread.Post(() =>
        {
            LogBox.Text += line + Environment.NewLine;
            LogBox.CaretIndex = LogBox.Text.Length;
        });
    }

    private void SetStatus(string text)
    {
        Dispatcher.UIThread.Post(() => StatusText.Text = text);
    }

    private void RefreshPorts()
    {
        var adapters = GsUsbLink.List().Concat(SlcanLink.ListPorts().Select(p => "slcan " + p)).ToList();
        PortBox.ItemsSource = adapters;
        PortBox.SelectedIndex = adapters.Count > 0 ? 0 : -1;
        StatusText.Text = adapters.Count > 0
            ? adapters.Count + " adapter" + (adapters.Count == 1 ? "" : "s") + " found; CAN 500 kbps on connect"
            : "no CAN adapter found (gs_usb needs libusb: brew install libusb)";
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshPorts();

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_link is not null)
        {
            _link.Dispose();
            _link = null;
            ConnectButton.Content = "Connect";
            IdentifyButton.IsEnabled = false;
            ReadButton.IsEnabled = false;
            UnlockButton.IsEnabled = false;
            DumpButton.IsEnabled = false;
            _ecu = null;
            _unlocked = false;
            StatusText.Text = "not connected";
            Log("closed");
            return;
        }

        if (PortBox.SelectedItem is not string adapter)
        {
            StatusText.Text = "pick an adapter first";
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
            StatusText.Text = adapter + " · 500 kbps · connected";
            Log("open " + adapter);
        }
        catch (Exception ex)
        {
            _link?.Dispose();
            _link = null;
            StatusText.Text = "connect failed";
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
            var results = await Task.Run(() =>
                RkIdentify.Probe(_link, RkIdentify.EcuCandidates, line => Log(line)));
            var found = results.Where(r => r.Error == null).ToList();
            if (found.Count == 0)
            {
                Log("no ECM answered on 0x0E, 0x10 or 0x11: check ignition, power and the CAN wiring");
                SetStatus("no ECM found · 500 kbps");
            }
            else
            {
                _ecu = found[0].Ecu;
                SetStatus(string.Join(", ", found.Select(r => string.Format("{0} at 0x{1:X2}", r.Version, r.Ecu)))
                          + " · 500 kbps");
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
                ReadButton.IsEnabled = _ecu != null;
                UnlockButton.IsEnabled = _ecu != null;
            });
        }
    }

    /// <summary>Service 22 only: the ECM's identification values. Enabled once Identify has found an ECM.</summary>
    private async void OnRead(object sender, RoutedEventArgs e)
    {
        if (_link is null || _ecu is not byte ecu)
            return;

        ReadButton.IsEnabled = false;
        IdentifyButton.IsEnabled = false;
        StatusText.Text = "reading…";
        try
        {
            var items = await Task.Run(() => RkDataRead.ReadAll(_link, ecu, line => Log(line)));
            int got = items.Count(i => i.Value != null);
            var unsupported = items.Where(i => i.Value == null).Select(i => i.Name).ToList();
            if (unsupported.Count > 0)
                Log("not provided by this ECM: " + string.Join(", ", unsupported));
            SetStatus(string.Format("read {0} of {1} identifiers from 0x{2:X2} · 500 kbps", got, items.Count, ecu));
        }
        catch (Exception ex)
        {
            Log("read failed: " + ex.Message);
            SetStatus("read failed");
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                ReadButton.IsEnabled = true;
                IdentifyButton.IsEnabled = true;
            });
        }
    }

    /// <summary>
    /// The whole 41-level handshake against the identified ECM: extended
    /// session, seed, key. The seed, the algorithm it names and the key all
    /// land in the log so a failure on the bench is readable after the fact.
    /// </summary>
    private async void OnUnlock(object sender, RoutedEventArgs e)
    {
        if (_link is null || _ecu is not byte ecu)
            return;

        UnlockButton.IsEnabled = false;
        IdentifyButton.IsEnabled = false;
        ReadButton.IsEnabled = false;
        StatusText.Text = "unlocking…";
        try
        {
            await Task.Run(() =>
            {
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                RkSecurity.EnterSession(uds);
                var (seed, alg) = RkSecurity.RequestSeed41(uds);
                uint key = RkSecurity.Key41(seed);
                Log(string.Format("seed {0:X8} · algorithm {1:X2} · key {2:X8}", seed, alg, key));
                RkSecurity.SendKey42(uds, key, alg);
            });
            _unlocked = true;
            Log("67 42 accepted — read-by-address (23 14) is open");
            SetStatus(string.Format("unlocked at 0x{0:X2} · 500 kbps", ecu));
        }
        catch (Exception ex)
        {
            Log("unlock failed: " + ex.Message);
            SetStatus("unlock failed");
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                UnlockButton.IsEnabled = true;
                IdentifyButton.IsEnabled = true;
                ReadButton.IsEnabled = true;
                DumpButton.IsEnabled = _unlocked;
            });
        }
    }

    /// <summary>The dump: 23 14 across the chosen range, four bytes at a time, to a file.</summary>
    private async void OnDump(object sender, RoutedEventArgs e)
    {
        if (_dumpCts is not null)                    // a dump is running: this click stops it
        {
            _dumpCts.Cancel();
            return;
        }
        if (_link is null || _ecu is not byte ecu || !_unlocked)
            return;

        (uint start, uint end, string label) = RangeBox.SelectedIndex switch
        {
            1 => (0x20000u, RkRead.FlashEnd, "app"),
            2 => (0x0u, RkRead.FlashEnd, "full"),
            _ => (0x0u, 0x20000u, "boot"),
        };

        string suggested = string.Format("rk2-{0}-{1:yyyyMMdd-HHmmss}.bin", label, DateTime.Now);
        IStorageFile file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save ROM dump",
            SuggestedFileName = suggested,
        });
        if (file is null)
            return;
        string path = file.TryGetLocalPath();
        if (path is null)
        {
            Log("no local path for the chosen file");
            return;
        }

        _dumpCts = new CancellationTokenSource();
        DumpButton.Content = "Stop";
        IdentifyButton.IsEnabled = false;
        UnlockButton.IsEnabled = false;
        ReadButton.IsEnabled = false;
        var sw = Stopwatch.StartNew();
        long reported = 0;
        try
        {
            RkRead.DumpResult result = await Task.Run(() =>
            {
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                var uds = new IsoTp(_link, RkIdentify.TxId(ecu), RkIdentify.RxId(ecu));
                RkSecurity.EnterSession(uds);        // the session may have expired; a fresh 10 03 is harmless
                return RkRead.DumpRom(uds, start, end, fs, (done, total) =>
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
                        DumpProgressText.Text = string.Format("{0:P0} · {1:F0} B/s", fraction, bytesPerSec);
                    });
                }, _dumpCts.Token);
            });
            sw.Stop();
            Log(string.Format("dumped {0:N0} bytes in {1:F1} s ({2:F0} B/s) → {3}",
                result.Bytes, sw.Elapsed.TotalSeconds, result.Bytes / sw.Elapsed.TotalSeconds, path));
            Log("sha256 " + result.Sha256);
            SetStatus(string.Format("dumped {0:N0} bytes · {1}", result.Bytes, label));
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Log(string.Format("dump stopped after {0:N0} bytes — partial file at {1}", reported, path));
            SetStatus("dump stopped");
        }
        catch (Exception ex)
        {
            Log("dump failed: " + ex.Message);
            SetStatus("dump failed");
        }
        finally
        {
            _dumpCts.Dispose();
            _dumpCts = null;
            Dispatcher.UIThread.Post(() =>
            {
                DumpButton.Content = "Dump ROM…";
                DumpButton.IsEnabled = true;
                IdentifyButton.IsEnabled = true;
                UnlockButton.IsEnabled = true;
                ReadButton.IsEnabled = true;
            });
        }
    }
}
