using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Windowing;
using FFXIV_ACT_Plugin.Config;
using RainbowMage.OverlayPlugin;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using NAudio.Wave;
using RainbowMage.OverlayPlugin.EventSources;

namespace IINACT.Windows;

public class MainWindow : Window, IDisposable
{
    private Plugin Plugin { get; }

    private int selectedOverlayIndex;

    private const string GoogleTtsFallbackTooltip =
        "Turning this on sends the text to be spoken to Google (translate.google.com) to synthesize the voice.\n" +
        "Only used when Windows' built-in speech (SAPI) can't start, e.g. under Wine.\n" +
        "When off, IINACT stays silent in that case.";

    private const string AutoRecoverLabel = "Restart parser threads that have stopped";

    private const string AutoRecoverTooltip =
        "IINACT always checks the parser once a second and writes what it finds to the Dalamud log.\n" +
        "When this is on and one of the parser's worker threads has stopped, IINACT starts it again and says so in chat.\n" +
        "A thread that is stuck but still running is never restarted: disable and re-enable IINACT in the plugin installer instead.";

    private const string AllowedSitesTooltip =
        "Only the overlay websites listed here can connect to IINACT and read combat data.\n" +
        "Programs and localhost pages on this PC can always connect; overlay files saved on this PC have their own option below.\n" +
        "After adding a site, refresh the overlay. Removing a site takes effect the next time it connects.";

    private const string LocalFileOverlaysTooltip =
        "Turn this on if you use an overlay saved as a web page file on this PC, e.g. an address starting with file:/// in Crossingway or a browser.\n" +
        "Overlays opened from a website, and programs that connect to IINACT, don't need it. Leave it off if you are not sure.\n" +
        "Local files in newer OBS versions show up in the website list as \"absolute\" instead: click Add there.\n" +
        "After turning it on, refresh the overlay. Turning it off takes effect the next time the overlay connects.";

    private string newOverlaySite = "";
    private bool newOverlaySiteInvalid;

    public MainWindow(Plugin plugin) : base($"IINACT v{plugin.Version}")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(307, 207),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        Plugin = plugin;
    }

    public IPluginConfig? OverlayPluginConfig { get; set; }
    public BuiltinEventConfig? OverlayPluginEventConfig { get; set; }
    public IReadOnlyList<RainbowMage.OverlayPlugin.IOverlayTemplate>? OverlayPresets { get; set; }
    private string[]? OverlayNames => OverlayPresets?.Select(x => x.Name).ToArray();
    public RainbowMage.OverlayPlugin.WebSocket.ServerController? Server { get; set; }

    public RainbowMage.OverlayPlugin.WebSocket.OverlayOriginPolicy? OverlayOrigins { get; set; }

    public void Dispose() { }

    public override void Draw()
    {
        using var bar = ImRaii.TabBar("settingsTabs");
        if (!bar) return;

        DrawMainWindow();
        DrawParseSettings();
        DrawTtsSettings();
        DrawWebSocketSettings();
    }

    private void DrawMainWindow()
    {
        // ###id keeps the ImGui tab identity stable across languages, so the tab bar's
        // remembered selection survives translation.
        using var tab = ImRaii.TabItem("Status".Loc() + "###Status");
        if (!tab) return;

        ImGui.Spacing();
        ImGui.TextColored(ImGuiColors.DalamudGrey, "OverlayPlugin Status:".Loc());
        ImGuiHelpers.ScaledRelativeSameLine(155);
        ImGui.Text(Plugin.OverlayPluginStatus);
        ImGui.TextColored(ImGuiColors.DalamudGrey, "Parser health:".Loc());
        ImGuiHelpers.ScaledRelativeSameLine(155);
        var watchdog = Plugin.ParserWatchdog;
        if (watchdog.WarmingUp)
            ImGui.TextColored(ImGuiColors.DalamudGrey, "Starting up".Loc());
        else if (watchdog.Current == StallKind.None)
            ImGui.Text(ParserWatchdog.UiName(StallKind.None).Loc());
        else
            ImGui.TextColored(ImGuiColors.DalamudYellow, ParserWatchdog.UiName(watchdog.Current).Loc());
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextColored(ImGuiColors.DalamudGrey, "Overlay URI generator:".Loc());

        var comboWidth = ImGui.GetWindowWidth() * 0.8f;
        
        var selectedIndexOverlayName = OverlayNames?[selectedOverlayIndex] ?? "";
        var selectedOverlayName = Plugin.Configuration.SelectedOverlay ?? selectedIndexOverlayName;
        if (selectedOverlayName != selectedIndexOverlayName)
            for (var i = 0; i < OverlayNames?.Length; i++)
                if (OverlayNames?[i] == selectedOverlayName) 
                    selectedOverlayIndex = i;
        
        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo("Overlay".Loc() + "###Overlay", selectedOverlayName))
        {
            for (var i = 0; i < OverlayNames?.Length; i++)
            {
                var currentOverlayName = OverlayNames?[i] ?? "";
                if (ImGui.Selectable(currentOverlayName, currentOverlayName == selectedOverlayName))
                {
                    selectedOverlayIndex = i;
                    Plugin.Configuration.SelectedOverlay = currentOverlayName;
                    Plugin.Configuration.Save();
                }
            }

            ImGui.EndCombo();
        }

        var selectedOverlay = OverlayPresets?[selectedOverlayIndex];
        Uri.TryCreate($"ws://{Server?.ClientAddress}:{Server?.Port}/ws", UriKind.Absolute, out var webSocketServer);
        var overlayUri = selectedOverlay?.ToOverlayUri(webSocketServer);
        var overlayUriString = overlayUri?.ToString() ?? "<Error generating URI>".Loc();

        // "URI" left untranslated on purpose: it labels the raw address the user copies out.
        ImGui.SetNextItemWidth(comboWidth);
        ImGui.InputText("URI", ref overlayUriString, 1000, ImGuiInputTextFlags.ReadOnly);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        var serverStatus = Server is null ? "Initializing...".Loc() : "Stopped".Loc();

        if (Server?.Running ?? false)
            serverStatus = "Listening on ??:??".Loc(Server?.Address, Server?.Port);

        if (Server?.Failed ?? false)
        {
            // LastException.Message is a raw .NET/socket message - left as-is.
            serverStatus = Server.LastException?.Message ?? "Failed".Loc();
            if (Server.LastException is SocketException { ErrorCode: 10048 })
                serverStatus = "Port ?? is already in use".Loc(Server?.Port);
        }

        ImGui.TextColored(ImGuiColors.DalamudGrey, "WebSocket Server:".Loc());
        ImGuiHelpers.ScaledRelativeSameLine(155);
        ImGui.Text(serverStatus);
        ImGui.GetWindowDpiScale();

        if (Server?.Running ?? false)
        {
            if (ImGui.Button("Stop".Loc() + "###Stop"))
                Server.Stop();

            ImGui.SameLine();

            if (ImGui.Button("Restart".Loc() + "###Restart"))
                Server.Restart();
        }
        else if (Server is not null)
        {
            if (ImGui.Button("Start".Loc() + "###Start"))
                Server.Start();
        }
    }

     private void DrawParseSettings()
    {
        using var tab = ImRaii.TabItem("Parser".Loc() + "###Parser");
        if (!tab) return;

        ImGui.Spacing();
        var elementWidth = ImGui.GetWindowWidth() - (150 * ImGuiHelpers.GlobalScale);
        var logFilePath = Plugin.Configuration.LogFilePath;
        ImGui.SetNextItemWidth(elementWidth);
        ImGui.InputText("Log File Path".Loc() + "###Log File Path", ref logFilePath, 200, ImGuiInputTextFlags.ReadOnly);
        ImGui.SameLine();
        if (ImGuiComponents.DisabledButton(FontAwesomeIcon.Folder))
        {
            Plugin.FileDialogManager.OpenFolderDialog("Pick a folder to save logs to".Loc(), (success, path) =>
            {
                if (!success) return;
                Plugin.Configuration.LogFilePath = path;
                Plugin.Configuration.Save();
            }, Plugin.Configuration.LogFilePath);
        }
        ImGui.Spacing();
        ImGui.SetNextItemWidth(elementWidth);
        // The combo's *items* are Enum.GetName values from FFXIV_ACT_Plugin.Config -
        // identifiers coming out of a third-party assembly, so they stay English.
        if (ImGui.BeginCombo("Parse Filter".Loc() + "###Parse Filter",
                             Enum.GetName(typeof(ParseFilterMode), Plugin.Configuration.ParseFilterMode)))
        {
            foreach (var filter in Enum.GetValues<ParseFilterMode>())
                if (ImGui.Selectable(Enum.GetName(typeof(ParseFilterMode), filter),
                                     (ParseFilterMode)Plugin.Configuration.ParseFilterMode == filter))
                {
                    Plugin.Configuration.ParseFilterMode = (int)filter;
                    Plugin.Configuration.Save();
                }

            ImGui.EndCombo();
        }

        ImGui.Spacing();
        
        var writeLogFile = Plugin.Configuration.WriteLogFile;
        if (ImGui.Checkbox("Write out network log file".Loc() + "###Write out network log file", ref writeLogFile))
        {
            Plugin.Configuration.WriteLogFile = writeLogFile;
            Plugin.Configuration.Save();
        }

        var disablePvp = Plugin.Configuration.DisablePvp;
        if (ImGui.Checkbox("Disable writing out network log file in PvP".Loc() + "###Disable writing out network log file in PvP", ref disablePvp))
        {
            if (Plugin.ClientState.IsPvP && disablePvp) Plugin.Configuration.DisableWritingPvpLogFile = true;

            Plugin.Configuration.DisablePvp = disablePvp;
            Plugin.Configuration.Save();
        }

        var logChatMessages = Plugin.Configuration.LogChatMessages;
        if (ImGui.Checkbox("Include chat and echo messages in log files".Loc() + "###Include chat and echo messages in log files", ref logChatMessages))
        {
            Plugin.Configuration.LogChatMessages = logChatMessages;
            Plugin.SetChatMessageLoggingEnabled(logChatMessages);
            Plugin.Configuration.Save();
        }

        var autoDeleteNetworkLogs = Plugin.Configuration.AutoDeleteNetworkLogs;
        if (ImGui.Checkbox("Automatically delete old network log files".Loc() + "###Automatically delete old network log files", ref autoDeleteNetworkLogs))
        {
            Plugin.Configuration.AutoDeleteNetworkLogs = autoDeleteNetworkLogs;
            Plugin.Configuration.Save();
        }

        if (autoDeleteNetworkLogs)
        {
            var networkLogRetentionDays = Plugin.Configuration.NetworkLogRetentionDays;
            ImGui.Text("Delete logs older than".Loc());
            ImGui.SameLine();
            ImGui.SetNextItemWidth(30 * ImGuiHelpers.GlobalScale);
            if (ImGui.InputInt("days".Loc() + "###days", ref networkLogRetentionDays))
            {
                Plugin.Configuration.NetworkLogRetentionDays = Math.Clamp(networkLogRetentionDays, 1, 3650);
                Plugin.Configuration.Save();
            }
        }

        var disableDamageShield = Plugin.Configuration.DisableDamageShield;
        if (ImGui.Checkbox("Disable Damage Shield Estimates".Loc() + "###Disable Damage Shield Estimates", ref disableDamageShield))
        {
            Plugin.Configuration.DisableDamageShield = disableDamageShield;
            Plugin.Configuration.Save();
        }

        var disableCombinePets = Plugin.Configuration.DisableCombinePets;
        if (ImGui.Checkbox("Disable Combine Pets with Owners".Loc() + "###Disable Combine Pets with Owners", ref disableCombinePets))
        {
            Plugin.Configuration.DisableCombinePets = disableCombinePets;
            Plugin.Configuration.Save();
        }

        var endEncounterOutOfCombat = OverlayPluginEventConfig?.EndEncounterOutOfCombat ?? true;
        if (ImGui.Checkbox("End encounter automatically after leaving combat".Loc() + "###End encounter automatically after leaving combat", ref endEncounterOutOfCombat))
        {
            if (OverlayPluginEventConfig is not null)
            {
                OverlayPluginEventConfig.EndEncounterOutOfCombat = endEncounterOutOfCombat;
                if (OverlayPluginConfig is not null)
                {
                    OverlayPluginEventConfig.SaveConfig(OverlayPluginConfig);
                    SaveOverlayPluginConfig(OverlayPluginConfig);
                }
            }
        }

        var autoRecover = Plugin.Configuration.ParserWatchdogAutoRecover;
        if (ImGui.Checkbox(AutoRecoverLabel.Loc() + "###" + AutoRecoverLabel, ref autoRecover))
        {
            Plugin.Configuration.ParserWatchdogAutoRecover = autoRecover;
            Plugin.Configuration.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(AutoRecoverTooltip.Loc());

        var showDebug = Plugin.Configuration.ShowDebug;
        if (ImGui.Checkbox("Show Debug Options".Loc() + "###Show Debug Options", ref showDebug))
        {
            Plugin.Configuration.ShowDebug = showDebug;
            Plugin.Configuration.Save();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var playerCharacterName = Plugin.Configuration.PlayerCharacterName;
        ImGui.SetNextItemWidth(elementWidth);
        if (ImGui.InputText("Player name".Loc() + "###Player name", ref playerCharacterName, 100))
        {
            Plugin.Configuration.PlayerCharacterName = playerCharacterName;
            Plugin.Configuration.Save();
        }

        if (!showDebug) return;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var simulateIndividualDoTCrits = Plugin.Configuration.SimulateIndividualDoTCrits;
        if (ImGui.Checkbox("Simulate Individual DoT Crits".Loc() + "###Simulate Individual DoT Crits", ref simulateIndividualDoTCrits))
        {
            Plugin.Configuration.SimulateIndividualDoTCrits = simulateIndividualDoTCrits;
            Plugin.Configuration.Save();
        }

        var showRealDoTTicks = Plugin.Configuration.ShowRealDoTTicks;
        if (ImGui.Checkbox("Also Show 'Real' DoT Ticks".Loc() + "###Also Show 'Real' DoT Ticks", ref showRealDoTTicks))
        {
            Plugin.Configuration.ShowRealDoTTicks = showRealDoTTicks;
            Plugin.Configuration.Save();
        }
    }

    private void DrawTtsSettings()
    {
        using var tab = ImRaii.TabItem("Text to Speech".Loc() + "###Text to Speech");
        if (!tab) return;

        ImGui.Spacing();
        ImGui.TextColored(ImGuiColors.DalamudGrey, "Google TTS:".Loc());
        ImGui.Spacing();

        var forceGoogleTts = Plugin.Configuration.ForceGoogleTts;
        if (ImGui.Checkbox("Force Google TTS instead of SAPI".Loc() + "###Force Google TTS instead of SAPI", ref forceGoogleTts))
        {
            Plugin.Configuration.ForceGoogleTts = forceGoogleTts;
            Plugin.Configuration.Save();
        }

        var googleTtsFallback = Plugin.Configuration.GoogleTtsFallback;
        if (ImGui.Checkbox(TextToSpeechProvider.FallbackLabel.Loc() + "###" + TextToSpeechProvider.FallbackLabel, ref googleTtsFallback))
        {
            Plugin.Configuration.GoogleTtsFallback = googleTtsFallback;
            Plugin.Configuration.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(GoogleTtsFallbackTooltip.Loc());

        ImGui.Spacing();

        var googleTtsLanguage = Plugin.Configuration.GoogleTtsLanguage;
        ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputText("Language".Loc() + "###Language", ref googleTtsLanguage, 10))
        {
            Plugin.Configuration.GoogleTtsLanguage = googleTtsLanguage;
            Plugin.Configuration.Save();
        }
        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey, "(e.g. ja, en, de, fr, ko)".Loc());
        ImGui.Spacing();

        var ttsDeviceCount = WaveOut.DeviceCount;
        var currentDevice = Plugin.Configuration.TtsPlaybackDevice;
        var currentDeviceName = currentDevice == -1 ? "Default".Loc() : WaveOut.GetCapabilities(currentDevice).ProductName;

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);

        if (ImGui.BeginCombo("Playback Device".Loc() + "###Playback Device", currentDeviceName))
        {
            if (ImGui.Selectable("Default".Loc(), currentDevice == -1))
            {
                Plugin.Configuration.TtsPlaybackDevice = -1;
                Plugin.Configuration.Save();
            }

            for (var i = 0; i < ttsDeviceCount; i++)
            {
                var caps = WaveOut.GetCapabilities(i);
                if (ImGui.Selectable(caps.ProductName, currentDevice == i))
                {
                    Plugin.Configuration.TtsPlaybackDevice = i;
                    Plugin.Configuration.Save();
                }
            }

            ImGui.EndCombo();
        }
    }

    private void DrawWebSocketSettings()
    {
        using var tab = ImRaii.TabItem("WebSocket Server".Loc() + "###WebSocket Server");
        if (!tab) return;
        
        ImGui.Spacing();

        // 本幀開始前的設定值,用來判斷結尾是否真的需要存檔。
        // OverlayPluginConfig.Save() 會強制完整序列化(解析舊檔、產生 .bak、寫回整份設定),
        // 無條件每幀呼叫等於停在這個分頁就一直在主執行緒做完整檔案 I/O。
        var originalWsServerIp = OverlayPluginConfig?.WSServerIP;
        var originalWsServerPort = OverlayPluginConfig?.WSServerPort;

        // "IP" / "Port" left untranslated on purpose: they label raw connection
        // parameters the user types verbatim, and are read the same way in every locale.
        var wsServerIp = OverlayPluginConfig?.WSServerIP ?? "";
        ImGui.InputText("IP", ref wsServerIp, 100, ImGuiInputTextFlags.None);

        if (IPAddress.TryParse(wsServerIp, out var address))
        {
            if (OverlayPluginConfig is not null)
                OverlayPluginConfig.WSServerIP = address.ToString();
        }
        else if (wsServerIp == "*")
        {
            if (OverlayPluginConfig is not null)
                OverlayPluginConfig.WSServerIP = "*";
        }

        var wsServerPort = OverlayPluginConfig?.WSServerPort.ToString() ?? "";
        ImGui.InputText("Port", ref wsServerPort, 100, ImGuiInputTextFlags.None);

        if (int.TryParse(wsServerPort, out var port))
        {
            if (OverlayPluginConfig is not null)
                OverlayPluginConfig.WSServerPort = port;
        }

        if (OverlayPluginConfig is null) return;
        if (OverlayOrigins is not null)
            DrawAllowedSites(OverlayOrigins, OverlayPluginConfig);

        if (OverlayPluginConfig.WSServerIP == originalWsServerIp &&
            OverlayPluginConfig.WSServerPort == originalWsServerPort)
            return;

        SaveOverlayPluginConfig(OverlayPluginConfig);
    }

    private void DrawAllowedSites(RainbowMage.OverlayPlugin.WebSocket.OverlayOriginPolicy origins, IPluginConfig config)
    {
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextColored(ImGuiColors.DalamudGrey, "Allowed overlay websites:".Loc());
        ImGuiComponents.HelpMarker(AllowedSitesTooltip.Loc());

        if (!origins.Enforcing)
            ImGui.TextColored(ImGuiColors.DalamudYellow,
                              "Sites not listed can still connect, but will be blocked from ?? on.".Loc(origins.EnforceFromLocal.ToString("yyyy-MM-dd")));

        string? siteToAdd = null;
        string? siteToRemove = null;

        foreach (var site in origins.UnlistedSites)
        {
            using var id = ImRaii.PushId("unlisted " + site);
            if (ImGui.Button("Add".Loc() + "###Add"))
                siteToAdd = site;
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudYellow,
                              (origins.Enforcing ? "?? (blocked)" : "?? (not listed)").Loc(site));
        }

        foreach (var site in origins.UserSites)
        {
            using var id = ImRaii.PushId("user " + site);
            if (ImGui.Button("Remove".Loc() + "###Remove"))
                siteToRemove = site;
            ImGui.SameLine();
            ImGui.TextUnformatted(site);
        }

        foreach (var site in origins.BuiltInSites)
            ImGui.TextColored(ImGuiColors.DalamudGrey, "?? (built-in)".Loc(site));

        ImGui.SetNextItemWidth(240 * ImGui.GetFontSize() / 16);
        if (ImGui.InputTextWithHint("###NewOverlaySite", "Website address".Loc(), ref newOverlaySite, 300))
            newOverlaySiteInvalid = false;
        ImGui.SameLine();
        if (ImGui.Button("Add".Loc() + "###AddNewOverlaySite") && !string.IsNullOrWhiteSpace(newOverlaySite))
            siteToAdd = newOverlaySite;
        if (newOverlaySiteInvalid)
            ImGui.TextColored(ImGuiColors.DalamudRed, "This is not a website address.".Loc());

        DrawLocalFileOverlays(origins, config);

        if (siteToRemove is not null)
        {
            origins.Remove(siteToRemove);
            SaveOverlayPluginConfig(config);
        }

        if (siteToAdd is null) return;

        if (!origins.TryAllow(siteToAdd))
        {
            newOverlaySiteInvalid = true;
            return;
        }

        if (siteToAdd == newOverlaySite)
            newOverlaySite = "";
        SaveOverlayPluginConfig(config);
    }

    private static void DrawLocalFileOverlays(RainbowMage.OverlayPlugin.WebSocket.OverlayOriginPolicy origins, IPluginConfig config)
    {
        ImGui.Spacing();

        var allowed = config.WSAllowLocalFileOverlays;
        if (ImGui.Checkbox("Allow local file overlays".Loc() + "###AllowLocalFileOverlays", ref allowed))
        {
            config.WSAllowLocalFileOverlays = allowed;
            SaveOverlayPluginConfig(config);
        }
        ImGuiComponents.HelpMarker(LocalFileOverlaysTooltip.Loc());

        if (allowed) return;

        if (!origins.EnforcingLocalFiles)
            ImGui.TextColored(ImGuiColors.DalamudYellow,
                              "Local file overlays can still connect, but will need this option from ?? on.".Loc(origins.LocalFileEnforceFromLocal.ToString("yyyy-MM-dd")));
        else if (origins.LocalFileBlocked)
            ImGui.TextColored(ImGuiColors.DalamudYellow, "A local file overlay was blocked.".Loc());
    }

    // Draw 裡擲例外會讓整個視窗停畫；失敗只記一次，下次改設定再存（不逐幀重試）。
    private static void SaveOverlayPluginConfig(IPluginConfig config)
    {
        try
        {
            config.Save();
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "[設定] 儲存 OverlayPlugin 設定失敗，設定檔維持上一次的內容；下次變更設定時會再存一次。");
        }
    }

}
