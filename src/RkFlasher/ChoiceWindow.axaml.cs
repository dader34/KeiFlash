using Avalonia.Controls;

namespace RkFlasher;

/// <summary>
/// A question with a few answers. Closes with the index of the button
/// pressed, or -1 when the window is closed another way. The last button is
/// the default one.
/// </summary>
public partial class ChoiceWindow : Window
{
    public ChoiceWindow() : this("", "", "", "OK")
    {
    }

    public ChoiceWindow(string title, string head, string body, params string[] buttons)
    {
        InitializeComponent();
        Title = title;
        HeadText.Text = head;
        BodyText.Text = body;
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var b = new Button { Content = buttons[i], IsDefault = i == buttons.Length - 1 };
            b.Click += (_, _) => Close(index);
            Buttons.Children.Add(b);
        }
        Closing += (_, e) => { };
    }

    /// <summary>Shows the question over owner and returns the answer's index (-1: dismissed).</summary>
    public static async System.Threading.Tasks.Task<int> Ask(Window owner, string title, string head, string body,
        params string[] buttons)
    {
        var w = new ChoiceWindow(title, head, body, buttons);
        bool answered = false;
        int answer = -1;
        w.Closed += (_, _) => { };
        object result = await w.ShowDialog<object>(owner);
        if (result is int i)
        {
            answered = true;
            answer = i;
        }
        return answered ? answer : -1;
    }
}
