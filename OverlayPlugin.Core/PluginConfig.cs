using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Utility;

namespace RainbowMage.OverlayPlugin
{
    [Serializable]
    public class PluginConfig : IPluginConfig
    {
        private const string BACKUP_SUFFIX = ".backup";
        private TinyIoCContainer _container;

        [JsonIgnore]
        private bool isDirty = false;

        [JsonIgnore]
        private string filePath;

        // WriteAllTextSafe 的 <檔名>.tmp 名稱固定、獨占開啟：同一路徑兩個存檔同時進來，後到的會擲例外。
        [JsonIgnore]
        private readonly object saveLock = new object();

        private bool _followLatestLog;

        public bool FollowLatestLog
        {
            get => _followLatestLog;
            set
            {
                _followLatestLog = value;
                isDirty = true;
            }
        }

        private bool _hideOverlaysWhenNotActive;

        public bool HideOverlaysWhenNotActive
        {
            get => _hideOverlaysWhenNotActive;
            set
            {
                _hideOverlaysWhenNotActive = value;
                isDirty = true;
            }
        }

        private bool _hideOverlayDuringCutscene;

        public bool HideOverlayDuringCutscene
        {
            get => _hideOverlayDuringCutscene;
            set
            {
                _hideOverlayDuringCutscene = value;
                isDirty = true;
            }
        }

        private bool _errorReports;

        public bool ErrorReports
        {
            get => _errorReports;
            set
            {
                _errorReports = value;
                isDirty = true;
            }
        }

        private bool _updateCheck;

        public bool UpdateCheck
        {
            get => _updateCheck;
            set
            {
                _updateCheck = value;
                isDirty = true;
            }
        }

        private string _WSServerIP;

        public string WSServerIP
        {
            get => _WSServerIP;
            set
            {
                _WSServerIP = value;
                isDirty = true;
            }
        }

        private int _WSServerPort;

        public int WSServerPort
        {
            get => _WSServerPort;
            set
            {
                _WSServerPort = value;
                isDirty = true;
            }
        }

        private bool _WSServerSSL;

        public bool WSServerSSL
        {
            get => _WSServerSSL;
            set
            {
                _WSServerSSL = value;
                isDirty = true;
            }
        }

        private bool _WSServerRunning;

        public bool WSServerRunning
        {
            get => _WSServerRunning;
            set
            {
                _WSServerRunning = value;
                isDirty = true;
            }
        }

        private string[] _WSAllowedOriginSites = Array.Empty<string>();

        // 使用者自己加的疊加層網站。內容視為不可變：要改就換一個新陣列（網路執行緒同時在讀）。
        public string[] WSAllowedOriginSites
        {
            get => _WSAllowedOriginSites;
            set
            {
                _WSAllowedOriginSites = value;
                isDirty = true;
            }
        }

        // 過渡期長度：這段時間內清單外的網站、本機檔案疊加層照舊能連，只提示。
        private const int OriginGraceDays = 14;

        // UTC。這個時間之後，清單外的疊加層網站一律擋下；建構完成後一定有值。
        [JsonProperty]
        public DateTime WSOriginEnforceFrom { get; private set; }

        private bool _WSAllowLocalFileOverlays;

        // 允許來源是 null 的連線（本機檔案疊加層）。框架執行緒寫、網路執行緒讀。
        public bool WSAllowLocalFileOverlays
        {
            get => _WSAllowLocalFileOverlays;
            set
            {
                _WSAllowLocalFileOverlays = value;
                isDirty = true;
            }
        }

        // UTC。這個時間之後，上面的開關沒打開就擋下；建構完成後一定有值。
        // 起算日和 WSOriginEnforceFrom 分開：那個日期對既有使用者可能已經過了。
        [JsonProperty]
        public DateTime WSLocalFileEnforceFrom { get; private set; }

        private string _tunnelRegion;

        public string TunnelRegion
        {
            get => _tunnelRegion;
            set
            {
                _tunnelRegion = value;
                isDirty = true;
            }
        }

        [JsonIgnore]
        public Version Version
        {
            get
            {
                if (string.IsNullOrEmpty(this.VersionString))
                {
                    return null;
                }
                else
                {
                    return new Version(this.VersionString);
                }
            }
            set
            {
                if (value != null)
                {
                    this.VersionString = value.ToString();
                }
                else
                {
                    this.VersionString = null;
                }
            }
        }

        private string _versionString;

        [JsonProperty("Version")]
        public string VersionString
        {
            get => _versionString;
            set
            {
                _versionString = value;
                isDirty = true;
            }
        }

        private DateTime _lastUpdateCheck;

        public DateTime LastUpdateCheck
        {
            get => _lastUpdateCheck;
            set
            {
                _lastUpdateCheck = value;
                isDirty = true;
            }
        }

        private bool _isFirstLaunch;

        [JsonIgnore]
        public bool IsFirstLaunch
        {
            get => _isFirstLaunch;
            set
            {
                _isFirstLaunch = value;
                isDirty = true;
            }
        }

        [JsonIgnore]
        public OverlayConfigList<IOverlayConfig> Overlays { get; set; }

        [JsonProperty("Overlays")]
        public List<JObject> OverlayObjects;

        public Dictionary<string, JObject> EventSourceConfigs { get; set; }

        [JsonIgnore]
        private ILogger logger;

        // 主檔沒讀進來（這一場用的是較舊的 .backup 或預設值）：下次寫入前先另存，另存不成就擲例外、不寫。
        private bool mainFileUnread;

        public PluginConfig(string configPath, TinyIoCContainer container)
        {
            if (configPath == null) throw new Exception("Invalid config path passed to PluginConfig!");

            this._container = container;
            this.filePath = configPath;
            this.logger = container.Resolve<ILogger>();
            this.Overlays = new OverlayConfigList<IOverlayConfig>(logger);
            this.EventSourceConfigs = new Dictionary<string, JObject>();

            this.FollowLatestLog = false;
            this.HideOverlaysWhenNotActive = true;
            this.HideOverlayDuringCutscene = false;
            this.ErrorReports = false;
            this.UpdateCheck = true;
            this.IsFirstLaunch = true;

            // 讀檔前就要設好：兩份設定檔都讀不進來時用的就是這些值，而「伺服器自動啟動」沒有介面可以改回來。
            this.WSServerIP = "127.0.0.1";
            this.WSServerPort = 10501;
            this.WSServerRunning = true;
            this.WSServerSSL = false;

            var useBackup = true;
            var freshInstall = false;

            if (File.Exists(configPath))
            {
                try
                {
                    LoadJson(configPath);
                    useBackup = false;
                }
                catch (Exception ex)
                {
                    mainFileUnread = true;
                    logger.Log(LogLevel.Error, "LoadConfig: Failed to load configuration: {0}", ex);
                }
            }
            else
            {
                useBackup = true;
            }

            if (useBackup)
            {
                if (File.Exists(configPath + BACKUP_SUFFIX))
                {
                    logger.Log(LogLevel.Info, "LoadConfig: Loading backup config...");

                    try
                    {
                        LoadJson(configPath + BACKUP_SUFFIX);
                    }
                    catch (Exception ex)
                    {
                        logger.Log(LogLevel.Error, "LoadConfig: Failed to load backup: {0}", ex);
                    }
                }
                else
                {
                    freshInstall = true;
                }
            }

            DropNullEventSourceSettings();

            this.isDirty = false;

            // 設定檔裡還沒有這個時間＝第一次跑到有允許清單的版本。全新安裝沒有舊習慣要顧，直接生效。
            if (this.WSOriginEnforceFrom == default)
            {
                this.WSOriginEnforceFrom = freshInstall ? DateTime.UtcNow : DateTime.UtcNow.AddDays(OriginGraceDays);
                this.isDirty = true;
            }

            // 全新安裝也給過渡期：重裝的使用者可能早就在用本機檔案疊加層。
            if (this.WSLocalFileEnforceFrom == default)
            {
                this.WSLocalFileEnforceFrom = DateTime.UtcNow.AddDays(OriginGraceDays);
                this.isDirty = true;
            }
        }

        public void MarkDirty()
        {
            isDirty = true;
        }

        public void Save()
        {
            SaveJson(true);
        }

        // 呼叫端要自己 catch：舊檔驗證後的 .backup 複製、序列化、寫檔都可能擲例外；
        // 寫檔失敗時主檔維持上一次的完整內容（暫存檔＋換名）。
        public void SaveJson(bool force = false)
        {
            lock (saveLock)
            {
                SaveJsonLocked(force);
            }
        }

        private void SaveJsonLocked(bool force)
        {
            if (!force && !isDirty) return;

            // Create a backup of the old config
            if (File.Exists(filePath))
            {
                if (mainFileUnread)
                {
                    var unread = $"{filePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
                    File.Copy(filePath, unread);
                    logger.Log(LogLevel.Info, "先前沒讀進來的設定檔已另存為 {0}，接著寫入目前的設定。", Path.GetFileName(unread));
                }

                // First, make sure it's actually valid.
                var oldConfigValid = false;
                try
                {
                    using (var stream = new StreamReader(filePath))
                    {
                        var reader = new JsonTextReader(stream);
                        JToken.ReadFrom(reader);
                    }

                    oldConfigValid = true;
                }
                catch (Exception ex)
                {
                    logger.Log(LogLevel.Error, "Failed to read old config. Skipping backup... {0}", ex);
                }

                if (oldConfigValid)
                {
                    File.Copy(filePath, filePath + BACKUP_SUFFIX, true);
                }
            }

            mainFileUnread = false;

            // Convert Overlays
            OverlayObjects = new List<JObject>();

            foreach (var item in this.Overlays)
            {
                var obj = JObject.FromObject(item);
                obj["$type"] = item.GetType().FullName + ", " + item.GetType().Assembly.GetName();
                OverlayObjects.Add(obj);
            }

            var text = new StringWriter();
            var serializer = new JsonSerializer();
            serializer.Formatting = Formatting.Indented;
            serializer.TypeNameHandling = TypeNameHandling.Auto;
            serializer.Serialize(text, this);
            FilesystemUtil.WriteAllTextSafe(filePath, text.ToString());

            isDirty = false;
        }

        // 明寫 null 的欄位一律當成沒寫：保留建構子給的預設值。
        private void LoadJson(string configPath)
        {
            this.OverlayObjects = new List<JObject>();

            using (var stream = new StreamReader(configPath))
            {
                var reader = new JsonTextReader(stream);
                var serializer = new JsonSerializer();
                serializer.TypeNameHandling = TypeNameHandling.Auto;
                serializer.NullValueHandling = NullValueHandling.Ignore;
                serializer.Populate(reader, this);
            }

            this.IsFirstLaunch = false;

            // Convert Overlays
            var overlayLeftOvers = new List<JObject>();
            this.Overlays = new OverlayConfigList<IOverlayConfig>(this.logger);

            foreach (var item in this.OverlayObjects)
            {
                try
                {
                    var typeName = item["$type"].ToString();
                    var type = GetType(typeName.Split(',')[0]);
                    if (type == null)
                    {
                        throw new Exception($"Type {typeName} not found!");
                    }

                    this.Overlays.Add((IOverlayConfig)JsonConvert.DeserializeObject(
                                          item.ToString(Formatting.None),
                                          type,
                                          new ConfigCreationConverter(_container)
                                      ));
                }
                catch (Exception e)
                {
                    this.logger.Log(LogLevel.Error, $"Failed to load an overlay config: ${e}");
                    overlayLeftOvers.Add(item);
                }
            }

            this.OverlayObjects = overlayLeftOvers;
        }

        // NullValueHandling 管不到字典的值與 JObject 的內容。契約：之後讀 EventSourceConfigs 的人
        // 不會拿到 null，頂層屬性不存在就用預設值。
        private void DropNullEventSourceSettings()
        {
            foreach (var (name, settings) in EventSourceConfigs.ToArray())
            {
                if (settings == null)
                {
                    EventSourceConfigs.Remove(name);
                    continue;
                }

                foreach (var property in settings.Properties().Where(p => p.Value.Type == JTokenType.Null).ToArray())
                    property.Remove();
            }
        }

        public static PluginConfig LoadJson(string path, TinyIoCContainer container)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return new PluginConfig(path, container);
        }

        private static Type GetType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = asm.GetType(fullName, false);
                if (type != null)
                {
                    return type;
                }
            }

            return null;
        }
    }
}
