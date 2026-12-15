using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace RainbowMage.OverlayPlugin
{
    public interface IPluginConfig
    {
        OverlayConfigList<IOverlayConfig> Overlays { get; set; }
        bool HideOverlaysWhenNotActive { get; set; }
        bool HideOverlayDuringCutscene { get; set; }
        string WSServerIP { get; set; }
        int WSServerPort { get; set; }
        bool WSServerSSL { get; set; }
        bool WSServerRunning { get; set; }
        string[] WSAllowedOriginSites { get; set; }
        DateTime WSOriginEnforceFrom { get; }
        bool WSAllowLocalFileOverlays { get; set; }
        DateTime WSLocalFileEnforceFrom { get; }
        Version Version { get; set; }
        Dictionary<string, JObject> EventSourceConfigs { get; set; }

        void MarkDirty();
        void Save();
    }
}
