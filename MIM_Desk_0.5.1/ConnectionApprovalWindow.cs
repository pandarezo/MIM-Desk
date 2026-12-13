using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RemoteDesk;

internal enum ConnectionApprovalChoice
{
    Deny,
    AllowOnce,
    Trust
}

internal sealed class ConnectionApprovalWindow : Window
{
    public ConnectionApprovalChoice Decision { get; private set; } = ConnectionApprovalChoice.Deny;

    public ConnectionApprovalWindow(string deviceName, string remoteAddress, string fingerprint)
    {
        Title = "MIM Desk — новое устройство";
        Width = 560;
        Height = 350;
        MinWidth = 500;
        MinHeight = 330;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 24, 39));
        Foreground = System.Windows.Media.Brushes.White;
        ShowInTaskbar = false;

        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = "Запрос от нового компьютера",
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            Foreground = System.Windows.Media.Brushes.White,
            Margin = new Thickness(0, 0, 0, 14)
        });
        content.Children.Add(new TextBlock
        {
            Text = $"Устройство: {deviceName}\nАдрес: {remoteAddress}\nОтпечаток ключа: {fingerprint}",
            FontSize = 13,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(203, 213, 225)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        content.Children.Add(new TextBlock
        {
            Text = "Можно разрешить подключение только сейчас или добавить этот компьютер в белый список. Доверенные устройства в дальнейшем подключаются без повторного вопроса.",
            FontSize = 13,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(156, 163, 175)),
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(content, 0);
        root.Children.Add(content);

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        buttons.Children.Add(MakeButton("Запретить", "#991B1B", () => Finish(ConnectionApprovalChoice.Deny)));
        buttons.Children.Add(MakeButton("Разрешить один раз", "#374151", () => Finish(ConnectionApprovalChoice.AllowOnce)));
        buttons.Children.Add(MakeButton("Добавить в белый список", "#2563EB", () => Finish(ConnectionApprovalChoice.Trust)));
        Grid.SetRow(buttons, 1);
        root.Children.Add(buttons);

        Content = root;
    }

    private System.Windows.Controls.Button MakeButton(string text, string color, Action click)
    {
        var button = new System.Windows.Controls.Button
        {
            Content = text,
            Height = 38,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(6, 12, 0, 0),
            Background = (System.Windows.Media.Brush)new BrushConverter().ConvertFromString(color),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold
        };
        button.Click += (_, _) => click();
        return button;
    }

    private void Finish(ConnectionApprovalChoice choice)
    {
        Decision = choice;
        DialogResult = true;
    }
}
