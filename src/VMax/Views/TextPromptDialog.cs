using System.Windows;
using System.Windows.Controls;

namespace VMax.Views;

/// <summary>Small one-field prompt dialog (e.g. change browser URL).</summary>
public sealed class TextPromptDialog : Window
{
    private readonly TextBox _box;

    public string Value => _box.Text.Trim();

    public TextPromptDialog(string title, string label, string initialValue)
    {
        Title = title;
        Width = 520;
        Height = 190;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        var grid = new Grid { Margin = new Thickness(20) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var labelText = new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("MicroLabel"),
            Margin = new Thickness(0, 0, 0, 6),
        };
        Grid.SetRow(labelText, 0);
        grid.Children.Add(labelText);

        _box = new TextBox
        {
            Text = initialValue,
            Style = (Style)FindResource("StudioTextBox"),
        };
        Grid.SetRow(_box, 1);
        grid.Children.Add(_box);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var cancel = new Button
        {
            Content = "Cancel",
            Style = (Style)FindResource("StudioButton"),
            Width = 100,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true,
        };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        var ok = new Button
        {
            Content = "OK",
            Style = (Style)FindResource("StudioButton"),
            Width = 100,
            IsDefault = true,
        };
        ok.Click += (_, _) => { DialogResult = true; Close(); };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        Grid.SetRow(buttons, 3);
        grid.Children.Add(buttons);

        Content = grid;
        Loaded += (_, _) => { _box.Focus(); _box.SelectAll(); };
    }
}
