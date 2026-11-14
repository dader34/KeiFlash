using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace RkFlasher;

public partial class MainWindow : Window
{
    private SlcanLink _link;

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
        var ports = SlcanLink.ListPorts();
        PortBox.ItemsSource = ports;
        PortBox.SelectedIndex = ports.Count > 0 ? 0 : -1;
        StatusText.Text = ports.Count > 0
            ? ports.Count + " port" + (ports.Count == 1 ? "" : "s") + " found; CAN 500 kbps on connect"
            : "no serial ports found";
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshPorts();

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        if (_link is { IsOpen: true })
        {
            _link.Dispose();
            _link = null;
            ConnectButton.Content = "Connect";
            IdentifyButton.IsEnabled = false;
            StatusText.Text = "not connected";
            Log("closed");
            return;
        }

        if (PortBox.SelectedItem is not string port)
        {
            StatusText.Text = "pick a port first";
            return;
        }

        try
        {
            _link = new SlcanLink(port, s => Log(s));
            _link.Open();                                // 500 kbps
            ConnectButton.Content = "Disconnect";
            IdentifyButton.IsEnabled = true;
            StatusText.Text = port + " · 500 kbps · connected";
            Log("open " + port);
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
        if (_link is not { IsOpen: true })
            return;

        IdentifyButton.IsEnabled = false;
        Log("identify: asking 0x0E, 0x10, 0x11");
        try
        {
            var results = await Task.Run(() =>
                RkIdentify.Probe(_link, RkIdentify.EcuCandidates, line => Log(line)));
            int found = results.Count(r => r.Error == null);
            Log(string.Format("identify done: {0} of {1} answered",
                              found, results.Count));
            SetStatus(string.Format("{0} ECM{1} identified · 500 kbps",
                                   found, found == 1 ? "" : "s"));
        }
        catch (Exception ex)
        {
            Log("identify failed: " + ex.Message);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IdentifyButton.IsEnabled = true);
        }
    }
}
