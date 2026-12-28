using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;

namespace CloudTunnelManager
{
    /// <summary>A plain message window: Avalonia has no built-in message box.</summary>
    public static class Dialogs
    {
        public static Task Warn(Window owner, string message)
        {
            return Show(owner, message, new string[] { "OK" });
        }

        /// <summary>Returns true when the first (primary) button was chosen.</summary>
        public static async Task<bool> Ask(Window owner, string message, string yes, string no)
        {
            return await Show(owner, message, new string[] { yes, no }) == 0;
        }

        /// <summary>Returns the index of the button chosen; closing the window counts as the last button.</summary>
        public static Task<int> Choose(Window owner, string message, params string[] buttons)
        {
            return Show(owner, message, buttons);
        }

        /// <summary>
        /// Asks for the security code a bastion wants, and answers the prompt. Not modal, so
        /// Disconnect stays within reach. The window
        /// closes by itself when the question goes away (disconnected, or too late).
        /// </summary>
        /// <param name="inFront">The main window is out of sight: show above other windows, without it.</param>
        /// <param name="takeFocus">False when nobody just pressed Connect, so typing elsewhere does not land in here.</param>
        public static void AskSecurityCode(Window owner, string tunnel, SecurityPrompt prompt, bool inFront, bool takeFocus, System.Action<string> openUrl)
        {
            Window dialog = new Window();
            dialog.Title = "Security code for " + tunnel;
            dialog.Width = 440;
            dialog.SizeToContent = SizeToContent.Height;
            dialog.CanResize = false;
            dialog.ShowInTaskbar = inFront;
            dialog.Topmost = inFront;
            dialog.ShowActivated = takeFocus;
            dialog.WindowStartupLocation = inFront ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
            dialog.Icon = owner.Icon;
            dialog.Background = Brushes.White;

            StackPanel panel = new StackPanel { Margin = new Thickness(24, 22, 24, 20), Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = tunnel + " needs a security code", FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (prompt.Again)
            {
                panel.Children.Add(new TextBlock { Text = "The last code was not accepted.", Foreground = new SolidColorBrush(Color.Parse("#D93025")), TextWrapping = TextWrapping.Wrap });
            }

            StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            Button cancel = new Button { Content = "Cancel", IsCancel = true };
            cancel.Click += delegate { prompt.Cancel(); };
            Control focus = cancel;

            if (prompt.Kind == PromptKind.Choice)
            {
                panel.Children.Add(new TextBlock { Text = "How do you want to confirm that it is you?", TextWrapping = TextWrapping.Wrap });
                foreach (System.Collections.Generic.KeyValuePair<string, string> option in prompt.Options)
                {
                    string number = option.Key;
                    Button button = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 36 };
                    button.Content = new TextBlock { Text = option.Value, TextWrapping = TextWrapping.Wrap };
                    button.Click += delegate { prompt.Answer(number); };
                    if (focus == cancel) focus = button;
                    panel.Children.Add(button);
                }
            }
            else
            {
                panel.Children.Add(TextWithLink(prompt.Text, prompt.Link, openUrl));
                Button go = new Button { IsDefault = true };
                go.Classes.Add("primary");
                row.Children.Add(go);
                if (prompt.Kind == PromptKind.Approve)
                {
                    go.Content = "I have approved it";
                    go.Click += delegate { prompt.Answer(""); };
                    focus = go;
                }
                else
                {
                    TextBox box = new TextBox { PlaceholderText = "Security code", FontSize = 18, MinHeight = 40, VerticalContentAlignment = VerticalAlignment.Center };
                    go.Content = "Continue";
                    go.IsEnabled = false;
                    box.TextChanged += delegate { go.IsEnabled = !string.IsNullOrWhiteSpace(box.Text); };
                    // Codes are often shown, and copied, as "123 456".
                    go.Click += delegate { prompt.Answer(string.Concat((box.Text ?? "").Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries))); };
                    panel.Children.Add(box);
                    focus = box;
                }
            }
            row.Children.Add(cancel);
            panel.Children.Add(row);
            dialog.Content = panel;

            bool open = true, over = false;
            dialog.Opened += delegate { if (takeFocus) focus.Focus(); };
            dialog.Closed += delegate { open = false; prompt.Cancel(); };
            prompt.Closed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { over = true; if (open) dialog.Close(); });
            if (prompt.IsOver || over) return;
            if (inFront) dialog.Show(); else dialog.Show(owner);
        }

        /// <summary>The text with its web address, if any, as a link in the middle of the sentence.</summary>
        private static TextBlock TextWithLink(string text, string link, System.Action<string> openUrl)
        {
            TextBlock block = new TextBlock { TextWrapping = TextWrapping.Wrap };
            int at = link == null ? -1 : text.IndexOf(link, System.StringComparison.Ordinal);
            if (at < 0)
            {
                block.Text = text;
                return block;
            }
            Button button = new Button { Content = link, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0 };
            button.Classes.Add("link");
            button.Click += delegate { openUrl(link); };
            ToolTip.SetTip(button, "Open in your browser");
            block.Inlines.Add(new Run(text.Substring(0, at)));
            block.Inlines.Add(new InlineUIContainer(button) { BaselineAlignment = BaselineAlignment.TextBottom });
            block.Inlines.Add(new Run(text.Substring(at + link.Length)));
            return block;
        }

        private static Task<int> Show(Window owner, string message, string[] buttons)
        {
            TaskCompletionSource<int> result = new TaskCompletionSource<int>();
            Window dialog = new Window();
            dialog.Title = "Cloud Tunnel Manager";
            dialog.Width = buttons.Length > 2 ? 580 : 440;
            dialog.SizeToContent = SizeToContent.Height;
            dialog.CanResize = false;
            dialog.ShowInTaskbar = false;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            dialog.Icon = owner.Icon;
            dialog.Background = Brushes.White;

            TextBlock text = new TextBlock();
            text.Text = message;
            text.TextWrapping = TextWrapping.Wrap;
            text.Margin = new Thickness(24, 22, 24, 18);

            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.HorizontalAlignment = HorizontalAlignment.Right;
            row.Spacing = 8;
            row.Margin = new Thickness(24, 0, 24, 20);
            for (int i = 0; i < buttons.Length; i++)
            {
                int index = i;
                Button button = new Button();
                button.Content = buttons[i];
                if (i == 0) { button.Classes.Add("primary"); button.IsDefault = true; }
                else if (i == buttons.Length - 1) button.IsCancel = true; // Esc is the last button, as closing the window is
                button.Click += delegate { result.TrySetResult(index); dialog.Close(); };
                row.Children.Add(button);
            }

            StackPanel panel = new StackPanel();
            panel.Children.Add(text);
            panel.Children.Add(row);
            dialog.Content = panel;
            dialog.Closed += delegate { result.TrySetResult(buttons.Length - 1); };
            dialog.ShowDialog(owner);
            return result.Task;
        }
    }
}
