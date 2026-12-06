namespace Lockpaw;

internal static class AppLog
{
    public static void Write(string message)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lockpaw");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "lockpaw.log"), DateTimeOffset.Now.ToString("u") + " " + message + Environment.NewLine);
        }
        catch (IOException)
        {
            // Logging must not take the cover down with it.
        }
    }
}

internal static class AppPaths
{
    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lockpaw");

    public static string Settings => Path.Combine(Directory, "settings.json");

    public static string Secrets => Path.Combine(Directory, "relay.bin");

    public static string Marker =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lockpaw", "present");

    public static string Home()
    {
        var home = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrEmpty(home)) home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home;
    }

    public static string Exe() => Environment.ProcessPath ?? "";

    public static HookEnvironment Hooks() => new()
    {
        Home = Home(),
        ExePath = Exe(),
        MarkerPath = Marker,
        Variables = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(entry => entry.Key is string && entry.Value is string)
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase),
    };
}
