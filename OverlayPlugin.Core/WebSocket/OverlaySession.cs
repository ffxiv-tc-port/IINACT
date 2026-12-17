#nullable enable

using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NetCoreServer;
using RainbowMage.OverlayPlugin.Handlers.WebSocket;

namespace RainbowMage.OverlayPlugin.WebSocket;

// 這些覆寫跑在 NetCoreServer 的 IOCP 回呼上，它只在同步路徑接 ObjectDisposedException；
// 漏出去的例外＝未處理例外、整個遊戲結束 ⇒ 每個覆寫自己整段接住。
// 斷線可能發生在任何執行緒，包括正在派送事件、握著派送鎖與送出鎖的那條 ⇒ 斷線與錯誤回呼裡不可同步取消訂閱。
internal class OverlaySession : WsSession
{
    private static int callbackFailureLogged;

    private EventDispatcher Dispatcher { get; }
    private FFXIVRepository Repository { get; }
    private ILogger Logger { get; }
    private OverlayOriginPolicy Origins { get; }
    private ISocketHandler? Handler { get; set; }
    private readonly WsReceiveAligner receive;

    public OverlaySession(WsServer server, TinyIoCContainer container) : base(server)
    {
        receive = new WsReceiveAligner((buffer, offset, size) => base.OnReceived(buffer, offset, size));
        Dispatcher = container.Resolve<EventDispatcher>();
        Repository = container.Resolve<FFXIVRepository>();
        Logger = container.Resolve<ILogger>();
        Origins = container.Resolve<OverlayOriginPolicy>();
    }

    // 來源只在這裡檢查一次；回 false 時 NetCoreServer 什麼都不送，所以自己回 403 並斷線。
    // 檢查本身擲例外也當成拒絕；不回應也不斷線的話，連線會停在沒人處理的 HTTP session。
    public override bool OnWsConnecting(HttpRequest request, HttpResponse response)
    {
        try
        {
            if (Origins.Admit(FindHeader(request, "Origin")))
                return true;
        }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsConnecting), ex);
        }

        try
        {
            SendResponse(response.MakeErrorResponse(403, "This site is not on IINACT's allowed overlay list."));
        }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsConnecting), ex);
        }

        try
        {
            Disconnect();
        }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsConnecting), ex);
        }

        return false;
    }

    // 套件自己的 HTTP／WebSocket 解析也在這裡面；另一條執行緒同時斷線會清掉它正在讀的緩衝。
    protected override void OnReceived(byte[] buffer, long offset, long size)
    {
        try
        {
            receive.Feed(buffer, offset, size);
        }
        catch (Exception ex)
        {
            if (IsConnected)
            {
                ReportCallbackFailure(nameof(OnReceived), ex);
                Disconnect();
            }
        }
        finally
        {
            // 斷線回呼可能早於這次收到的握手或訂閱，那時還沒有東西可以收。
            Interlocked.MemoryBarrier();
            if (!IsConnected)
                ReleaseHandler();
        }
    }

    protected override void OnDisconnected()
    {
        try
        {
            base.OnDisconnected();
        }
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnDisconnected), ex);
        }
    }

    public override void OnWsConnected(HttpRequest request)
    {
        receive.Handshaked = true;
        try
        {
            Logger.Log(LogLevel.Debug, $"Overlay WebSocket session with Id {Id} connected!");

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
            ReleaseHandler();
        }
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
        catch (Exception ex)
        {
            ReportCallbackFailure(nameof(OnWsReceived), ex);
        }
    }

    protected override void OnError(SocketError error)
    {
        InBackground(nameof(OnError), handler => handler.OnError(error));
    }

    // 可重複呼叫。取消訂閱之前若還有事件派送過來，已斷線的連線只會不送。
    private void ReleaseHandler() => InBackground(nameof(ReleaseHandler), handler => handler.Dispose());

    private void InBackground(string callback, Action<ISocketHandler> action)
    {
        if (Handler is not { } handler)
            return;
        Task.Run(() =>
        {
            try
            {
                action(handler);
            }
            catch (Exception ex)
            {
                ReportCallbackFailure(callback, ex);
            }
        });
    }

    private static string? FindHeader(HttpRequest request, string wanted)
    {
        for (var i = 0; i < request.Headers; i++)
        {
            var (name, value) = request.Header(i);
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                return value;
        }

        return null;
    }

    // ObjectDisposedException 不算失敗（連線正在關閉）；其餘整個插件生命週期只記第一次，連線照常繼續。
    private void ReportCallbackFailure(string callback, Exception ex)
    {
        if (ex is ObjectDisposedException)
            return;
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
    
