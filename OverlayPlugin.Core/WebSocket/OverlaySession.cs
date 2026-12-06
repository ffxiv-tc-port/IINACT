#nullable enable

using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NetCoreServer;
using RainbowMage.OverlayPlugin.Handlers.WebSocket;

namespace RainbowMage.OverlayPlugin.WebSocket;

// 這些覆寫跑在 NetCoreServer 的 IOCP 回呼上，它只在同步路徑接 ObjectDisposedException；
// 漏出去的例外＝未處理例外、整個遊戲結束 ⇒ 每個覆寫自己整段接住。
internal class OverlaySession : WsSession
{
    private static int callbackFailureLogged;

    // 每次載入、每個不同的來源主機記一行，給「要不要限制來源」的判斷用；不擋任何連線。數量設上限，避免被灌爆 log。
    private const int MaxLoggedOrigins = 32;
    private static readonly ConcurrentDictionary<string, byte> loggedOrigins = new();
    private static int originOverflowLogged;

    private EventDispatcher Dispatcher { get; }
    private FFXIVRepository Repository { get; }
    private ILogger Logger { get; }
    private ISocketHandler? Handler { get; set; }

    public OverlaySession(WsServer server, TinyIoCContainer container) : base(server)
    {
        Dispatcher = container.Resolve<EventDispatcher>();
        Repository = container.Resolve<FFXIVRepository>();
        Logger = container.Resolve<ILogger>();
    }

    public override void OnWsConnected(HttpRequest request)
    {
        try
        {
            Logger.Log(LogLevel.Debug, $"Overlay WebSocket session with Id {Id} connected!");
            LogOriginOnce(request);

            switch (request.Url)
            {
                case "/ws":
                    Handler = new SocketHandler(Logger, Dispatcher, this);
                    break;
                case "/MiniParse":
                case "/BeforeLogLineRead":
                    Handler = new LegacySocketHandler(Logger, Dispatcher, Repository, this);
                    break;
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsConnected), ex);
        }
    }

    public override void OnWsDisconnected()
    {
        try
        {
            Logger.Log(LogLevel.Debug, $"Overlay WebSocket session with Id {Id} disconnected!");
            Handler?.Dispose();
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsDisconnected), ex);
        }
    }

    public override void OnWsReceived(byte[] buffer, long offset, long size)
    {
        try
        {
            var message = Encoding.UTF8.GetString(buffer, (int)offset, (int)size);
#if DEBUG
            Logger.Log(LogLevel.Trace, $"Overlay WebSocket {Id} received message: {message}");
#endif
            Handler?.OnMessage(message);
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsReceived), ex);
        }
    }

    protected override void OnError(SocketError error)
    {
        try
        {
            Handler?.OnError(error);
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnError), ex);
        }
    }

    private void LogOriginOnce(HttpRequest request)
    {
        string? origin = null;
        for (var i = 0; i < request.Headers; i++)
        {
            var (name, value) = request.Header(i);
            if (string.Equals(name, "Origin", StringComparison.OrdinalIgnoreCase))
            {
                origin = value;
                break;
            }
        }

        var source = OriginHostForLog(origin);
        if (loggedOrigins.ContainsKey(source))
            return;
        if (loggedOrigins.Count >= MaxLoggedOrigins)
        {
            if (Interlocked.Exchange(ref originOverflowLogged, 1) == 0)
                Logger.Log(LogLevel.Info, $"疊加層連線來源已記 {MaxLoggedOrigins} 種，之後的新來源不再記");
            return;
        }
        if (loggedOrigins.TryAdd(source, 0))
            Logger.Log(LogLevel.Info, $"疊加層連線來源主機：{source}（每次載入每種來源只記一次；只記錄、不擋連線）");
    }

    // 只留主機名：http(s)／ws(s) 記主機；沒有主機的來源（null、file: 等）只記類型；其餘內容一律不記。
    private static string OriginHostForLog(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return "無";
        origin = origin.Trim();
        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
            return "null";
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return "（無法解析）";
        var scheme = uri.Scheme.ToLowerInvariant();
        var isWeb = scheme is "http" or "https" or "ws" or "wss";
        if (isWeb && !string.IsNullOrEmpty(uri.Host))
            return SanitizeForLog(uri.Host.ToLowerInvariant());
        return SanitizeForLog(scheme + ":");
    }

    private static string SanitizeForLog(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, 200));
        foreach (var c in value)
        {
            if (builder.Length >= 200)
                break;
            builder.Append(char.IsControl(c) ? '?' : c);
        }
        return builder.ToString();
    }

    // ObjectDisposedException 不算失敗（連線正在關閉）；其餘整個插件生命週期只記第一次，連線照常繼續。
    private void ReportCallbackFailure(string callback, Exception ex)
    {
        if (Interlocked.Exchange(ref callbackFailureLogged, 1) != 0)
            return;
        try
        {
            Logger.Log(LogLevel.Error,
                       $"Overlay WebSocket {callback} failed; later failures in WebSocket callbacks are not logged: {ex}");
        }
        catch { }
    }
}
    
