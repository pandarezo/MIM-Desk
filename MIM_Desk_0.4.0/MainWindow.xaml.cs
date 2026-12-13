using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RemoteDesk;

public partial class MainWindow : Window
{
    private const int Port = 45454;
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxCaptureWidth = 1600;
    private const byte PacketVideo = 1;
    private const byte PacketInput = 2;
    private const int InputPayloadLength = 15;
    private const int MouseMoveIntervalMs = 35;

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseXDown = 0x0080;
    private const uint MouseXUp = 0x0100;
    private const uint MouseWheelFlag = 0x0800;
    private const uint KeyUpFlag = 0x0002;
    private const uint KeyExtendedFlag = 0x0001;

    private TcpListener? _listener;
    private TcpClient? _incomingClient;
    private TcpClient? _outgoingClient;
    private CancellationTokenSource? _listenerCts;
    private CancellationTokenSource? _controllerCts;
    private NetworkStream? _controllerStream;
    private readonly SemaphoreSlim _controllerWriteLock = new(1, 1);
    private readonly HashSet<ushort> _pressedRemoteKeys = new();
    private readonly HashSet<int> _pressedRemoteMouseButtons = new();
    private readonly HashSet<int> _pressedLocalMouseButtons = new();
    private long _lastMouseMoveTick;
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
                if (hello != "MIM_DESK_CONTROL_040")
                {
                    AddLog("Получен неизвестный запрос или несовместимая версия MIM Desk. Соединение закрыто.");
                    return;
                }

                AddLog($"Входящий запрос от {client.Client.RemoteEndPoint}.");
                var accepted = false;
                await Dispatcher.InvokeAsync(() =>
                {
                    var result = System.Windows.MessageBox.Show(
                        $"Компьютер {client.Client.RemoteEndPoint} запрашивает просмотр экрана и управление мышью и клавиатурой.\n\nРазрешить полный удалённый доступ на время этого сеанса?",
                        "MIM Desk — запрос удалённого управления",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    accepted = result == MessageBoxResult.Yes;
                });

                await WriteLineAsync(stream, accepted ? "MIM_DESK_ACCEPTED_040" : "MIM_DESK_REJECTED_040", token);
                if (!accepted)
                {
                    AddLog("Запрос отклонён пользователем.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                SetStatus("● АКТИВНО: ПРОСМОТР И УПРАВЛЕНИЕ", "#34D399");
                StopButton.IsEnabled = true;
                AddLog("Подключение разрешено. Передача экрана и удалённое управление активны.");

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var videoTask = StreamScreenAsync(stream, sessionCts.Token);
                var inputTask = ReceiveInputAsync(stream, sessionCts.Token);

                try
                {
                    await Task.WhenAny(videoTask, inputTask);
                    sessionCts.Cancel();
                    await Task.WhenAll(videoTask, inputTask);
                }
                finally
                {
                    sessionCts.Cancel();
                    ResetRemoteInputState();
                }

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
            ResetRemoteInputState();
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
            var header = new byte[5];
            header[0] = PacketVideo;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), frame.Length);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(frame, token);
            await Task.Delay(160, token);
        }
    }

    private async Task ReceiveInputAsync(NetworkStream stream, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var header = new byte[5];
                await ReadExactlyAsync(stream, header, token);
                if (header[0] != PacketInput)
                    throw new IOException("Получен неизвестный тип управляющего пакета.");

                var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
                if (length != InputPayloadLength)
                    throw new IOException("Некорректная длина управляющего пакета.");

                var payload = new byte[InputPayloadLength];
                await ReadExactlyAsync(stream, payload, token);
                ApplyRemoteInput(payload);
            }
        }
        finally
        {
            ResetRemoteInputState();
        }
    }

    private void ApplyRemoteInput(byte[] payload)
    {
        var type = (RemoteInputType)payload[0];
        var x = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4));
        var y = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5, 4));
        var data = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4));
        var virtualKey = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(13, 2));

        switch (type)
        {
            case RemoteInputType.MouseMove:
                MoveRemoteMouse(x, y);
                break;
            case RemoteInputType.MouseDown:
                SetRemoteMouseButton(data, true);
                break;
            case RemoteInputType.MouseUp:
                SetRemoteMouseButton(data, false);
                break;
            case RemoteInputType.MouseWheel:
                mouse_event(MouseWheelFlag, 0, 0, unchecked((uint)data), UIntPtr.Zero);
                break;
            case RemoteInputType.KeyDown:
                SetRemoteKey(virtualKey, true);
                break;
            case RemoteInputType.KeyUp:
                SetRemoteKey(virtualKey, false);
                break;
            default:
                throw new IOException("Неизвестная команда управления.");
        }
    }

    private static void MoveRemoteMouse(int normalizedX, int normalizedY)
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                     ?? throw new InvalidOperationException("Не удалось определить основной экран.");
        var x = Math.Clamp(normalizedX, 0, 65535);
        var y = Math.Clamp(normalizedY, 0, 65535);
        var pixelX = bounds.Left + (int)Math.Round(x * (bounds.Width - 1) / 65535.0);
        var pixelY = bounds.Top + (int)Math.Round(y * (bounds.Height - 1) / 65535.0);
        SetCursorPos(pixelX, pixelY);
    }

    private void SetRemoteMouseButton(int button, bool down)
    {
        uint flags;
        uint data = 0;

        switch (button)
        {
            case 1: flags = down ? MouseLeftDown : MouseLeftUp; break;
            case 2: flags = down ? MouseRightDown : MouseRightUp; break;
            case 3: flags = down ? MouseMiddleDown : MouseMiddleUp; break;
            case 4:
                flags = down ? MouseXDown : MouseXUp;
                data = 1;
                break;
            case 5:
                flags = down ? MouseXDown : MouseXUp;
                data = 2;
                break;
            default:
                return;
        }

        if (down) _pressedRemoteMouseButtons.Add(button);
        else _pressedRemoteMouseButtons.Remove(button);

        mouse_event(flags, 0, 0, data, UIntPtr.Zero);
    }

    private void SetRemoteKey(ushort virtualKey, bool down)
    {
        if (virtualKey == 0 || virtualKey > 255)
            return;

        var key = (byte)virtualKey;
        var scanCode = (byte)(MapVirtualKey(virtualKey, 0) & 0xFF);
        var extended = IsExtendedKey(virtualKey) ? KeyExtendedFlag : 0;
        var flags = extended | (down ? 0u : KeyUpFlag);

        keybd_event(key, scanCode, flags, UIntPtr.Zero);
        if (down) _pressedRemoteKeys.Add(virtualKey);
        else _pressedRemoteKeys.Remove(virtualKey);
    }

    private static bool IsExtendedKey(ushort virtualKey)
    {
        return virtualKey is
            0xA3 or 0xA5 or // Right Ctrl / Right Alt
            0x5B or 0x5C or // Left / Right Windows
            0x21 or 0x22 or 0x23 or 0x24 or // Page Up / Page Down / End / Home
            0x25 or 0x26 or 0x27 or 0x28 or // Arrow keys
            0x2D or 0x2E or // Insert / Delete
            0x90 or 0x6F or // Num Lock / Divide
            0x2C;            // Print Screen
    }

    private void ResetRemoteInputState()
    {
        foreach (var key in _pressedRemoteKeys.ToArray())
            SetRemoteKey(key, false);

        foreach (var button in _pressedRemoteMouseButtons.ToArray())
            SetRemoteMouseButton(button, false);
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

                await WriteLineAsync(stream, "MIM_DESK_CONTROL_040", timeout.Token);
                var response = await ReadLineAsync(stream, timeout.Token);

                if (response == "MIM_DESK_REJECTED_040")
                {
                    AddLog("Пользователь удалённого компьютера отклонил запрос.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                if (response != "MIM_DESK_ACCEPTED_040")
                    throw new IOException("Удалённый компьютер вернул неожиданный ответ.");

                _controllerStream = stream;
                AddLog("Подключение разрешено. Получаем экран. Щёлкни по изображению, чтобы управлять удалённым ПК.");
                SetStatus("● ПРОСМОТР И УПРАВЛЕНИЕ", "#34D399");
                ScreenPlaceholder.Visibility = Visibility.Collapsed;
                ScreenImage.Visibility = Visibility.Visible;

                while (!token.IsCancellationRequested)
                {
                    var header = new byte[5];
                    await ReadExactlyAsync(stream, header, token);
                    if (header[0] != PacketVideo)
                        throw new IOException("Получен неизвестный тип видеопакета.");

                    var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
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
            _controllerStream = null;
            _outgoingClient = null;
            _controllerCts?.Dispose();
            _controllerCts = null;
            ConnectButton.IsEnabled = !_closing;
            StopButton.IsEnabled = _incomingClient != null;
            _pressedLocalMouseButtons.Clear();
            if (ScreenImage.IsMouseCaptured)
                ScreenImage.ReleaseMouseCapture();
            ScreenImage.Visibility = Visibility.Collapsed;
            ScreenImage.Source = null;
            ScreenPlaceholder.Visibility = Visibility.Visible;
            if (!_closing && _incomingClient == null && _listener != null)
                SetStatus("● Приём подключений активен", "#34D399");
            else if (!_closing && _incomingClient == null)
                SetStatus("● Не подключён", "#FBBF24");
        }
    }

    private bool TryGetNormalizedPosition(System.Windows.Point point, out int x, out int y, bool clampOutside = false)
    {
        x = 0;
        y = 0;
        if (ScreenImage.Source is not BitmapSource source ||
            ScreenImage.ActualWidth <= 0 || ScreenImage.ActualHeight <= 0)
            return false;

        var scale = Math.Min(ScreenImage.ActualWidth / source.PixelWidth,
                             ScreenImage.ActualHeight / source.PixelHeight);
        var renderedWidth = source.PixelWidth * scale;
        var renderedHeight = source.PixelHeight * scale;
        var offsetX = (ScreenImage.ActualWidth - renderedWidth) / 2.0;
        var offsetY = (ScreenImage.ActualHeight - renderedHeight) / 2.0;
        var localX = point.X - offsetX;
        var localY = point.Y - offsetY;

        if (!clampOutside &&
            (localX < 0 || localY < 0 || localX > renderedWidth || localY > renderedHeight))
            return false;

        localX = Math.Clamp(localX, 0, renderedWidth);
        localY = Math.Clamp(localY, 0, renderedHeight);
        x = (int)Math.Round(localX / renderedWidth * 65535.0);
        y = (int)Math.Round(localY / renderedHeight * 65535.0);
        return true;
    }

    private async void ScreenImage_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_controllerStream == null ||
            Environment.TickCount64 - _lastMouseMoveTick < MouseMoveIntervalMs)
            return;

        if (!TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y))
            return;

        _lastMouseMoveTick = Environment.TickCount64;
        await TrySendInputAsync(RemoteInputType.MouseMove, x, y);
    }

    private async void ScreenImage_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_controllerStream == null ||
            !TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y, true))
            return;

        var button = GetMouseButtonCode(e.ChangedButton);
        if (button == 0) return;

        ScreenImage.Focus();
        ScreenImage.CaptureMouse();
        e.Handled = true;
        _pressedLocalMouseButtons.Add(button);
        await TrySendInputAsync(RemoteInputType.MouseMove, x, y);
        await TrySendInputAsync(RemoteInputType.MouseDown, data: button);
    }

    private async void ScreenImage_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_controllerStream == null)
            return;

        var button = GetMouseButtonCode(e.ChangedButton);
        if (button == 0 || !_pressedLocalMouseButtons.Contains(button))
            return;

        if (TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y, true))
            await TrySendInputAsync(RemoteInputType.MouseMove, x, y);

        e.Handled = true;
        _pressedLocalMouseButtons.Remove(button);
        await TrySendInputAsync(RemoteInputType.MouseUp, data: button);

        if (_pressedLocalMouseButtons.Count == 0 && ScreenImage.IsMouseCaptured)
            ScreenImage.ReleaseMouseCapture();
    }

    private async void ScreenImage_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_controllerStream == null)
            return;

        if (TryGetNormalizedPosition(e.GetPosition(ScreenImage), out var x, out var y, true))
            await TrySendInputAsync(RemoteInputType.MouseMove, x, y);

        e.Handled = true;
        await TrySendInputAsync(RemoteInputType.MouseWheel, data: e.Delta);
    }

    private async void ScreenImage_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_controllerStream == null)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0 || virtualKey > 255)
            return;

        e.Handled = true;
        await TrySendInputAsync(RemoteInputType.KeyDown, key: (ushort)virtualKey);
    }

    private async void ScreenImage_PreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_controllerStream == null)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0 || virtualKey > 255)
            return;

        e.Handled = true;
        await TrySendInputAsync(RemoteInputType.KeyUp, key: (ushort)virtualKey);
    }

    private async Task TrySendInputAsync(RemoteInputType type, int x = 0, int y = 0,
                                         int data = 0, ushort key = 0)
    {
        try
        {
            await SendInputPacketAsync(type, x, y, data, key);
        }
        catch (OperationCanceledException) { }
        catch (IOException ex)
        {
            if (!_closing) AddLog($"Не удалось отправить команду управления: {ex.Message}");
        }
        catch (ObjectDisposedException) { }
    }

    private async Task SendInputPacketAsync(RemoteInputType type, int x, int y, int data, ushort key)
    {
        var stream = _controllerStream;
        var tokenSource = _controllerCts;
        if (stream == null || tokenSource == null || tokenSource.IsCancellationRequested)
            return;

        var token = tokenSource.Token;
        var payload = new byte[InputPayloadLength];
        payload[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(1, 4), x);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(5, 4), y);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(9, 4), data);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(13, 2), key);

        var header = new byte[5];
        header[0] = PacketInput;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);

        await _controllerWriteLock.WaitAsync(token);
        try
        {
            if (!ReferenceEquals(stream, _controllerStream) || token.IsCancellationRequested)
                return;

            await stream.WriteAsync(header, token);
            await stream.WriteAsync(payload, token);
        }
        finally
        {
            _controllerWriteLock.Release();
        }
    }

    private static int GetMouseButtonCode(MouseButton button)
    {
        return button switch
        {
            MouseButton.Left => 1,
            MouseButton.Right => 2,
            MouseButton.Middle => 3,
            MouseButton.XButton1 => 4,
            MouseButton.XButton2 => 5,
            _ => 0
        };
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

    private enum RemoteInputType : byte
    {
        MouseMove = 1,
        MouseDown = 2,
        MouseUp = 3,
        MouseWheel = 4,
        KeyDown = 5,
        KeyUp = 6
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);
}
