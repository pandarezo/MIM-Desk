using System.IO;
using System.Text;
using System.Text.Json;

namespace RemoteDesk;

internal sealed class TrustedDevice
{
    public string Name { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string PublicKeyPem { get; set; } = string.Empty;
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;

    public string DisplayText =>
        $"{Name}  ·  {Fingerprint}  ·  добавлен {AddedUtc.ToLocalTime():dd.MM.yyyy}";
}

internal sealed class TrustedDeviceStore
{
    private readonly string _filePath;
    private readonly object _sync = new();
    private List<TrustedDevice> _devices;

    public TrustedDeviceStore()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MIM Desk");
        Directory.CreateDirectory(folder);
        _filePath = Path.Combine(folder, "trusted-devices.json");
        _devices = Load();
    }

    public IReadOnlyList<TrustedDevice> Devices
    {
        get
        {
            lock (_sync) return _devices.ToArray();
        }
    }

    public TrustedDevice? Find(string fingerprint, string publicKeyPem)
    {
        lock (_sync)
        {
            return _devices.FirstOrDefault(x =>
                string.Equals(x.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.PublicKeyPem, publicKeyPem, StringComparison.Ordinal));
        }
    }

    public void Add(string name, string publicKeyPem, string fingerprint)
    {
        lock (_sync)
        {
            var existing = _devices.FirstOrDefault(x =>
                string.Equals(x.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Name = name;
                existing.PublicKeyPem = publicKeyPem;
            }
            else
            {
                _devices.Add(new TrustedDevice
                {
                    Name = name,
                    PublicKeyPem = publicKeyPem,
                    Fingerprint = fingerprint,
                    AddedUtc = DateTime.UtcNow
                });
            }
            Save();
        }
    }

    public bool Remove(string fingerprint)
    {
        lock (_sync)
        {
            var removed = _devices.RemoveAll(x =>
                string.Equals(x.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) Save();
            return removed;
        }
    }

    private List<TrustedDevice> Load()
    {
        if (!File.Exists(_filePath))
            return new List<TrustedDevice>();

        try
        {
            var json = File.ReadAllText(_filePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<TrustedDevice>>(json) ?? new List<TrustedDevice>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(
                $"Не удалось прочитать белый список устройств: {_filePath}. Файл не был сброшен автоматически.",
                ex);
        }
    }

    private void Save()
    {
        var json = JsonSerializer.Serialize(_devices, new JsonSerializerOptions { WriteIndented = true });
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, _filePath, true);
    }
}
