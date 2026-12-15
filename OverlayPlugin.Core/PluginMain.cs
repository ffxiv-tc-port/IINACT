using Newtonsoft.Json;
using RainbowMage.OverlayPlugin.EventSources;
using RainbowMage.OverlayPlugin.Handlers.Ipc;
using RainbowMage.OverlayPlugin.MemoryProcessors.Aggro;
using RainbowMage.OverlayPlugin.MemoryProcessors.AtkStage;
using RainbowMage.OverlayPlugin.MemoryProcessors.Combatant;
using RainbowMage.OverlayPlugin.MemoryProcessors.ContentFinderSettings;
using RainbowMage.OverlayPlugin.MemoryProcessors.Enmity;
using RainbowMage.OverlayPlugin.MemoryProcessors.EnmityHud;
using RainbowMage.OverlayPlugin.MemoryProcessors.InCombat;
using RainbowMage.OverlayPlugin.MemoryProcessors.JobGauge;
using RainbowMage.OverlayPlugin.MemoryProcessors.Party;
using RainbowMage.OverlayPlugin.MemoryProcessors.Target;
using RainbowMage.OverlayPlugin.MemoryProcessors;
using RainbowMage.OverlayPlugin.NetworkProcessors;
using RainbowMage.OverlayPlugin.WebSocket;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace RainbowMage.OverlayPlugin
{
    public class PluginMain
    {
        private readonly TinyIoCContainer _container;
        private ILogger _logger;
        public string Status { get; private set; }

        internal string ConfigPath { get; private set; }

        internal PluginConfig Config { get; private set; }
        internal List<IOverlay> Overlays { get; private set; }
        internal event EventHandler OverlaysChanged;

        internal string PluginDirectory { get; }

        public PluginMain(string pluginDirectory, ILogger logger, TinyIoCContainer container)
        {
            _container = container;
            PluginDirectory = pluginDirectory;
            _logger = logger;

            _container.Register(this);
        }

        /// <summary>
        /// プラグインが有効化されたときに呼び出されます。
        /// </summary>
        /// <param name="configPath"></param>
        public void InitPlugin(string configPath)
        {
            try
            {
                Status = @"Init Phase 1: Infrastructure";

                this.ConfigPath = configPath;

#if DEBUG
                _logger.Log(LogLevel.Warning, "##################################");
                _logger.Log(LogLevel.Warning, "    THIS IS THE DEBUG BUILD");
                _logger.Log(LogLevel.Warning, "##################################");
#endif

                _logger.Log(LogLevel.Info, "InitPlugin: PluginDirectory = {0}", PluginDirectory);

#if DEBUG
                var watch = new Stopwatch();
                watch.Start();
#endif

                // ** Init phase 1
                // Only init stuff here that works without the FFXIV plugin or addons (event sources, overlays).
                // Everything else should be initialized in the second phase.
                // 1.a Stuff without state
                FFXIVExportVariables.Init();

                // 1.b Stuff with state
                // 刻意不建 NativeMethods 與 KeyboardHook 實例：沒有任何使用者，建了只會留下拆不掉的全域 WinEvent hook 與隱藏視窗。
                _container.Register(new EventDispatcher(_container));
                _container.Register(new Registry(_container));

                Status = @"Init Phase 1: Config";
                if (!LoadConfig())
                {
                    _logger.Log(LogLevel.Error,
                                "Failed to load the plugin config. Please report this error on the GitHub repo or on the ACT Discord.");
                    _logger.Log(LogLevel.Error, "");
                    _logger.Log(LogLevel.Error, "  ACT Discord: https://discord.gg/ahFKcmx");
                    _logger.Log(LogLevel.Error, "  GitHub repo: https://github.com/ngld/OverlayPlugin");

                    FailWithLog();
                    return;
                }

                SaveConfig();

                Status = @"Init Phase 1: WSServer";
                _container.Register(new ServerController(_container));

#if DEBUG
                _logger.Log(LogLevel.Debug, "Component init and config load took {0}s.", watch.Elapsed.TotalSeconds);
                watch.Reset();
#endif

                Status = @"Init Phase 1: Legacy message bus";
                // プラグイン間のメッセージ関連
                OverlayApi.BroadcastMessage += (o, e) =>
                {
                    Task.Run(() =>
                    {
                        foreach (var overlay in this.Overlays)
                        {
                            overlay.SendMessage(e.Message);
                        }
                    });
                };
                OverlayApi.SendMessage += (o, e) =>
                {
                    Task.Run(() =>
                    {
                        var targetOverlay = this.Overlays.FirstOrDefault(x => x.Name == e.Target);
                        if (targetOverlay != null)
                        {
                            targetOverlay.SendMessage(e.Message);
                        }
                    });
                };
                OverlayApi.OverlayMessage += (o, e) =>
                {
                    Task.Run(() =>
                    {
                        var targetOverlay = this.Overlays.FirstOrDefault(x => x.Name == e.Target);
                        if (targetOverlay != null)
                        {
                            targetOverlay.OverlayMessage(e.Message);
                        }
                    });
                };

#if DEBUG
                watch.Reset();
#endif


                Status = @"Init Phase 1: Presets";
                // Load our presets
                try
                {
                    var overlayTemplateData = "{}";

                    try
                    {
                        var assembly = Assembly.GetExecutingAssembly();
                        var resourceName = assembly.GetManifestResourceNames()
                                                   .Single(str => str.EndsWith("overlays.json"));
                        using var stream = assembly.GetManifestResourceStream(resourceName);
                        using var reader = new StreamReader(stream);
                        overlayTemplateData = reader.ReadToEnd();
                    }
                    catch (Exception ex)
                    {
                        _logger.Log(LogLevel.Error, string.Format(Resources.ErrorCouldNotLoadPresets, ex));
                    }

                    var overlayTemplates = JsonConvert.DeserializeObject<OverlayTemplateConfig>(overlayTemplateData);
                    var registry = _container.Resolve<Registry>();
                    foreach (var pair in overlayTemplates.Overlays)
                    {
                        registry.RegisterOverlayPreset2(pair);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Log(LogLevel.Error, $"Failed to load presets: {ex}");
                }

                // 內建清單取自上面的範本，所以排在範本載入之後、WebSocket 啟動之前。
                _container.Register(new OverlayOriginPolicy(_container));
                SaveNewOriginGracePeriod();


                try
                {
                    // ** Init phase 2
                    Status = @"Init Phase 2: Integrations";

                    // Initialize the parser in the second phase since it needs the FFXIV plugin.
                    // If OverlayPlugin is placed above the FFXIV plugin, it won't be available in the first
                    // phase but it'll be loaded by the time we enter the second phase.
                    _container.Register(new FFXIVRepository(_container));
                    _container.Register(new NetworkParser(_container));
                    _container.Register(new TriggIntegration(_container));
                    _container.Register(new FFXIVCustomLogLines(_container));

                    // Register FFXIV memory reading subcomponents.
                    // Must be done before loading addons.
                    _container.Register(new FFXIVMemory(_container));

                    // These are registered to be lazy-loaded. Use interface to force TinyIoC to use singleton pattern.
                    _container.Register<ICombatantMemory, CombatantMemoryManager>();
                    _container.Register<ITargetMemory, TargetMemoryManager>();
                    _container.Register<IContentFinderSettingsMemory, ContentFinderSettingsMemoryManager>();
                    _container.Register<IAggroMemory, AggroMemoryManager>();
                    _container.Register<IEnmityMemory, EnmityMemoryManager>();
                    _container.Register<IEnmityHudMemory, EnmityHudMemoryManager>();
                    _container.Register<IInCombatMemory, InCombatMemoryManager>();
                    _container.Register<IAtkStageMemory, AtkStageMemoryManager>();
                    _container.Register<IPartyMemory, PartyMemoryManager>();
                    _container.Register<IJobGaugeMemory, JobGaugeMemoryManager>();

                    _container.Register(new OverlayPluginLogLines(_container));
                    
                    Status = @"Init Phase 2: Addons";
                    LoadAddons();

                    Status = @"Init Phase 2: UI";
                    try
                    {
                        // Now that addons have been loaded, we can finish the overlay setup.
                        Status = @"Init Phase 2: Overlays";

                        InitializeOverlays();

                        Status = @"Init Phase 2: Dalamud IPC";
                        
                        _container.Register(new IpcHandlerController(_container));

                        // WSServer has to start after the LoadAddons() call because clients can connect immediately
                        // after it's initialized and that requires the event sources to be initialized.
                        if (Config.WSServerRunning)
                        {
                            Status = @"Init Phase 2: WSServer";
                            _container.Resolve<ServerController>().Start();
                        }

                        // 刻意不建 5 分鐘自動存檔計時器：原本的 WinForms Timer 在執行緒池上啟動、沒有訊息迴圈，
                        // 從來不會觸發，卻用 GCHandle 讓卸載後的插件留在記憶體裡。設定照舊在載入與 DeInitPlugin 時存。

                        Status = @"Initialised";
                        // Make the log small; startup was successful and there shouldn't be any error message to show.
                    }
                    catch (Exception ex)
                    {
                        _logger.Log(LogLevel.Error, "InitPlugin: {0}", ex);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Log(LogLevel.Error, "InitPlugin: {0}", ex);
                }
            }
            catch (Exception e)
            {
                // 刻意不跳 WinForms 對話框：這裡在執行緒池上，沒有訊息迴圈；錯誤只進 log。
                _logger.Log(LogLevel.Error, "InitPlugin: {0}", e.ToString());
                FailWithLog();
                throw;
            }
        }

        // 過渡期的起算時間要當場落地，不然沒正常卸載就會每次重新起算。
        private void SaveNewOriginGracePeriod()
        {
            try
            {
                Config.SaveJson();
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"SaveConfig: {ex}");
            }
        }

        private void FailWithLog()
        {
            // If the tab hasn't been initialized, yet, make sure we show at least the log.
        }

        /// <summary>
        /// コンフィグのオーバーレイ設定を基に、オーバーレイを初期化・登録します。
        /// </summary>
        private void InitializeOverlays()
        {
            // オーバーレイ初期化
            this.Overlays = new List<IOverlay>();
            foreach (var overlayConfig in this.Config.Overlays)
            {
                var parameters = new NamedParameterOverloads();
                parameters["config"] = overlayConfig;
                parameters["name"] = overlayConfig.Name;

                var overlay = (IOverlay)_container.Resolve(overlayConfig.OverlayType, parameters);
                if (overlay != null)
                {
                    RegisterOverlay(overlay);
                }
                else
                {
                    _logger.Log(LogLevel.Error, "InitPlugin: Could not find addon for {0}.", overlayConfig.Name);
                }
            }
        }

        /// <summary>
        /// オーバーレイを登録します。
        /// </summary>
        /// <param name="overlay"></param>
        internal void RegisterOverlay(IOverlay overlay)
        {
            overlay.Start();
            this.Overlays.Add(overlay);

            OverlaysChanged?.Invoke(this, null);
        }

        /// <summary>
        /// 登録されているオーバーレイを削除します。
        /// </summary>
        /// <param name="overlay">削除するオーバーレイ。</param>
        internal void RemoveOverlay(IOverlay overlay)
        {
            this.Overlays.Remove(overlay);
            overlay.Dispose();

            OverlaysChanged?.Invoke(this, null);
        }

        /// <summary>
        /// プラグインが無効化されたときに呼び出されます。
        /// </summary>
        public void DeInitPlugin()
        {
            SaveConfig(true);

            if (Overlays != null)
            {
                foreach (var overlay in this.Overlays)
                {
                    overlay.Dispose();
                }

                this.Overlays.Clear();
            }
            
            try
            {
                _container.Resolve<LineCombatant>().Dispose();
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"DeInitPlugin: Failed to dispose LineCombatant {ex.Message}");
            }

            try
            {
                var registry = _container.Resolve<Registry>();
                foreach (var source in registry.EventSources)
                {
                    source.Stop();
                    source.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"DeInitPlugin: Failed to stop event sources {ex.Message}");
            }

            try
            {
                _container.Resolve<ServerController>().Stop();
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"DeInitPlugin: Failed to stop WebSocket server {ex.Message}");
            }
            
            try
            {
                _container.Resolve<IpcHandlerController>().Dispose();
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, $"DeInitPlugin: Failed to dispose IPC handlers {ex.Message}");
            }

            _logger.Log(LogLevel.Info, "DeInitPlugin: Finalized.");
            Status = "Finalized.";
        }

        private void LoadAddons()
        {
            try
            {
                var registry = _container.Resolve<Registry>();
                _container.Register(BuiltinEventConfig.LoadConfig(Config));

                // Make sure the event sources are ready before we load any overlays.
                registry.StartEventSource(new MiniParseEventSource(_container));
                registry.StartEventSource(new FFXIVOptionalEventSource(_container));
                registry.StartEventSource(new FFXIVRequiredEventSource(_container));
                registry.StartEventSource(new EnmityEventSource(_container));
                registry.StartEventSource(new FFXIVClientStructsEventSource(_container));

                _logger.Log(LogLevel.Info, "LoadAddons: Enabling builtin Cactbot event source.");
                registry.StartEventSource(new CactbotEventSource(_container));

                registry.StartEventSources();
            }
            catch (Exception e)
            {
                _logger.Log(LogLevel.Error, "LoadAddons: {0}", e);
            }
        }

        private bool LoadConfig()
        {
            if (Config != null)
                return true;

            try
            {
                Config = new PluginConfig(GetConfigPath(), _container);
            }
            catch (Exception e)
            {
                Config = null;
                _logger.Log(LogLevel.Error, "LoadConfig: {0}", e);
                return false;
            }

            _container.Register(Config);
            _container.Register<IPluginConfig>(Config);
            return true;
        }

        /// <summary>
        /// 設定を保存します。
        /// </summary>
        private void SaveConfig(bool force = false)
        {
            if (!_container.TryResolve(out Registry registry)) return;
            if (Config == null || Overlays == null || registry.EventSources == null) return;

            try
            {
                foreach (var overlay in this.Overlays)
                {
                    overlay.SavePositionAndSize();
                }

                foreach (var es in registry.EventSources)
                {
                    if (es != null)
                        es.SaveConfig(Config);
                }

                _container.Resolve<BuiltinEventConfig>().SaveConfig(Config);
                Config.SaveJson(force);
            }
            catch (Exception e)
            {
                // 刻意不跳 WinForms 對話框：卸載時在框架執行緒上存檔，跳框＝遊戲停在模態框直到使用者按掉。
                _logger.Log(LogLevel.Error, "SaveConfig: {0}", e);
            }
        }

        /// <summary>
        /// 設定ファイルのパスを取得します。
        /// </summary>
        /// <returns></returns>
        private string GetConfigPath(bool xml = false)
        {
            Directory.CreateDirectory(ConfigPath);
            var path = Path.Combine(ConfigPath, "RainbowMage.OverlayPlugin.config." + (xml ? "xml" : "json"));

            return path;
        }
    }
}
