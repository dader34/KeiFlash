using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace RkFlasher;

/// <summary>
/// Asked when Read ECM is pressed: which part of the flash. Closes with the
/// chosen range (end exclusive) and a short label for the file name, or
/// null for cancel.
/// </summary>
public partial class ReadRangeWindow : Window
{
    public sealed record Range(uint Start, uint End, string Label);

    public ReadRangeWindow()
    {
        InitializeComponent();
    }

    /// <summary>A custom range as typed. Null plus the reason when it is not usable.</summary>
    public static Range ParseCustom(string startText, string endText, out string error)
    {
        error = null;
        if (!TryHex(startText, out uint start) || !TryHex(endText, out uint end))
        {
            error = "Enter hex addresses, for example 0 and 200000.";
            return null;
        }
        if (end <= start || end > RkRead.FlashEnd)
        {
            error = string.Format("The end must be above the start and at most 0x{0:X}.", RkRead.FlashEnd);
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
            range = new Range(0x20000, 0x180000, "program");
        else if (CalChoice.IsChecked == true)
            range = new Range(0x180000, RkRead.FlashEnd, "cal");
        else if (BootChoice.IsChecked == true)
            range = new Range(0x0, 0x20000, "boot");
        else if (CustomChoice.IsChecked == true)
        {
            range = ParseCustom(StartHex.Text, EndHex.Text, out string error);
            if (range is null)
            {
                ErrorText.Text = error;
                return;
            }
        }
        else
            range = new Range(0x0, RkRead.FlashEnd, "full");
        Close(range);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close((Range)null);
}
