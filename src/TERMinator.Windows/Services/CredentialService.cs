using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TERMinator.Windows.Services;

/// <summary>
/// Stores credentials securely using Windows DPAPI.
/// Replaces Android Keystore from the Android version.
/// </summary>
public class CredentialService
{
    private readonly string _filePath;

    public CredentialService()
    {
        _filePath = Path.Combine(Models.AppSettings.GetAppDataDir(), "credentials.dat");
    }

    public void SavePassword(string connectionId, string password)
    {
        var credentials = LoadAll();
        credentials[connectionId] = password;
        SaveAll(credentials);
    }

    public string? GetPassword(string connectionId)
    {
        var credentials = LoadAll();
        return credentials.TryGetValue(connectionId, out var password) ? password : null;
    }

    public void DeletePassword(string connectionId)
    {
        var credentials = LoadAll();
        if (credentials.Remove(connectionId))
            SaveAll(credentials);
    }

    private Dictionary<string, string> LoadAll()
    {
        if (!File.Exists(_filePath))
            return new Dictionary<string, string>();

        try
        {
            var encrypted = File.ReadAllBytes(_filePath);
            var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(decrypted);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>();
        }
        catch
        {
            return new Dictionary<string, string>();
        }
    }

    private void SaveAll(Dictionary<string, string> credentials)
    {
        var json = JsonSerializer.Serialize(credentials);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var encrypted = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        var dir = Path.GetDirectoryName(_filePath);
        if (dir != null) Directory.CreateDirectory(dir);
        File.WriteAllBytes(_filePath, encrypted);
    }
}
