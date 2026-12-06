using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lockpaw;

internal sealed class RelaySecrets
{
    public string NtfyTopic { get; set; } = "";
    public string NtfyToken { get; set; } = "";
    public string PushoverUser { get; set; } = "";
    public string PushoverToken { get; set; } = "";
    public string WebhookUrl { get; set; } = "";
}

internal static class SecretStore
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static RelaySecrets Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new RelaySecrets();
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<RelaySecrets>(plain, Options) ?? new RelaySecrets();
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException)
        {
            return new RelaySecrets();
        }
    }

    public static void Save(string path, RelaySecrets secrets)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets, Options);
        var blob = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, blob);
    }
}

internal sealed class PingServer : IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private Task? _loop;

    public void Start(Action<Dictionary<string, string>> onPing)
    {
        _loop = Task.Run(() => Listen(onPing, _cancel.Token));
    }

    public void Dispose()
    {
        _cancel.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        _cancel.Dispose();
    }

    private static async Task Listen(Action<Dictionary<string, string>> onPing, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(CliRunner.PipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cancel);
                using var body = new MemoryStream();
                await server.CopyToAsync(body, cancel);
                var info = body.Length == 0
                    ? new Dictionary<string, string>()
                    : JsonSerializer.Deserialize<Dictionary<string, string>>(body.ToArray()) ?? new Dictionary<string, string>();
                onPing(info);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Write("ping pipe: " + ex.Message);
                try { await Task.Delay(100, cancel); } catch (OperationCanceledException) { break; }
            }
        }
    }
}

internal static class PresenceFile
{
    public static void Update(bool present)
    {
        try
        {
            var path = AppPaths.Marker;
            if (present)
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(path, "");
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            AppLog.Write("presence: " + ex.Message);
        }
    }
}

internal static class LoginStartup
{
    private const string ValueName = "Lockpaw";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void Apply(bool enabled, string exePath)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && !string.IsNullOrEmpty(exePath)) key.SetValue(ValueName, "\"" + exePath + "\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
