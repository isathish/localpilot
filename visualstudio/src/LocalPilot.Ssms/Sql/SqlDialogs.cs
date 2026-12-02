using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalPilot.Acp.Sql;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Sql;

/// <summary>What the Database Object dialog does with the chosen object.</summary>
internal enum ObjectCommand
{
    Explain,
    GenerateSelect,
    GenerateInsert,
    GenerateTests,
    Document,
}

/// <summary>
/// The SQL commands' small modal dialogs (Write SQL, Explain Error, the SQL login prompt, the database object picker),
/// built in code on the shell's themed <see cref="DialogWindow"/>. Call them on the UI thread.
/// </summary>
internal static class SqlDialogs
{
    /// <summary>A multi-line text prompt; null when cancelled or empty.</summary>
    public static string? AskText(string title, string label, string hint, string initial)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var box = new TextBox
        {
            Text = initial,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinLines = 5,
            Height = 140,
            Margin = new Thickness(0, 4, 0, 4),
        };
        var window = Window(title, 520, Stack(Label(label), box, Hint(hint)), out var ok);
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        // Ctrl+Enter accepts (Enter adds a line).
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                window.DialogResult = true;
            }
        };
        return window.ShowModal() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    /// <summary>The SQL login and password for a server; null when cancelled.</summary>
    public static SqlLoginSecret? AskLogin(string server, string? login)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var user = new TextBox { Text = login ?? string.Empty, Margin = new Thickness(0, 2, 0, 8) };
        var password = new PasswordBox { Margin = new Thickness(0, 2, 0, 8) };
        var window = Window(
            "LocalPilot: SQL Server login",
            420,
            Stack(
                Hint($"LocalPilot reads metadata from {server} with its own read-only connection. The password stays in memory until SSMS closes; it is never saved or sent to a model."),
                Label("Login"),
                user,
                Label("Password"),
                password),
            out _);
        window.Loaded += (_, _) => (user.Text.Length > 0 ? (Control)password : user).Focus();
        if (window.ShowModal() != true || user.Text.Trim().Length == 0)
        {
            password.Clear();
            return null;
        }

        return new SqlLoginSecret(user.Text.Trim(), password.SecurePassword);
    }

    /// <summary>Picks an object of the database and what to do with it; null when cancelled.</summary>
    public static (SqlObject Object, ObjectCommand Command)? PickObject(string database, IReadOnlyList<SqlObject> objects, SqlObject? preselected)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var filter = new TextBox { Margin = new Thickness(0, 2, 0, 6), Text = preselected?.Name ?? string.Empty };
        var list = new ListBox { Height = 260, Margin = new Thickness(0, 0, 0, 8) };
        var actions = new ComboBox { Margin = new Thickness(0, 2, 0, 0) };
        var choices = new (ObjectCommand Command, string Text)[]
        {
            (ObjectCommand.Explain, "Explain (chat)"),
            (ObjectCommand.GenerateSelect, "Generate SELECT (into the query window)"),
            (ObjectCommand.GenerateInsert, "Generate INSERT (into the query window, tables only)"),
            (ObjectCommand.GenerateTests, "Generate tSQLt tests (chat)"),
            (ObjectCommand.Document, "Document (chat)"),
        };
        foreach (var c in choices)
        {
            actions.Items.Add(c.Text);
        }

        actions.SelectedIndex = 0;

        void Refill()
        {
            string f = filter.Text.Trim();
            var selected = list.SelectedItem as SqlObject ?? preselected;
            list.Items.Clear();
            foreach (var o in objects.Where(o => f.Length == 0 || o.ToString().IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).Take(1000))
            {
                list.Items.Add(o);
            }

            list.SelectedItem = selected is not null && list.Items.Contains(selected) ? selected : list.Items.Count > 0 ? list.Items[0] : null;
            list.ScrollIntoView(list.SelectedItem);
        }

        filter.TextChanged += (_, _) => Refill();
        filter.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Down or Key.Up && list.Items.Count > 0)
            {
                list.SelectedIndex = Math.Max(0, Math.Min(list.Items.Count - 1, list.SelectedIndex + (e.Key == Key.Down ? 1 : -1)));
                list.ScrollIntoView(list.SelectedItem);
                e.Handled = true;
            }
        };
        Refill();
        var window = Window(
            $"LocalPilot: database object ({database})",
            520,
            Stack(Label("Find a table, view, procedure or function"), filter, list, Label("Action"), actions),
            out _);
        list.MouseDoubleClick += (_, _) => window.DialogResult = list.SelectedItem is not null;
        window.Loaded += (_, _) => filter.Focus();
        if (window.ShowModal() != true || list.SelectedItem is not SqlObject chosen)
        {
            return null;
        }

        return (chosen, choices[Math.Max(0, actions.SelectedIndex)].Command);
    }

    private static DialogWindow Window(string title, double width, UIElement body, out Button ok)
    {
        var window = new DialogWindow
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            HasMinimizeButton = false,
            HasMaximizeButton = false,
        };
        ok = new Button { Content = "OK", IsDefault = true, MinWidth = 75, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 75 };
        ok.Click += (_, _) => window.DialogResult = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var root = new StackPanel { Margin = new Thickness(12) };
        root.Children.Add(body);
        root.Children.Add(buttons);
        window.Content = root;
        return window;
    }

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var c in children)
        {
            panel.Children.Add(c);
        }

        return panel;
    }

    private static TextBlock Label(string text) => new() { Text = text, Margin = new Thickness(0, 0, 0, 2) };

    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(0, 0, 0, 8) };
}
