using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace RainbowMage.OverlayPlugin.EventSources
{
    [Serializable]
    public class CactbotEventSourceConfig
    {
        public event EventHandler WatchFileChangesChanged;

        private static IPluginConfig _pluginConfig;

        public CactbotEventSourceConfig() { }

        public static CactbotEventSourceConfig LoadConfig(
            IPluginConfig pluginConfig, RainbowMage.OverlayPlugin.ILogger logger)
        {
            _pluginConfig = pluginConfig;
            var result = new CactbotEventSourceConfig();

            if (pluginConfig.EventSourceConfigs.ContainsKey("CactbotESConfig"))
            {
                var obj = pluginConfig.EventSourceConfigs["CactbotESConfig"];

                if (obj.TryGetValue("OverlayData", out var value))
                {
                    try
                    {
                        result.OverlayData = value.ToObject<Dictionary<string, JToken>>() ?? result.OverlayData;
                    }
                    catch (Exception e)
                    {
                        logger.Log(LogLevel.Error, "Failed to load OverlayData setting: {0}", e.ToString());
                    }
                }

                if (obj.TryGetValue("LastUpdateCheck", out value))
                {
                    try
                    {
                        result.LastUpdateCheck = value.ToObject<DateTime>();
                    }
                    catch (Exception e)
                    {
                        logger.Log(LogLevel.Error, "Failed to load LastUpdateCheck setting: {0}", e.ToString());
                    }
                }
            }

            return result;
        }

        public void SaveConfig(IPluginConfig pluginConfig)
        {
            _pluginConfig = pluginConfig;
            JObject obj;
            lock (OverlayDataLock)
                obj = JObject.FromObject(this);
            pluginConfig.EventSourceConfigs["CactbotESConfig"] = obj;
        }

        public void OnUpdateConfig()
        {
            var currentValue = WatchFileChanges;
            if (watchFileChanges != currentValue)
                WatchFileChangesChanged?.Invoke(this, EventArgs.Empty);
            watchFileChanges = currentValue;
            SaveConfig(_pluginConfig);
            _pluginConfig.Save();
        }

        public Dictionary<string, JToken> OverlayData = new Dictionary<string, JToken>();

        // 疊加層處理器在執行緒池上並行；所有讀寫 OverlayData（含序列化）都要持有這把鎖。
        [JsonIgnore]
        internal readonly object OverlayDataLock = new object();

        private JToken GetGeneralOption(string name)
        {
            JToken options;
            lock (OverlayDataLock)
            {
                if (!OverlayData.TryGetValue("options", out options))
                    return null;
            }

            // 內容由疊加層存進來，不保證是物件。
            return ((options as JObject)?["general"] as JObject)?[name];
        }

        public DateTime LastUpdateCheck;

        [JsonIgnore]
        public string DisplayLanguage
        {
            get
            {
                return GetGeneralOption("DisplayLanguage")?.ToString();
            }
        }

        [JsonIgnore]
        public string UserConfigFile
        {
            get
            {
                return GetGeneralOption("CactbotUserDirectory")?.ToString();
            }
        }

        [JsonIgnore]
        private bool watchFileChanges = false;

        [JsonIgnore]
        public bool WatchFileChanges
        {
            get
            {
                var dir = GetGeneralOption("ReloadOnFileChange");
                if (dir == null)
                    return false;
                try
                {
                    return dir.ToObject<bool>();
                }
                catch
                {
                    return false;
                }
            }
        }
    }
}
