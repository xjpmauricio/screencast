using System.IO;
using System.Text.Json;

namespace ScreenCast;

public sealed class AppSettings
{
    public int MonitorIndex { get; set; }
    public int TvResolutionIndex { get; set; } // 0 = 1080p, 1 = 720p
    public int Fps { get; set; } = 30;
    public int QualityLevel { get; set; } = 2; // 0 = leve … 4 = máxima
    public bool Audio { get; set; } = true;
    public bool ShowCursor { get; set; } = true;
    public bool KeepAwake { get; set; } = true;
    public int BrowserPort { get; set; } = 8765;
    public int LastTab { get; set; } // 0 = dispositivos, 1 = browser
    public string? LastDeviceUdn { get; set; }
    /// <summary>Autorizações da API remota das TVs Samsung (UDN → token), para não voltar a pedir "Permitir".</summary>
    public Dictionary<string, string> SamsungTokens { get; set; } = new();

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenCast", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* ficheiro corrompido → valores por omissão */ }
        return new AppSettings();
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
}
