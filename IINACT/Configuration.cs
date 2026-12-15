using Dalamud.Configuration;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace IINACT;

[Serializable]
public class Configuration : IPluginConfiguration
{
    [JsonIgnore]
    public string DefaultLogFilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "IINACT");
    private string? logFilePath;

    [JsonIgnore]
    private IDalamudPluginInterface? PluginInterface { get; set; }

    public int ParseFilterMode { get; set; }

    public bool DisableDamageShield { get; set; }

    public bool DisableCombinePets { get; set; }

    public bool DisablePvp { get; set; }

    public bool LogChatMessages { get; set; } = true;

    public bool AutoDeleteNetworkLogs { get; set; }

    public int NetworkLogRetentionDays { get; set; } = 30;
    
    public bool SimulateIndividualDoTCrits { get; set; }

    public bool ShowRealDoTTicks { get; set; }

    public bool ShowDebug { get; set; }

    public string LogFilePath
    {
        get => Directory.Exists(logFilePath) ? logFilePath : DefaultLogFilePath;
        set => logFilePath = value;
    }

    public bool WriteLogFile
    {
        get => Advanced_Combat_Tracker.ActGlobals.oFormActMain.WriteLogFile;
        set => Advanced_Combat_Tracker.ActGlobals.oFormActMain.WriteLogFile = value;
    }

    public bool DisableWritingPvpLogFile
    {
        get => Advanced_Combat_Tracker.ActGlobals.oFormActMain.DisableWritingPvpLogFile;
        set => Advanced_Combat_Tracker.ActGlobals.oFormActMain.DisableWritingPvpLogFile = value;
    }

    public string PlayerCharacterName
    {
        get => Advanced_Combat_Tracker.ActGlobals.charName;
        set => Advanced_Combat_Tracker.ActGlobals.charName = string.IsNullOrEmpty(value) ? "YOU" : value;
    }

    public int Version { get; set; } = 1;
    
    public string? SelectedOverlay { get; set; }

    private string googleTtsLanguage = "en";

    // The settings window edits this in place, so a null in the config file must not get through.
    public string GoogleTtsLanguage
    {
        get => googleTtsLanguage;
        set => googleTtsLanguage = value ?? "en";
    }
    
    public bool ForceGoogleTts { get; set; }

    // Off: when SAPI can't start, stay silent instead of sending the text to Google.
    public bool GoogleTtsFallback { get; set; }

    public int TtsPlaybackDevice { get; set; } = -1;

    // Off: the watchdog only logs; on: it also restarts parser threads that have exited.
    public bool ParserWatchdogAutoRecover { get; set; }

    public void Initialize(IDalamudPluginInterface pluginInterface)
    {
        PluginInterface = pluginInterface;
    }

    public void Save()
    {
        PluginInterface?.SavePluginConfig(this);
    }
}
