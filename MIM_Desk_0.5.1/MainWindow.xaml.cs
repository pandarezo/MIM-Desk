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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private const byte PacketClipboard = 3;
    private const byte PacketFileStart = 4;
    private const byte PacketFileChunk = 5;
    private const byte PacketFileEnd = 6;
    private const int MaxClipboardBytes = 1024 * 1024;
    private const int FileChunkSize = 64 * 1024;
    private const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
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
    private NetworkStream? _incomingStream;
    private NetworkStream? _controllerStream;
    private readonly SemaphoreSlim _incomingWriteLock = new(1, 1);
    private readonly SemaphoreSlim _controllerWriteLock = new(1, 1);
    private readonly SemaphoreSlim _fileSendLock = new(1, 1);
    private string? _lastClipboardReceived;
    private readonly HashSet<ushort> _pressedRemoteKeys = new();
    private readonly HashSet<int> _pressedRemoteMouseButtons = new();
    private readonly HashSet<int> _pressedLocalMouseButtons = new();
    private readonly DeviceIdentity _deviceIdentity;
    private readonly TrustedDeviceStore _trustedDeviceStore;
    private long _lastMouseMoveTick;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        LocalIpText.Text = GetLocalIPv4() ?? "IP не найден";
        _deviceIdentity = DeviceIdentity.LoadOrCreate();
        _trustedDeviceStore = new TrustedDeviceStore();
        UpdateTrustedCount();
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

    private void TrustedDevices_Click(object sender, RoutedEventArgs e)
    {
        var window = new TrustedDevicesWindow(_trustedDeviceStore) { Owner = this };
        window.ShowDialog();
        UpdateTrustedCount();
    }

    private void UpdateTrustedCount()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(UpdateTrustedCount);
            return;
        }
        TrustedCountText.Text = $"Доверенных ПК: {_trustedDeviceStore.Devices.Count}";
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
                if (hello != "MIM_DESK_CONTROL_051")
                {
                    AddLog("Получен неизвестный запрос или несовместимая версия MIM Desk. Соединение закрыто.");
                    return;
                }

                // Подтверждаем подлинность устройства свежим одноразовым challenge.
                var challenge = RandomNumberGenerator.GetBytes(32);
                await WriteLineAsync(stream, "MIM_DESK_CHALLENGE_051", token);
                await WriteLineAsync(stream, Convert.ToBase64String(challenge), token);

                var publicKeyEncoded = await ReadLineAsync(stream, token, 12000);
                var deviceNameEncoded = await ReadLineAsync(stream, token, 2048);
                var signatureEncoded = await ReadLineAsync(stream, token, 4096);

                string publicKeyPem;
                string deviceName;
                byte[] signature;
                try
                {
                    publicKeyPem = Encoding.UTF8.GetString(Convert.FromBase64String(publicKeyEncoded));
                    deviceName = Encoding.UTF8.GetString(Convert.FromBase64String(deviceNameEncoded));
                    signature = Convert.FromBase64String(signatureEncoded);
                }
                catch (FormatException)
                {
                    AddLog("Запрос отклонён: неверный формат данных удостоверения устройства.");
                    await WriteLineAsync(stream, "MIM_DESK_REJECTED_051", token);
                    return;
                }

                if (publicKeyPem.Length > 8192 || deviceName.Length > 128 ||
                    !DeviceIdentity.VerifyChallenge(publicKeyPem, challenge, signature))
                {
                    AddLog("Запрос отклонён: не удалось подтвердить личность устройства.");
                    await WriteLineAsync(stream, "MIM_DESK_REJECTED_051", token);
                    return;
                }

                var fingerprint = DeviceIdentity.GetFingerprint(publicKeyPem);
                var trusted = _trustedDeviceStore.Find(fingerprint, publicKeyPem);
                var accepted = trusted != null;

                if (trusted != null)
                {
                    AddLog($"Доверенное устройство «{trusted.Name}» подключается автоматически ({fingerprint}).");
                }
                else
                {
                    var decision = ConnectionApprovalChoice.Deny;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        var approval = new ConnectionApprovalWindow(
                            deviceName,
                            client.Client.RemoteEndPoint?.ToString() ?? "неизвестный адрес",
                            fingerprint)
                        {
                            Owner = this
                        };
                        approval.ShowDialog();
                        decision = approval.Decision;
                    });

                    accepted = decision is ConnectionApprovalChoice.AllowOnce or ConnectionApprovalChoice.Trust;
                    if (decision == ConnectionApprovalChoice.Trust)
                    {
                        _trustedDeviceStore.Add(deviceName, publicKeyPem, fingerprint);
                        UpdateTrustedCount();
                        AddLog($"Устройство «{deviceName}» добавлено в белый список ({fingerprint}).");
                    }
                    else if (decision == ConnectionApprovalChoice.AllowOnce)
                    {
                        AddLog($"Одноразовое подключение разрешено для «{deviceName}». Устройство не сохранено.");
                    }
                }

                await WriteLineAsync(stream, accepted ? "MIM_DESK_ACCEPTED_051" : "MIM_DESK_REJECTED_051", token);
                if (!accepted)
                {
                    AddLog("Запрос отклонён пользователем.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                _incomingStream = stream;
                _lastClipboardReceived = null;
                UpdateTransferButtons();
                SetStatus("● АКТИВНО: УПРАВЛЕНИЕ И ОБМЕН ДАННЫМИ", "#34D399");
                AddLog("Подключение разрешено. Экран, управление, файлы и буфер обмена доступны.");

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                var videoTask = StreamScreenAsync(stream, _incomingWriteLock, sessionCts.Token);
                var packetTask = ReceivePeerPacketsAsync(stream, sessionCts.Token);
                var clipboardTask = ClipboardSyncLoopAsync(stream, _incomingWriteLock, sessionCts.Token);

                try
                {
                    await Task.WhenAny(videoTask, packetTask, clipboardTask);
                    sessionCts.Cancel();
                    await Task.WhenAll(videoTask, packetTask, clipboardTask);
                }
                finally
                {
                    sessionCts.Cancel();
                    _incomingStream = null;
                    UpdateTransferButtons();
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
            _incomingStream = null;
            UpdateTransferButtons();
            ResetRemoteInputState();
            if (!_closing && !token.IsCancellationRequested)
            {
                StopButton.IsEnabled = _outgoingClient != null;
                SetStatus("● Приём подключений активен", "#34D399");
            }
        }
    }

    private async Task StreamScreenAsync(NetworkStream stream, SemaphoreSlim writeLock, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            var frame = await Task.Run(CaptureScreenJpeg, token);
            await WritePacketAsync(stream, writeLock, PacketVideo, frame, token);
            await Task.Delay(160, token);
        }
    }

    private async Task ReceivePeerPacketsAsync(NetworkStream stream, CancellationToken token)
    {
        using var incomingFile = new IncomingFileState();
        while (!token.IsCancellationRequested)
        {
            var header = new byte[5];
            await ReadExactlyAsync(stream, header, token);
            var packetType = header[0];
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
            var maxLength = packetType switch
            {
                PacketInput => InputPayloadLength,
                PacketClipboard => MaxClipboardBytes,
                PacketFileStart => 4096,
                PacketFileChunk => FileChunkSize,
                PacketFileEnd => 0,
                _ => -1
            };
            if (length < 0 || maxLength < 0 || length > maxLength ||
                packetType == PacketInput && length != InputPayloadLength)
                throw new IOException("Некорректный тип или размер входящего пакета.");

            var payload = new byte[length];
            if (length > 0) await ReadExactlyAsync(stream, payload, token);

            if (packetType == PacketInput)
            {
                if (length != InputPayloadLength)
                    throw new IOException("Некорректная команда управления.");
                ApplyRemoteInput(payload);
            }
            else
            {
                await ProcessDataPacketAsync(packetType, payload, incomingFile, token);
            }
        }
    }

    private void ApplyRemoteInput(byte[] payload)
    {
        if (payload.Length != InputPayloadLength)
            throw new IOException("Некорректная команда управления.");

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
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 55L);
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

                await WriteLineAsync(stream, "MIM_DESK_CONTROL_051", timeout.Token);
                var challengeMarker = await ReadLineAsync(stream, timeout.Token);
                if (challengeMarker != "MIM_DESK_CHALLENGE_051")
                    throw new IOException("Удалённый компьютер не начал проверку доверенного устройства.");

                var challengeText = await ReadLineAsync(stream, timeout.Token, 256);
                byte[] challenge;
                try { challenge = Convert.FromBase64String(challengeText); }
                catch (FormatException) { throw new IOException("Получен неверный запрос проверки устройства."); }
                if (challenge.Length != 32)
                    throw new IOException("Неверная длина запроса проверки устройства.");

                var publicKey = Encoding.UTF8.GetBytes(_deviceIdentity.PublicKeyPem);
                var deviceName = Encoding.UTF8.GetBytes(Environment.MachineName);
                var signature = _deviceIdentity.SignChallenge(challenge);

                await WriteLineAsync(stream, Convert.ToBase64String(publicKey), timeout.Token);
                await WriteLineAsync(stream, Convert.ToBase64String(deviceName), timeout.Token);
                await WriteLineAsync(stream, Convert.ToBase64String(signature), timeout.Token);

                var response = await ReadLineAsync(stream, timeout.Token);
                if (response == "MIM_DESK_REJECTED_051")
                {
                    AddLog("Подключение не разрешено. Возможно, устройство не добавлено в белый список.");
                    SetStatus("● Запрос отклонён", "#FBBF24");
                    return;
                }

                if (response != "MIM_DESK_ACCEPTED_051")
                    throw new IOException("Удалённый компьютер вернул неожиданный ответ.");

                _controllerStream = stream;
                _lastClipboardReceived = null;
                UpdateTransferButtons();
                AddLog("Подключение разрешено. Доступны экран, управление, передача файлов и буфер обмена.");
                SetStatus("● ПРОСМОТР И УПРАВЛЕНИЕ", "#34D399");
                ScreenPlaceholder.Visibility = Visibility.Collapsed;
                ScreenImage.Visibility = Visibility.Visible;

                var clipboardTask = ClipboardSyncLoopAsync(stream, _controllerWriteLock, token);
                try
                {
                    await ReceiveControllerPacketsAsync(stream, token);
                }
                finally
                {
                    try { _controllerCts?.Cancel(); } catch { }
                    try { await clipboardTask; } catch (OperationCanceledException) { }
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
            UpdateTransferButtons();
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

        if (!ReferenceEquals(stream, _controllerStream) || token.IsCancellationRequested)
            return;

        await WritePacketAsync(stream, _controllerWriteLock, PacketInput, payload, token);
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

    private async Task ReceiveControllerPacketsAsync(NetworkStream stream, CancellationToken token)
    {
        using var incomingFile = new IncomingFileState();
        while (!token.IsCancellationRequested)
        {
            var header = new byte[5];
            await ReadExactlyAsync(stream, header, token);
            var packetType = header[0];
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));

            var maxLength = packetType switch
            {
                PacketVideo => MaxFrameBytes,
                PacketClipboard => MaxClipboardBytes,
                PacketFileStart => 4096,
                PacketFileChunk => FileChunkSize,
                PacketFileEnd => 0,
                _ => -1
            };
            if (length < 0 || maxLength < 0 || length > maxLength ||
                packetType == PacketVideo && length == 0 || packetType == PacketInput)
                throw new IOException("Некорректный тип или размер входящего пакета.");

            var payload = new byte[length];
            if (length > 0) await ReadExactlyAsync(stream, payload, token);

            if (packetType == PacketVideo)
            {
                var bitmap = new BitmapImage();
                using (var memory = new MemoryStream(payload))
                {
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = memory;
                    bitmap.EndInit();
                    bitmap.Freeze();
                }

                await Dispatcher.InvokeAsync(() => ScreenImage.Source = bitmap);
            }
            else
            {
                await ProcessDataPacketAsync(packetType, payload, incomingFile, token);
            }
        }
    }

    private async Task ProcessDataPacketAsync(byte packetType, byte[] payload,
                                               IncomingFileState incomingFile,
                                               CancellationToken token)
    {
        switch (packetType)
        {
            case PacketClipboard:
            {
                var text = Encoding.UTF8.GetString(payload);
                await Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!System.Windows.Clipboard.ContainsText() ||
                            System.Windows.Clipboard.GetText() != text)
                            System.Windows.Clipboard.SetText(text);
                        _lastClipboardReceived = text;
                    }
                    catch (Exception ex)
                    {
                        AddLog($"Не удалось обновить буфер обмена: {ex.Message}");
                    }
                });
                break;
            }
            case PacketFileStart:
            {
                if (incomingFile.Stream != null)
                    throw new IOException("Получено начало нового файла до завершения предыдущего.");

                var metadata = JsonSerializer.Deserialize<FileTransferMetadata>(payload)
                               ?? throw new IOException("Некорректные данные файла.");
                if (metadata.Length < 0 || metadata.Length > MaxFileBytes)
                    throw new IOException("Размер файла превышает допустимый предел 2 ГБ.");

                var safeName = SanitizeFileName(metadata.Name);
                var folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads", "MIM Desk Received");
                Directory.CreateDirectory(folder);

                var finalPath = GetUniqueFilePath(folder, safeName);
                var tempPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".part";
                incomingFile.Begin(tempPath, finalPath, metadata.Length);
                AddLog($"Принимается файл: {safeName} ({FormatBytes(metadata.Length)}).");
                break;
            }
            case PacketFileChunk:
            {
                if (incomingFile.Stream == null)
                    throw new IOException("Получены данные файла без заголовка.");
                if (incomingFile.Received + payload.Length > incomingFile.Expected)
                    throw new IOException("Размер полученного файла превышает заявленный.");

                await incomingFile.Stream.WriteAsync(payload, token);
                incomingFile.Received += payload.Length;
                break;
            }
            case PacketFileEnd:
            {
                if (incomingFile.Stream == null)
                    throw new IOException("Получен маркер завершения без активного файла.");
                if (incomingFile.Received != incomingFile.Expected)
                    throw new IOException("Файл получен не полностью.");

                await incomingFile.CompleteAsync(token);
                AddLog($"Файл сохранён: {incomingFile.FinalPath}");
                incomingFile.ClearCompleted();
                break;
            }
            default:
                throw new IOException("Неизвестный тип пакета.");
        }
    }

    private async Task ClipboardSyncLoopAsync(NetworkStream stream, SemaphoreSlim writeLock,
                                               CancellationToken token)
    {
        string? lastSent = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var enabled = await Dispatcher.InvokeAsync(() => ClipboardSyncCheckBox.IsChecked == true);
                if (enabled)
                {
                    var current = await Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            return System.Windows.Clipboard.ContainsText()
                                ? System.Windows.Clipboard.GetText()
                                : null;
                        }
                        catch { return null; }
                    });

                    if (current != null &&
                        Encoding.UTF8.GetByteCount(current) <= MaxClipboardBytes &&
                        current != lastSent &&
                        current != _lastClipboardReceived)
                    {
                        var bytes = Encoding.UTF8.GetBytes(current);
                        await WritePacketAsync(stream, writeLock, PacketClipboard, bytes, token);
                        lastSent = current;
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (IOException ex)
            {
                if (!token.IsCancellationRequested) AddLog($"Синхронизация буфера остановлена: {ex.Message}");
                break;
            }
            catch (ObjectDisposedException) { break; }

            await Task.Delay(500, token);
        }
    }

    private async void SendClipboard_Click(object sender, RoutedEventArgs e)
    {
        string? text;
        try
        {
            text = System.Windows.Clipboard.ContainsText()
                ? System.Windows.Clipboard.GetText()
                : null;
        }
        catch (Exception ex)
        {
            AddLog($"Не удалось прочитать буфер обмена: {ex.Message}");
            return;
        }

        if (text == null)
        {
            AddLog("В буфере обмена нет текста для отправки.");
            return;
        }

        if (Encoding.UTF8.GetByteCount(text) > MaxClipboardBytes)
        {
            AddLog("Текст слишком большой для передачи через буфер обмена (лимит 1 МБ).");
            return;
        }

        try
        {
            await SendDataPacketToActivePeerAsync(PacketClipboard, Encoding.UTF8.GetBytes(text));
            AddLog("Текст буфера обмена отправлен на удалённый компьютер.");
        }
        catch (Exception ex)
        {
            AddLog($"Не удалось отправить буфер обмена: {ex.Message}");
        }
    }

    private async void SendFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выбери файл для передачи на удалённый компьютер",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            await _fileSendLock.WaitAsync();
            try
            {
                var stream = GetActivePeerStream(out var writeLock);
                if (stream == null || writeLock == null)
                    throw new IOException("Нет активного удалённого сеанса.");

                var info = new FileInfo(dialog.FileName);
                if (info.Length > MaxFileBytes)
                    throw new IOException("Размер файла превышает допустимый предел 2 ГБ.");

                var metadata = new FileTransferMetadata
                {
                    Name = Path.GetFileName(dialog.FileName),
                    Length = info.Length
                };
                var start = JsonSerializer.SerializeToUtf8Bytes(metadata);
                await WritePacketAsync(stream, writeLock, PacketFileStart, start, CancellationToken.None);

                await using var file = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read,
                                                      FileShare.Read, FileChunkSize, FileOptions.Asynchronous);
                var buffer = new byte[FileChunkSize];
                long sent = 0;
                var nextReport = 25;

                int read;
                while ((read = await file.ReadAsync(buffer)) > 0)
                {
                    var chunk = buffer.AsSpan(0, read).ToArray();
                    await WritePacketAsync(stream, writeLock, PacketFileChunk, chunk, CancellationToken.None);
                    sent += read;

                    var percent = info.Length == 0 ? 100 : (int)(sent * 100 / info.Length);
                    if (percent >= nextReport)
                    {
                        AddLog($"Передача файла {metadata.Name}: {percent}%.");
                        nextReport += 25;
                    }
                }

                await WritePacketAsync(stream, writeLock, PacketFileEnd, Array.Empty<byte>(), CancellationToken.None);
                AddLog($"Файл отправлен: {metadata.Name} ({FormatBytes(info.Length)}).");
            }
            finally
            {
                _fileSendLock.Release();
            }
        }
        catch (Exception ex)
        {
            AddLog($"Ошибка передачи файла: {ex.Message}");
        }
    }

    private NetworkStream? GetActivePeerStream(out SemaphoreSlim? writeLock)
    {
        if (_controllerStream != null)
        {
            writeLock = _controllerWriteLock;
            return _controllerStream;
        }
        if (_incomingStream != null)
        {
            writeLock = _incomingWriteLock;
            return _incomingStream;
        }

        writeLock = null;
        return null;
    }

    private async Task SendDataPacketToActivePeerAsync(byte packetType, byte[] payload)
    {
        var stream = GetActivePeerStream(out var writeLock);
        if (stream == null || writeLock == null)
            throw new IOException("Нет активного удалённого сеанса.");

        var cts = _controllerStream != null ? _controllerCts : _listenerCts;
        await WritePacketAsync(stream, writeLock, packetType, payload,
                               cts?.Token ?? CancellationToken.None);
    }

    private async Task WritePacketAsync(NetworkStream stream, SemaphoreSlim writeLock,
                                        byte packetType, byte[] payload, CancellationToken token)
    {
        var header = new byte[5];
        header[0] = packetType;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), payload.Length);

        await writeLock.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            await stream.WriteAsync(header, token);
            if (payload.Length > 0)
                await stream.WriteAsync(payload, token);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private static string SanitizeFileName(string name)
    {
        var safe = Path.GetFileName(name ?? string.Empty);
        foreach (var invalid in Path.GetInvalidFileNameChars())
            safe = safe.Replace(invalid, '_');
        safe = safe.Trim().Trim('.');
        return string.IsNullOrWhiteSpace(safe) ? "received_file" : safe;
    }

    private static string GetUniqueFilePath(string folder, string fileName)
    {
        var path = Path.Combine(folder, fileName);
        if (!File.Exists(path)) return path;

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var index = 1;
        do
        {
            path = Path.Combine(folder, $"{name} ({index++}){extension}");
        } while (File.Exists(path));
        return path;
    }

    private static string FormatBytes(long bytes)
    {
        return bytes >= 1024L * 1024
            ? $"{bytes / 1024d / 1024d:0.0} МБ"
            : $"{Math.Max(1, bytes) / 1024d:0.0} КБ";
    }

    private void UpdateTransferButtons()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(UpdateTransferButtons);
            return;
        }

        var connected = _incomingStream != null || _controllerStream != null;
        SendFileButton.IsEnabled = connected;
        SendClipboardButton.IsEnabled = connected;
    }

    private sealed class FileTransferMetadata
    {
        public string Name { get; set; } = string.Empty;
        public long Length { get; set; }
    }

    private sealed class IncomingFileState : IDisposable
    {
        public FileStream? Stream { get; private set; }
        public string? TempPath { get; private set; }
        public string? FinalPath { get; private set; }
        public long Expected { get; private set; }
        public long Received { get; set; }

        public void Begin(string tempPath, string finalPath, long expected)
        {
            TempPath = tempPath;
            FinalPath = finalPath;
            Expected = expected;
            Received = 0;
            Stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                    FileChunkSize, FileOptions.Asynchronous);
        }

        public async Task CompleteAsync(CancellationToken token)
        {
            if (Stream == null || TempPath == null || FinalPath == null)
                throw new InvalidOperationException("Нет активного файла.");

            await Stream.FlushAsync(token);
            await Stream.DisposeAsync();
            Stream = null;
            File.Move(TempPath, FinalPath);
        }

        public void ClearCompleted()
        {
            TempPath = null;
            FinalPath = null;
            Expected = 0;
            Received = 0;
        }

        public void Dispose()
        {
            try { Stream?.Dispose(); } catch { }
            Stream = null;
            if (TempPath != null)
            {
                try { File.Delete(TempPath); } catch { }
            }
            TempPath = null;
            FinalPath = null;
        }
    }

    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken token, int maxLength = 256)
    {
        var bytes = new List<byte>(Math.Min(64, maxLength));
        var one = new byte[1];
        while (bytes.Count < maxLength)
        {
            var read = await stream.ReadAsync(one, token);
            if (read == 0) throw new EndOfStreamException("Удалённый компьютер закрыл соединение.");
            if (one[0] == (byte)'\n') break;
            if (one[0] != (byte)'\r') bytes.Add(one[0]);
        }
        if (bytes.Count >= maxLength) throw new IOException("Слишком длинная служебная команда.");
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
