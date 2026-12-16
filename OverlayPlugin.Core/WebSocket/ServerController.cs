#nullable enable
using System;
using System.IO;
using System.Net;
using Advanced_Combat_Tracker;

namespace RainbowMage.OverlayPlugin.WebSocket;

public class ServerController
{
    public EventHandler<StateChangedArgs>? OnStateChanged;

    public ServerController(TinyIoCContainer container)
    {
        Container = container;
        Logger = container.Resolve<ILogger>();
        Config = container.Resolve<IPluginConfig>();
    }

    private TinyIoCContainer Container { get; }
    private ILogger Logger { get; }
    private OverlayServer? Server { get; set; }
    private IPluginConfig Config { get; }
    private bool startFailed;
    private Exception? lastException;
    // 接受迴圈放棄時 IsAccepting 仍是 true（只有 Start／Stop 會改它），所以另外看 AcceptFailure。
    public bool Failed => startFailed || Server?.AcceptFailure != null;
    public Exception? LastException => Server?.AcceptFailure ?? lastException;
    public bool Running => Server is { IsAccepting: true, AcceptFailure: null };
    public string? Address => Server?.Address;
    public int? Port => Server?.Port;
    public bool Secure => false;
    // 伺服器還沒建出來時沒有位址，回 null（不要組出 ws://: 讓 Uri 建構子擲）。
    public Uri? Uri => Address == null || Port == null ? null : new($"{(Secure ? "wss" : "ws")}://{Address}:{Port}");

    // 綁全部介面時給本機用的位址；與 GetModernUrl 同一條規則。
    public string? ClientAddress => Address == "0.0.0.0" ? "127.0.0.1" : Address;

    public void Stop()
    {
        try
        {
            Server?.Stop();
        }
        catch (Exception e)
        {
            lastException = e;
            Logger.Log(LogLevel.Error, Resources.WSShutdownError, e);
        }

        startFailed = false;

        OnStateChanged?.Invoke(null, new StateChangedArgs(false, false));
    }

    public void Restart()
    {
        Stop();
        Start();
    }

    public bool IsSSLPossible()
    {
        return File.Exists(GetCertPath());
    }

    public void Start()
    {
        startFailed = false;

        try
        {
            // TODO: add SSL support
            // var sslPath = GetCertPath();
            // var secure = _cfg.WSServerSSL && File.Exists(sslPath);

            var address = Config.WSServerIP == "*" ? IPAddress.Any : IPAddress.Parse(Config.WSServerIP);

            // 刻意不開 OptionReuseAddress：開了的話同埠可以再綁一份，殘留的舊伺服器與新的並存、連線分給誰不確定。
            // Windows 上舊連線停在 TIME_WAIT 時不開它也綁得上，停止再啟動不受影響。
            // 已經在跑時先停掉原本那份，否則它沒有人指著，之後停止或卸載都關不掉。
            Server?.Stop();
            Server = new OverlayServer(address, Config.WSServerPort, Container);
            
            Server.Start();

            OnStateChanged?.Invoke(this, new StateChangedArgs(true, false));
        }
        catch (Exception e)
        {
            startFailed = true;
            lastException = e;
            Logger.Log(LogLevel.Error, Resources.WSStartFailed, e);
            OnStateChanged?.Invoke(this, new StateChangedArgs(false, true));
        }
    }

    public string GetModernUrl(string url)
    {
        if (url.Contains("?"))
            url += "&";
        else
            url += "?";

        url += "OVERLAY_WS=ws";
        if (Config.WSServerSSL) url += "s";
        url += "://";
        if (Config.WSServerIP == "*" || Config.WSServerIP == "0.0.0.0")
            url += "127.0.0.1";
        else
            url += Config.WSServerIP;

        url += ":" + Config.WSServerPort + "/ws";
        return url;
    }

    public string GetCertPath()
    {
        var path = Path.Combine(
            ActGlobals.oFormActMain.AppDataFolder.FullName,
            "Config",
            "OverlayPluginSSL.p12");

        return path;
    }
    
    public class StateChangedArgs : EventArgs
    {
        public StateChangedArgs(bool running, bool failed)
        {
            this.Running = running;
            this.Failed = failed;
        }

        public bool Running { get; private set; }
        public bool Failed { get; private set; }
    }
}
