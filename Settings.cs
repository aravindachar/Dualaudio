using System.Text.Json;
using System.Text.Json.Serialization;

namespace DualAudio;

/// <summary>Live, per-output settings. The UI changes these while audio is running.</summary>
public sealed class SinkSettings
{
    [JsonPropertyName("Id")] public string DeviceId { get; set; }
    public string Name { get; set; }
    public bool Enabled { get; set; }

    volatile int delayMs = 200;
    public int DelayMs { get => delayMs; set => delayMs = value; }

    volatile float volume = 1f;
    public float Volume { get => volume; set => volume = value; }
}

public sealed class AppSettings
{
    /// <summary>Empty means "follow the Windows default output".</summary>
    public string SourceId { get; set; } = "";

    /// <summary>Start mirroring as soon as the app opens.</summary>
    public bool AutoStart { get; set; } = true;

    public List<SinkSettings> Targets { get; set; } = new();

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DualAudio", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* a bad settings file just means defaults */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public SinkSettings For(string deviceId, string name)
    {
        var s = Targets.FirstOrDefault(t => t.DeviceId == deviceId);
        if (s == null) Targets.Add(s = new SinkSettings { DeviceId = deviceId });
        s.Name = name;
        return s;
    }
}
