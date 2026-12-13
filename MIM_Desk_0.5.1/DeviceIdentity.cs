using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk;

internal sealed class DeviceIdentity
{
    private readonly string _privateKeyPem;

    private DeviceIdentity(string privateKeyPem, string publicKeyPem)
    {
        _privateKeyPem = privateKeyPem;
        PublicKeyPem = publicKeyPem;
    }

    public string PublicKeyPem { get; }

    public static DeviceIdentity LoadOrCreate()
    {
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MIM Desk");
        Directory.CreateDirectory(folder);
        var privateKeyPath = Path.Combine(folder, "device-private-key.pem");

        string privateKeyPem;
        if (File.Exists(privateKeyPath))
        {
            privateKeyPem = File.ReadAllText(privateKeyPath, Encoding.UTF8);
        }
        else
        {
            using var rsa = RSA.Create(3072);
            privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();
            try
            {
                using var file = new FileStream(privateKeyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(file, new UTF8Encoding(false));
                writer.Write(privateKeyPem);
                writer.Flush();
            }
            catch (IOException) when (File.Exists(privateKeyPath))
            {
                privateKeyPem = File.ReadAllText(privateKeyPath, Encoding.UTF8);
            }
        }

        using var key = RSA.Create();
        key.ImportFromPem(privateKeyPem);
        return new DeviceIdentity(privateKeyPem, key.ExportSubjectPublicKeyInfoPem());
    }

    public byte[] SignChallenge(byte[] challenge)
    {
        using var key = RSA.Create();
        key.ImportFromPem(_privateKeyPem);
        return key.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    public static bool VerifyChallenge(string publicKeyPem, byte[] challenge, byte[] signature)
    {
        try
        {
            using var key = RSA.Create();
            key.ImportFromPem(publicKeyPem);
            if (key.KeySize < 2048 || key.KeySize > 8192)
                return false;
            return key.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string GetFingerprint(string publicKeyPem)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(publicKeyPem));
        return Convert.ToHexString(bytes.AsSpan(0, 12));
    }
}
