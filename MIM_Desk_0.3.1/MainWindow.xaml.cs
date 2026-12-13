using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoteDesk;

public partial class MainWindow : Window
{
    private const int Port = 45454;
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxCaptureWidth = 1600;
    private TcpListener? _listener;
    private TcpClient? _incomingClient;
    private TcpClient? _outgoingClient;
    private CancellationTokenSource? _listenerCts;
    private CancellationTokenSource? _controllerCts;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        LocalIpText.Text = GetLocalIPv4() ?? "IP не найден";
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Автоматически запускаем приём входящих подключений после отображения окна.
        Listen_Click(this, new RoutedEventArgs());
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

        System.Windows.Clipboard.SetText(ip);
        AddLog($"IP {ip} скопирован.");
    }

    private async void Listen_Click(object sender, RoutedEventArgs e)
    {
        if (_listener != null)
            return;

        try
        {
            _listenerCts = new CancellationTokenSource();
            var token = _listenerCts.Token;
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start();

            SetStatus("● Приём подключений активен", "#34D399");
            AddLog($"Автоматический приём включён. Порт {Port}. IP этого ПК: {LocalIpText.Text}");

            while (!_closing && !token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(token);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                _incomingClient = client;
                await HandleIncomingClientAsync(client, token);
                _incomingClient = null;
                StopButton.IsEnabled = _outgoingClient != null;

                if (!token.IsCancellationRequested && _outgoingClient == null)
                    SetStatus("● Приём подключений активен", "#34D399");
            }
        }
        catch (SocketException ex)
        {
            AddLog($"Не удалось открыть порт {Port}: {ex.Message}");
            SetStatus("● Ошибка запуска приёма", "#F87171");
        }
        catch (Exception ex)
        {
            if (!_closing) AddLog($"Ошибка приёма: {ex.Message}");
        }
        finally
        {
            _incomingClient = null;
            _listener?.Stop();
            _listener = null;
            _listenerCts?.Dispose();
            _listenerCts = null;
            if (!_closing && _outgoingClient == null)
                SetStatus("● Приём остановлен", "#FBBF24");
            StopButton.IsEnabled = _outgoingClient != null;
        }
    }

    private async Task HandleIncomingClientAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var hello = await ReadLineAsync(stream, token);
                if (hello != "MIM_DESK_SCREEN_030")
                {
                    AddLog("Получен неизвестный запрос. Соединение закрыто.");
                    return;
                }

                AddLog($"Входящий запрос от {client.Client.RemoteEndPoint}.");
                var accepted = false;
                await Dispatcher.InvokeAsync(() =>
                {
                    var result = System.Windows.MessageBox.Show(
                        $"Компьютер {client.Client.RemoteEndPoint} запрашивает просмотр экрана.\n\nРазрешить подключение? Во время сеанса на этом ПК будет виден статус соединения.",
                        "MIM Desk — запрос подключения",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    accepted = result == MessageBoxResult.Yes;
                });

                await WriteLineAsync(stream, accepted ? "MIM_DESK_ACCEPTED" : "MIM_DESK_REJECTED", token);
                if (!accepted)
                {
                    AddLog("Запрос отклонён пользователем.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                SetStatus("● ИДЁТ ПЕРЕДАЧА ЭКРАНА", "#34D399");
                StopButton.IsEnabled = true;
                AddLog("Подключение разрешено. Передача изображения экрана активна.");
                await StreamScreenAsync(stream, token);
                AddLog("Удалённый компьютер отключился.");
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException ex)
        {
            if (!token.IsCancellationRequested) AddLog($"Соединение завершено: {ex.Message}");
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) AddLog($"Ошибка сеанса: {ex.Message}");
        }
        finally
        {
            if (!_closing && !token.IsCancellationRequested)
            {
                StopButton.IsEnabled = _outgoingClient != null;
                SetStatus("● Приём подключений активен", "#34D399");
            }
        }
    }

    private async Task StreamScreenAsync(NetworkStream stream, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            var frame = await Task.Run(CaptureScreenJpeg, token);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, frame.Length);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(frame, token);
            await Task.Delay(160, token);
        }
    }

    private static byte[] CaptureScreenJpeg()
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                     ?? throw new InvalidOperationException("Не удалось определить основной экран.");
        using var source = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, source.Size, CopyPixelOperation.SourceCopy);
        }

        var scale = Math.Min(1.0, (double)MaxCaptureWidth / source.Width);
        var width = Math.Max(1, (int)(source.Width * scale));
        var height = Math.Max(1, (int)(source.Height * scale));
        using var resized = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(resized))
        {
            graphics.CompositingQuality = CompositingQuality.HighSpeed;
            graphics.InterpolationMode = InterpolationMode.Bilinear;
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.DrawImage(source, 0, 0, width, height);
        }

        using var output = new MemoryStream();
        var jpeg = ImageCodecInfo.GetImageEncoders().First(codec => codec.MimeType == "image/jpeg");
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, 55L);
        resized.Save(output, jpeg, parameters);
        return output.ToArray();
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var ipText = RemoteIpTextBox.Text.Trim();
        if (!IPAddress.TryParse(ipText, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            System.Windows.MessageBox.Show("Введи корректный IPv4-адрес, например 192.168.1.25.",
                "MIM Desk", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var client = new TcpClient();
        _controllerCts?.Dispose();
        _controllerCts = new CancellationTokenSource();
        var token = _controllerCts.Token;
        _outgoingClient = client;
        ConnectButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        SetStatus("● Подключение...", "#FBBF24");
        AddLog($"Подключение к {ip}:{Port}...");

        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await client.ConnectAsync(ip, Port, timeout.Token);
                var stream = client.GetStream();

                await WriteLineAsync(stream, "MIM_DESK_SCREEN_030", timeout.Token);
                var response = await ReadLineAsync(stream, timeout.Token);

                if (response == "MIM_DESK_REJECTED")
                {
                    AddLog("Пользователь удалённого компьютера отклонил запрос.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                if (response != "MIM_DESK_ACCEPTED")
                    throw new IOException("Удалённый компьютер вернул неожиданный ответ.");

                AddLog("Подключение разрешено. Получаем изображение экрана.");
                SetStatus("● ПРОСМОТР ЭКРАНА", "#34D399");
                ScreenPlaceholder.Visibility = Visibility.Collapsed;
                ScreenImage.Visibility = Visibility.Visible;

                while (!token.IsCancellationRequested)
                {
                    var header = new byte[4];
                    await ReadExactlyAsync(stream, header, token);
                    var length = BinaryPrimitives.ReadInt32BigEndian(header);
                    if (length <= 0 || length > MaxFrameBytes)
                        throw new IOException($"Некорректный размер кадра: {length} байт.");

                    var frame = new byte[length];
                    await ReadExactlyAsync(stream, frame, token);
                    var bitmap = new BitmapImage();
                    using (var memory = new MemoryStream(frame))
                    {
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.StreamSource = memory;
                        bitmap.EndInit();
                        bitmap.Freeze();
                    }

                    await Dispatcher.InvokeAsync(() => ScreenImage.Source = bitmap);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!_closing) AddLog("Сеанс остановлен.");
        }
        catch (SocketException ex)
        {
            AddLog($"Не удалось подключиться: {ex.Message}");
            SetStatus("● Нет соединения", "#F87171");
        }
        catch (IOException ex)
        {
            if (!token.IsCancellationRequested)
            {
                AddLog($"Передача экрана завершена: {ex.Message}");
                SetStatus("● Соединение прервано", "#F87171");
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                AddLog($"Ошибка: {ex.Message}");
                SetStatus("● Ошибка соединения", "#F87171");
            }
        }
        finally
        {
            _outgoingClient = null;
            _controllerCts?.Dispose();
            _controllerCts = null;
            ConnectButton.IsEnabled = !_closing;
            StopButton.IsEnabled = _incomingClient != null;
            ScreenImage.Visibility = Visibility.Collapsed;
            ScreenImage.Source = null;
            ScreenPlaceholder.Visibility = Visibility.Visible;
            if (!_closing && _incomingClient == null && _listener != null)
                SetStatus("● Приём подключений активен", "#34D399");
            else if (!_closing && _incomingClient == null)
                SetStatus("● Не подключён", "#FBBF24");
        }
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken token)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (bytes.Count < 256)
        {
            var read = await stream.ReadAsync(one, token);
            if (read == 0) throw new EndOfStreamException("Удалённый компьютер закрыл соединение.");
            if (one[0] == (byte)'\n') break;
            if (one[0] != (byte)'\r') bytes.Add(one[0]);
        }
        if (bytes.Count >= 256) throw new IOException("Слишком длинная служебная команда.");
        return System.Text.Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static async Task WriteLineAsync(NetworkStream stream, string line, CancellationToken token)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, token);
    }

    private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), token);
            if (read == 0) throw new EndOfStreamException("Поток передачи экрана закрыт.");
            offset += read;
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        AddLog("Отключение активного сеанса...");
        try { _controllerCts?.Cancel(); } catch { }
        try { _incomingClient?.Close(); } catch { }
        try { _outgoingClient?.Close(); } catch { }
        StopButton.IsEnabled = false;
        SetStatus("● Отключение", "#FBBF24");
        // Фоновый приём оставляем включённым: после отключения можно сразу принять новый запрос.
    }

    private void SetStatus(string text, string color)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SetStatus(text, color));
            return;
        }

        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
    }

    private void AddLog(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => AddLog(message));
            return;
        }
        LogText.Text = $"Журнал: {message}";
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        try { _listenerCts?.Cancel(); } catch { }
        try { _controllerCts?.Cancel(); } catch { }
        try { _incomingClient?.Close(); } catch { }
        try { _outgoingClient?.Close(); } catch { }
        try { _listener?.Stop(); } catch { }
    }
}
