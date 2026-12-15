using System.Diagnostics;
using System.Reflection;
using Dalamud.Game;
using Dalamud.Game.Command;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using IINACT.Network;
using IINACT.Windows;
using Machina.FFXIV;
using Machina.FFXIV.Headers.Opcodes;

namespace IINACT;

// ReSharper disable once ClassNeverInstantiated.Global
public sealed class Plugin : IDalamudPlugin
{
    public string Name => "IINACT";
    public Version Version { get; }

    private const string MainWindowCommandName = "/iinact";
    private const string EndEncCommandName = "/endenc";
    // 只在載入失敗時用：等背景建 hook 的上限，逾時改由背景完成時收回。
    private const int ZoneDownHookReleaseWaitMs = 10_000;
    // 卸載時等 OverlayPlugin 背景初始化跑完的上限；它在尾端才啟動 WebSocket，先拆再啟動＝連接埠留在卸載後的插件上。
    private const int OverlayPluginInitWaitMs = 15_000;
    public readonly WindowSystem WindowSystem = new("IINACT");
    
    internal IDalamudPluginInterface PluginInterface { get; }
    internal ICommandManager CommandManager { get; }
    internal IClientState ClientState { get; }
    internal IDataManager DataManager { get; }
    internal IChatGui ChatGui { get; }
    internal IFramework Framework { get; }
    internal ICondition Condition { get; }
    internal IGameInteropProvider GameInteropProvider { get; }
    internal ISigScanner SigScanner { get; }
    internal INotificationManager NotificationManager { get; }
    public static IPluginLog Log { get; private set; } = null!;

    internal Configuration Configuration { get; }
    private TextToSpeechProvider TextToSpeechProvider { get; }
    private MainWindow MainWindow { get; }
    internal FileDialogManager FileDialogManager { get; }
    private ZoneDownHookManager? ZoneDownHookManager { get; }
    private IpcProviders IpcProviders { get; }

    private FfxivActPluginWrapper FfxivActPluginWrapper { get; }
    internal ParserWatchdog ParserWatchdog { get; }
    private CombatPathHourlyStats CombatPathHourlyStats { get; } = new();
    private RainbowMage.OverlayPlugin.PluginMain OverlayPlugin { get; set; }
    private RainbowMage.OverlayPlugin.WebSocket.ServerController? WebSocketServer { get; set; }
    private Task? overlayPluginInit;
    internal string OverlayPluginStatus => OverlayPlugin.Status;
    private PluginLogTraceListener PluginLogTraceListener { get; }
    private HttpClient HttpClient { get; }
    private RainbowMage.OverlayPlugin.ChatEcho ChatEcho { get; }

    public Plugin(IDalamudPluginInterface pluginInterface,
                  ICommandManager commandManager,
                  IClientState clientState,
                  IDataManager dataManager,
                  IChatGui chatGui,
                  IFramework framework,
                  ICondition condition,
                  IPluginLog pluginLog,
                  IGameInteropProvider gameInteropProvider,
                  ISigScanner sigScanner,
                  INotificationManager notificationManager,
                  IObjectTable objectTable)
    {
        PluginInterface = pluginInterface;
        CommandManager = commandManager;
        DataManager = dataManager;
        ClientState = clientState;
        ChatGui = chatGui;
        Framework = framework;
        Condition = condition;
        GameInteropProvider = gameInteropProvider;
        SigScanner = sigScanner;
        NotificationManager = notificationManager;
        Log = pluginLog;
        ChatEcho = new RainbowMage.OverlayPlugin.ChatEcho(chatGui, framework, clientState, objectTable);

        Localization.Init(PluginInterface.AssemblyLocation.Directory?.FullName);

        OpcodeManager.Instance.SetRegion(GameRegion.TraditionalChinese);

        var createZoneDownHookManager = Task.Run(() 
            => new ZoneDownHookManager(NotificationManager, GameInteropProvider));
        try
        {
            Version = Assembly.GetExecutingAssembly().GetName().Version!;

            FileDialogManager = new FileDialogManager();

            HttpClient = new HttpClient();
        
            var fetchDeps =
                new FetchDependencies.FetchDependencies(Version, PluginInterface.AssemblyLocation.Directory!.FullName,
                                                        false, HttpClient, // TC branch always uses global CDN (iinact.com)
                                                        // 解析依賴換版要看得見：要使用者回報的診斷。
                                                        message => Log.Information(message),
                                                        message => Log.Warning(message),
                                                        message => NotificationManager.AddNotification(new Notification
                                                        {
                                                            Content = message,
                                                            Title = "IINACT",
                                                            Type = NotificationType.Warning,
                                                        }));
        
            fetchDeps.GetFfxivPlugin();

            // 在起解析器與 WebSocket 之前取回：背景建 hook 失敗時，這次載入不留下任何已啟動的執行緒或連接埠。
            ZoneDownHookManager = createZoneDownHookManager.Result;
        
            PluginLogTraceListener = new PluginLogTraceListener();
            Trace.Listeners.Add(PluginLogTraceListener);

            Advanced_Combat_Tracker.ActGlobals.Init();
            Advanced_Combat_Tracker.ActGlobals.oFormActMain = new Advanced_Combat_Tracker.FormActMain(Log);

            Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
            Configuration.Initialize(PluginInterface);

            this.TextToSpeechProvider = new TextToSpeechProvider(Configuration);
            Advanced_Combat_Tracker.ActGlobals.oFormActMain.LogFilePath = Configuration.LogFilePath;

            FfxivActPluginWrapper = new FfxivActPluginWrapper(Configuration, DataManager.Language, ChatGui, Framework, Condition, DataManager);
            ParserWatchdog = new ParserWatchdog(FfxivActPluginWrapper, () => ZoneDownHookManager, Condition, ClientState, ChatGui, Configuration);
            Task.Run(() => NetworkLogCleanup.Cleanup(Configuration));
            OverlayPlugin = InitOverlayPlugin();

            IpcProviders = new IpcProviders(PluginInterface);

            MainWindow = new MainWindow(this);

            WindowSystem.AddWindow(MainWindow);

            CommandManager.AddHandler(MainWindowCommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "Displays the IINACT main window".Loc()
            });

            CommandManager.AddHandler(EndEncCommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "Ends the current encounter IINACT is parsing".Loc()
            });

            PluginInterface.UiBuilder.Draw += DrawUI;
            PluginInterface.UiBuilder.OpenConfigUi += DrawConfigUI;
        
            if (clientState.IsPvP)
                EnterPvP();
            else
                LeavePvP();
        
            ClientState.EnterPvP += EnterPvP;
            ClientState.LeavePvP += LeavePvP;

            Framework.Update += ParserWatchdog.Tick;
            Framework.Update += CombatPathHourlyStats.Tick;
        }
        catch
        {
            LoadFailureCleanup.DisposeWhenReady(createZoneDownHookManager, ZoneDownHookReleaseWaitMs, m => Log.Warning(m));
            throw;
        }
    }

    public void Dispose()
    {
        Framework.Update -= ParserWatchdog.Tick;
        Framework.Update -= CombatPathHourlyStats.Tick;
        CombatPathHourlyStats.FlushOnUnload();
        ClientState.EnterPvP -= EnterPvP;
        ClientState.LeavePvP -= LeavePvP;
        IpcProviders.Dispose();
        ChatEcho.Dispose();
        ZoneDownHookManager.Dispose();
        
        FfxivActPluginWrapper.Dispose();
        if (!FfxivActPluginWrapper.StoppedCleanly)
        {
            DisposeFrameworkSideOnly();
            return;
        }

        if (overlayPluginInit is { IsCompleted: false } init && !init.Wait(OverlayPluginInitWaitMs))
            Log.Warning($"[卸載] OverlayPlugin 的背景初始化 {OverlayPluginInitWaitMs / 1000} 秒內沒跑完，照常拆除；" +
                        "它若之後才啟動 WebSocket，連接埠會被佔用到重開遊戲。");

        OverlayPlugin.DeInitPlugin();
        TextToSpeechProvider.Dispose();
        Trace.Listeners.Remove(PluginLogTraceListener);

        WindowSystem.RemoveAllWindows();

        MainWindow.Dispose();

        CommandManager.RemoveHandler(MainWindowCommandName);
        CommandManager.RemoveHandler(EndEncCommandName);

        Advanced_Combat_Tracker.ActGlobals.Dispose();
    }

    // FFXIV_ACT_Plugin 沒停下：它的執行緒與它觸發的事件處理器碰得到的（OverlayPlugin、NotACT 與全域、
    // 語音、Trace 監聽）全部留著，否則它們之後撞到 null 或已關閉的物件會在自己的執行緒上擲未處理例外＝遊戲結束。
    // 只拆框架執行緒上、那些執行緒碰不到的 Dalamud 端東西。
    private void DisposeFrameworkSideOnly()
    {
        WindowSystem.RemoveAllWindows();
        MainWindow.Dispose();
        CommandManager.RemoveHandler(MainWindowCommandName);
        CommandManager.RemoveHandler(EndEncCommandName);

        Log.Warning(
            "[卸載] IINACT 這次沒能乾淨卸載：解析元件 FFXIV_ACT_Plugin 沒有在時限內停下，它的執行緒可能還在跑。" +
            "為了不讓那些執行緒碰到已清掉的東西而讓遊戲結束，以下刻意留著不拆：" +
            "OverlayPlugin（含 WebSocket 伺服器，連接埠仍被佔用、疊加層可能停在舊資料）、" +
            "ACT 相容層（FormActMain 與它的讀行／寫檔／戰鬥動作執行緒、ActGlobals 全域）、" +
            "FFXIV_ACT_Plugin 本身與它的事件訂閱、共用記憶體區塊、文字轉語音、Trace 監聽。" +
            "這份 IINACT 會一直留在記憶體裡；方便時請重開遊戲（這之前重新載入 IINACT，疊加層的連接埠可能被舊的佔住）。");
    }

    private RainbowMage.OverlayPlugin.PluginMain InitOverlayPlugin()
    {
        var container = new RainbowMage.OverlayPlugin.TinyIoCContainer();
        
        var logger = new RainbowMage.OverlayPlugin.Logger(Log);
        container.Register(logger);
        container.Register<RainbowMage.OverlayPlugin.ILogger>(logger);

        container.Register(HttpClient);
        container.Register(FileDialogManager);
        container.Register(PluginInterface);
        // 戰鬥對象記憶體用它從遊戲碼判斷版面世代（CharacterLayoutFingerprint）。
        container.Register<ISigScanner>(SigScanner);
        container.Register(ChatEcho);
        // IPC 轉送排到框架執行緒送（Handlers/Ipc/FrameworkSendQueue）。
        container.Register<IFramework>(Framework);

        var overlayPlugin = new RainbowMage.OverlayPlugin.PluginMain(
            PluginInterface.AssemblyLocation.Directory!.FullName, logger, container);
        container.Register(overlayPlugin);
        Advanced_Combat_Tracker.ActGlobals.oFormActMain.OverlayPluginContainer = container;
        
        // 沒人觀察這個 Task 的結果 ⇒ 例外在這裡接住並記下，否則初始化失敗只會留在未觀察的 Task 上。
        overlayPluginInit = Task.Run(() =>
        {
            try
            {
                overlayPlugin.InitPlugin(PluginInterface.ConfigDirectory.FullName);

                var registry = container.Resolve<RainbowMage.OverlayPlugin.Registry>();
                MainWindow.OverlayPresets = registry.OverlayTemplates;
                WebSocketServer = container.Resolve<RainbowMage.OverlayPlugin.WebSocket.ServerController>();
                MainWindow.Server = WebSocketServer;
                MainWindow.OverlayOrigins = container.Resolve<RainbowMage.OverlayPlugin.WebSocket.OverlayOriginPolicy>();
                IpcProviders.Server = WebSocketServer;
                IpcProviders.OverlayIpcHandler = container.Resolve<RainbowMage.OverlayPlugin.Handlers.Ipc.IpcHandlerController>();
                MainWindow.OverlayPluginConfig = container.Resolve<RainbowMage.OverlayPlugin.IPluginConfig>();
                MainWindow.OverlayPluginEventConfig = container.Resolve<RainbowMage.OverlayPlugin.EventSources.BuiltinEventConfig>();
            }
            catch (Exception e)
            {
                Log.Error(e, "[OverlayPlugin] 背景初始化失敗；疊加層與 WebSocket 這次載入可能無法使用");
            }
        });

        return overlayPlugin;
    }

    private void OnCommand(string command, string args)
    {
        if (command == EndEncCommandName)
        {
            Advanced_Combat_Tracker.ActGlobals.oFormActMain.EndCombat(false);
            return;
        }
            
        switch (args) 
        {
            case "start": //deprecated
            case "ws start":
                WebSocketServer?.Start();
                break;
            case "stop": //deprecated
            case "ws stop":
                WebSocketServer?.Stop();
                break;
            case "log start":
                Configuration.WriteLogFile = true;
                Configuration.Save();
                break;
            case "log stop":
                Configuration.WriteLogFile = false;
                Configuration.Save();
                break;
            case "log pvp start":
                Configuration.DisablePvp = false;
                Configuration.Save();
                break;
            case "log pvp stop":
                Configuration.DisablePvp = true;
                Configuration.Save();
                break;
            default:
                MainWindow.IsOpen = true;
                break;
        }
    }

    private void DrawUI()
    {
        WindowSystem.Draw();
        FileDialogManager.Draw();
    }

    public void DrawConfigUI()
    {
        MainWindow.IsOpen = true;
    }

    internal void SetChatMessageLoggingEnabled(bool enabled)
    {
        FfxivActPluginWrapper.SetChatMessageLoggingEnabled(enabled);
    }

    private void EnterPvP()
    {
        if (Configuration is not { DisablePvp: true, DisableWritingPvpLogFile: false })
            return;

        Configuration.DisableWritingPvpLogFile = true;
    }

    private void LeavePvP()
    {
        Configuration.DisableWritingPvpLogFile = false;
    }
}
