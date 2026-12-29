using System.IO;
using System.Windows;
using Oexplorer.App.Interop;

namespace Oexplorer.App.Views;

public partial class InputDialog : Window
{
    public string Value => InputBox.Text;

    public InputDialog(string title, string prompt, string initialValue, bool selectFileNameOnly = false)
    {
        InitializeComponent();
        Title = title;
        PromptText.Text = prompt;
        InputBox.Text = initialValue;

        Loaded += (_, _) =>
        {
            ShellNative.ApplyDarkTitleBar(this, App.IsDarkTheme);
            InputBox.Focus();
            if (selectFileNameOnly)
            {
                int dot = initialValue.LastIndexOf('.');
                if (dot > 0) InputBox.Select(0, dot);
                else InputBox.SelectAll();
            }
            else
            {
                InputBox.SelectAll();
            }
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
