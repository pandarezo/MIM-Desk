using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RemoteDesk;

internal sealed class TrustedDevicesWindow : Window
{
    private readonly TrustedDeviceStore _store;
    private readonly System.Windows.Controls.ListBox _list;

    public TrustedDevicesWindow(TrustedDeviceStore store)
    {
        _store = store;
        Title = "MIM Desk — белый список устройств";
        Width = 650;
        Height = 420;
        MinWidth = 540;
        MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 24, 39));
        Foreground = System.Windows.Media.Brushes.White;
        ShowInTaskbar = false;

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        heading.Children.Add(new TextBlock
        {
            Text = "Доверенные компьютеры",
            FontSize = 21,
            FontWeight = FontWeights.SemiBold
        });
        heading.Children.Add(new TextBlock
        {
            Text = "Эти устройства могут подключаться без повторного подтверждения. Удалённые устройства снова будут спрашивать разрешение.",
            FontSize = 12,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(156, 163, 175)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0)
        });
        Grid.SetRow(heading, 0);
        root.Children.Add(heading);

        _list = new System.Windows.Controls.ListBox
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(31, 41, 55)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 65, 81)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            DisplayMemberPath = "DisplayText"
        };
        Grid.SetRow(_list, 1);
        root.Children.Add(_list);

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        buttons.Children.Add(MakeButton("Удалить выбранное", "#991B1B", RemoveSelected));
        buttons.Children.Add(MakeButton("Закрыть", "#374151", Close));
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);

        Content = root;
        Refresh();
    }

    private System.Windows.Controls.Button MakeButton(string text, string color, Action click)
    {
        var button = new System.Windows.Controls.Button
        {
            Content = text,
            Height = 38,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(8, 12, 0, 0),
            Background = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(color),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0)
        };
        button.Click += (_, _) => click();
        return button;
    }

    private void Refresh()
    {
        _list.ItemsSource = null;
        _list.ItemsSource = _store.Devices;
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItem is not TrustedDevice selected)
            return;

        var result = System.Windows.MessageBox.Show(
            $"Удалить «{selected.Name}» из белого списка?\nПри следующем подключении устройство снова запросит разрешение.",
            "MIM Desk",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);

        if (result != System.Windows.MessageBoxResult.Yes)
            return;

        _store.Remove(selected.Fingerprint);
        Refresh();
    }
}
