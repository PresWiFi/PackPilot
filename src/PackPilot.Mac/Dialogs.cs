using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PackPilot.Mac;

/// <summary>Message and choice dialogs (Avalonia has no built-in message box).</summary>
public static class Dialogs
{
    /// <summary>Shows a message with buttons; returns the clicked button's text, or null when closed. The first button is the default.</summary>
    public static async Task<string?> Show(Window owner, string title, string text, params string[] buttons)
    {
        if (buttons.Length == 0) buttons = new[] { "OK" };
        string? result = null;
        var w = new Window
        {
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        foreach (var b in Enumerable.Reverse(buttons))
        {
            var btn = new Button { Content = b, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = b == buttons[0] };
            if (b == buttons[0]) btn.Classes.Add("primary");
            btn.Click += (_, _) => { result = b; w.Close(); };
            row.Children.Add(btn);
        }
        w.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 },
                new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                },
                row,
            },
        };
        await w.ShowDialog(owner);
        return result;
    }

    /// <summary>Lets the user pick one item; returns null when cancelled.</summary>
    public static async Task<string?> Choose(Window owner, string title, string text, IReadOnlyList<string> items)
    {
        string? result = null;
        var list = new ListBox { ItemsSource = items, SelectedIndex = 0, MaxHeight = 260 };
        var w = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = "Choose", MinWidth = 90, IsDefault = true };
        ok.Classes.Add("primary");
        ok.Click += (_, _) => { result = list.SelectedItem as string; w.Close(); };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        cancel.Click += (_, _) => w.Close();
        list.DoubleTapped += (_, _) => { result = list.SelectedItem as string; w.Close(); };
        w.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 },
                new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                list,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, ok } },
            },
        };
        await w.ShowDialog(owner);
        return result;
    }
}
