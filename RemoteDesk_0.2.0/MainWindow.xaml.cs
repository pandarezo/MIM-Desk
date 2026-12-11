using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;

namespace RemoteDesk;

public partial class MainWindow : Window
{
    private const int Port = 45454;
    private TcpListener? _listener;
    private TcpClient? _activeClient;
    private CancellationTokenSource? _sessionCts;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        LocalIpText.Text = GetLocalIPv4() ?? "IP не найден";
    }

    private static string? GetLocalIPv4()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up ||
                ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            var address = ni.GetIPProperties().UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                                     !IPAddress.IsLoopback(a.Address));
            if (address != null)
                return address.Address.ToString();
        }

        return null;
    }

    private void CopyIp_Click(object sender, RoutedEventArgs e)
    {
        var ip = LocalIpText.Text;
        if (string.IsNullOrWhiteSpace(ip) || ip == "IP не найден")
            return;

        Clipboard.SetText(ip);
        AddLog($"IP {ip} скопирован.");
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (_listener != null)
        {
            AddLog("Ожидание уже запущено.");
            return;
        }

        try
        {
            _sessionCts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();

            ListenButton.IsEnabled = false;
            SetStatus("● Ожидание подключения", "#FBBF24");
            AddLog($"Ожидание подключений на порту {Port}. IP этого ПК: {LocalIpText.Text}");

            while (!_closing && _sessionCts != null && !_sessionCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_sessionCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _activeClient = client;
                _ = HandleIncomingClientAsync(client, _sessionCts.Token);
                break;
            }
        }
        catch (SocketException ex)
        {
            AddLog($"Не удалось открыть порт {Port}: {ex.Message}");
            SetStatus("● Ошибка запуска", "#F87171");
            ListenButton.IsEnabled = true;
            StopListener();
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка: {ex.Message}");
            ListenButton.IsEnabled = true;
            StopListener();
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            using (var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true) { AutoFlush = true })
            {
                var hello = await reader.ReadLineAsync(token);
                if (hello != "REMOTE_DESK_HELLO")
                {
                    AddLog("Получен неизвестный запрос. Соединение закрыто.");
                    return;
                }

                AddLog($"Входящий запрос от {client.Client.RemoteEndPoint}.");

                var accepted = false;
                await Dispatcher.InvokeAsync(() =>
                {
                    var result = MessageBox.Show(
                        $"Компьютер {client.Client.RemoteEndPoint} запрашивает подключение.\n\nРазрешить тестовое соединение?",
                        "RemoteDesk — запрос подключения",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    accepted = result == MessageBoxResult.Yes;
                });

                await writer.WriteLineAsync(accepted ? "REMOTE_DESK_ACCEPTED" : "REMOTE_DESK_REJECTED");

                if (!accepted)
                {
                    AddLog("Запрос отклонён пользователем.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                AddLog("Соединение установлено. Канал остаётся открытым до закрытия одной из программ.");
                SetStatus("● Соединение установлено", "#34D399");

                while (!token.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(token);
                    if (line == null)
                        break;
                }

                AddLog("Удалённый компьютер отключился.");
                SetStatus("● Ожидание подключения", "#FBBF24");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException ex)
        {
            AddLog($"Соединение завершено: {ex.Message}");
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка соединения: {ex.Message}");
        }
        finally
        {
            _activeClient = null;
            if (!_closing)
                ListenButton.IsEnabled = true;
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var ipText = RemoteIpTextBox.Text.Trim();

        if (!IPAddress.TryParse(ipText, out var ip) ||
            ip.AddressFamily != AddressFamily.InterNetwork)
        {
            MessageBox.Show("Введи корректный IPv4-адрес, например 192.168.1.25.",
                "RemoteDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ConnectButton.IsEnabled = false;
        SetStatus("● Подключение...", "#FBBF24");
        AddLog($"Подключение к {ip}:{Port}...");

        var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            await client.ConnectAsync(ip, Port, timeout.Token);

            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

            await writer.WriteLineAsync("REMOTE_DESK_HELLO");

            var response = await reader.ReadLineAsync(timeout.Token);
            if (response == "REMOTE_DESK_ACCEPTED")
            {
                AddLog("Удалённый компьютер разрешил подключение. Тест связи пройден.");
                SetStatus("● Соединение установлено", "#34D399");
                MessageBox.Show("Соединение успешно установлено!\n\nСетевая связь между компьютерами работает.",
                    "RemoteDesk", MessageBoxButton.OK, MessageBoxImage.Information);

                // Keep the TCP connection alive until the host closes it or this app exits.
                _sessionCts = new CancellationTokenSource();
                await reader.ReadLineAsync(_sessionCts.Token);
            }
            else if (response == "REMOTE_DESK_REJECTED")
            {
                AddLog("Пользователь удалённого компьютера отклонил запрос.");
                SetStatus("● Запрос отклонён", "#FBBF24");
            }
            else
            {
                AddLog("Удалённый компьютер вернул неожиданный ответ.");
                SetStatus("● Ошибка соединения", "#F87171");
            }
        }
        catch (OperationCanceledException)
        {
            AddLog("Истекло время ожидания подключения или ответа.");
            SetStatus("● Тайм-аут", "#F87171");
        }
        catch (SocketException ex)
        {
            AddLog($"Не удалось подключиться: {ex.Message}");
            SetStatus("● Нет соединения", "#F87171");
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка: {ex.Message}");
            SetStatus("● Ошибка соединения", "#F87171");
        }
        finally
        {
            client.Dispose();
            ConnectButton.IsEnabled = true;
        }
    }

    private void SetStatus(string text, string color)
    {
        Dispatcher.Invoke(() =>
        {
            StatusText.Text = text;
            StatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        });
    }

    private void AddLog(string message)
    {
        Dispatcher.Invoke(() =>
        {
            LogText.Text = $"Журнал: {message}";
        });
    }

    private void StopListener()
    {
        try { _sessionCts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _activeClient?.Close(); } catch { }
        _listener = null;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        StopListener();
    }
}
