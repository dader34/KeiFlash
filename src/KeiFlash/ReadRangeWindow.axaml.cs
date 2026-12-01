using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace KeiFlash;

/// <summary>
/// Asked when Read ECM is pressed: which part of the flash. Closes with the
/// chosen range (end exclusive) and a short label for the file name, or
/// null for cancel. The TL's 2 MB map by default; the Civic 1.8's 1 MB map
/// (boot block 0x0-0x7FFF, program 0x8000 up) when opened for it.
/// </summary>
public partial class ReadRangeWindow : Window
{
    public sealed record Range(uint Start, uint End, string Label);

    private readonly bool _civic;
    private readonly uint _end;

    public ReadRangeWindow() : this(false)
    {
    }

    public ReadRangeWindow(bool civic)
    {
        InitializeComponent();
        _civic = civic;
        _end = civic ? RkFamily.RnaFlashEnd : RkRead.FlashEnd;
        if (civic)
        {
            FullChoice.Content = "Full ECM  ·  0x000000 – 0x0FFFFF";
            ProgramChoice.Content = "Program and calibration  ·  0x008000 – 0x0FFFFF (Honda file's span)";
            CalChoice.IsVisible = false;
            BootChoice.Content = "Boot block  ·  0x000000 – 0x007FFF";
            EndHex.Text = "100000";
        }
    }

    /// <summary>A custom range as typed. Null plus the reason when it is not usable.</summary>
    public static Range ParseCustom(string startText, string endText, out string error) =>
        ParseCustom(startText, endText, RkRead.FlashEnd, out error);

    /// <summary>A custom range within a flash map that ends at <paramref name="flashEnd"/>.</summary>
    public static Range ParseCustom(string startText, string endText, uint flashEnd, out string error)
    {
        error = null;
        if (!TryHex(startText, out uint start) || !TryHex(endText, out uint end))
        {
            error = string.Format("Enter hex addresses, for example 0 and {0:X}.", flashEnd);
            return null;
        }
        if (end <= start || end > flashEnd)
        {
            error = string.Format("The end must be above the start and at most 0x{0:X}.", flashEnd);
            return null;
        }
        return new Range(start, end, "custom");
    }

    private static bool TryHex(string text, out uint value)
    {
        text = (text ?? "").Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            text = text[2..];
        return uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private void OnRead(object sender, RoutedEventArgs e)
    {
        Range range;
        if (ProgramChoice.IsChecked == true)
            range = _civic ? new Range(0x8000, _end, "program") : new Range(0x20000, 0x180000, "program");
        else if (CalChoice.IsChecked == true)
            range = new Range(0x180000, _end, "cal");
        else if (BootChoice.IsChecked == true)
            range = new Range(0x0, _civic ? 0x8000u : 0x20000u, "boot");
        else if (CustomChoice.IsChecked == true)
        {
            range = ParseCustom(StartHex.Text, EndHex.Text, _end, out string error);
            if (range is null)
            {
                ErrorText.Text = error;
                return;
            }
        }
        else
            range = new Range(0x0, _end, "full");
        Close(range);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close((Range)null);
}
