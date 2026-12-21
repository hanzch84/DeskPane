using System;
using System.Windows;
using System.Windows.Input;

namespace DeskPane.Views;

/// <summary>Small dark dialog used for text input and confirmations.</summary>
public partial class PromptDialog : Window
{
    private Func<string, string?>? _validate;

    private PromptDialog()
    {
        InitializeComponent();
    }

    /// <summary>Asks for a line of text. Returns null when cancelled.</summary>
    public static string? Ask(string title, string? message, string initial, int selectLength = -1,
        Func<string, string?>? validate = null)
    {
        var dlg = new PromptDialog { _validate = validate };
        dlg.TitleText.Text = title;
        dlg.SetMessage(message);
        dlg.Input.Text = initial;
        dlg.Loaded += (_, _) =>
        {
            dlg.Activate();
            dlg.Input.Focus();
            if (selectLength >= 0 && selectLength <= initial.Length) dlg.Input.Select(0, selectLength);
            else dlg.Input.SelectAll();
        };
        return dlg.ShowDialog() == true ? dlg.Input.Text.Trim() : null;
    }

    /// <summary>Yes/No confirmation.</summary>
    public static bool Confirm(string title, string message, string okText = "확인")
    {
        var dlg = new PromptDialog();
        dlg.TitleText.Text = title;
        dlg.SetMessage(message);
        dlg.Input.Visibility = Visibility.Collapsed;
        dlg.OkButton.Content = okText;
        dlg.Loaded += (_, _) => { dlg.Activate(); dlg.OkButton.Focus(); };
        return dlg.ShowDialog() == true;
    }

    private void SetMessage(string? message)
    {
        MessageText.Text = message ?? string.Empty;
        MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (Input.Visibility == Visibility.Visible && _validate != null)
        {
            var error = _validate(Input.Text.Trim());
            if (error != null)
            {
                ErrorText.Text = error;
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
        }
        DialogResult = true;
    }

    private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        ErrorText.Visibility = Visibility.Collapsed;

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
