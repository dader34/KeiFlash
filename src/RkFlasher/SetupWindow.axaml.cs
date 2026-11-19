using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace RkFlasher;

/// <summary>
/// First-run setup. The app carries what it needs (its runtime, the CAN
/// adapter library, the definition files), so this window only reports
/// that those are in place and offers the one thing that is a download:
/// the stock programs.
/// </summary>
public partial class SetupWindow : Window
{
    private CancellationTokenSource _cts;

    public SetupWindow()
    {
        InitializeComponent();
        AdapterText.Text = GsUsbLink.LibraryAvailable()
            ? "✓  CAN adapter support (libusb) is in place"
            : "✗  CAN adapter library (libusb) is missing from the app — gs_usb adapters will not work; reinstall RKFlasher";
        DefsText.Text = RkFastPatch.Find() is not null
            ? "✓  Definition files are in place"
            : "✗  Definition files not found — fast read/write cannot be added to images";
        Closing += (_, _) => _cts?.Cancel();
    }

    private void OnSkip(object sender, RoutedEventArgs e)
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            return;
        }
        Close(false);                                   // asked again at the next launch
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        bool stock = StockBox.IsChecked == true;
        if (!stock)
        {
            RkSetup.MarkDone(false);
            Close(true);
            return;
        }
        InstallButton.IsEnabled = false;
        StockBox.IsEnabled = false;
        SkipButton.Content = "Stop";
        Progress.IsVisible = true;
        _cts = new CancellationTokenSource();
        try
        {
            int n = await Task.Run(() => RkStockLibrary.Install(RkStockLibrary.HttpFetcher(), null,
                (done, total, name) => Dispatcher.UIThread.Post(() =>
                {
                    Progress.Value = (double)done / total;
                    StatusText.Text = name is null ? "" : string.Format("{0} of {1}: {2}", done + 1, total, name);
                }), _cts.Token));
            RkSetup.MarkDone(true);
            StatusText.Text = n + " stock programs installed";
            SkipButton.IsVisible = false;
            InstallButton.Content = "Done";
            InstallButton.IsEnabled = true;
            InstallButton.Click -= OnInstall;
            InstallButton.Click += (_, _) => Close(true);
        }
        catch (OperationCanceledException)
        {
            Reset("stopped — what was downloaded is kept; Install carries on from there");
        }
        catch (Exception ex)
        {
            Reset(ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Reset(string status)
    {
        StatusText.Text = status;
        InstallButton.IsEnabled = true;
        StockBox.IsEnabled = true;
        SkipButton.Content = "Not now";
        Progress.IsVisible = false;
    }
}
