#nullable enable

using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using NetCoreServer;

namespace RainbowMage.OverlayPlugin.WebSocket;

// 接受連線的回呼跑在 IO 執行緒上，而且 NetCoreServer 把它寫成 private、什麼例外都不接：停止的瞬間剛好有連線進來，
// 例外就會結束整個遊戲。所以在 OnStarting 換上自己的 SocketAsyncEventArgs，由 OnAcceptCompleted 整段接住。
// 契約：一個實例只啟動一次（ServerController 每次啟動都建新的），stopping 設了就不會再清掉。
internal class OverlayServer : WsServer
{
    private int stopping;

    private TinyIoCContainer Container { get; }
    private ILogger Logger { get; }
    
    public OverlayServer(IPAddress address, int port, TinyIoCContainer container) : base(address, port)
    {
        Container = container;
        Logger = container.Resolve<ILogger>();
    }

    // 這兩個成員是 NetCoreServer 8.0.7 的私有成員，換套件版本時要重驗；對不上的話伺服器會啟動失敗並顯示在設定頁。
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_acceptorEventArg")]
    private static extern ref SocketAsyncEventArgs AcceptorEventArg(TcpServer server);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnAsyncCompleted")]
    private static extern void BaseAcceptCompleted(TcpServer server, object? sender, SocketAsyncEventArgs e);

    protected override void OnStarting()
    {
        ref var acceptor = ref AcceptorEventArg(this);
        acceptor.Dispose();
        acceptor = new SocketAsyncEventArgs();
        acceptor.Completed += OnAcceptCompleted;
    }

    // 不等待進行中的回呼：那條連線由回呼自己在 finally 收掉。
    public override bool Stop()
    {
        Interlocked.Exchange(ref stopping, 1);
        return base.Stop();
    }

    private bool Stopping => Interlocked.CompareExchange(ref stopping, 0, 0) != 0;

    private void OnAcceptCompleted(object? sender, SocketAsyncEventArgs e)
    {
        Socket? accepted = null;
        var handled = false;
        try
        {
            // 要先取：基底處理完會把 AcceptSocket 清掉、接著等下一條連線。
            accepted = e.AcceptSocket;
            if (!Stopping)
                BaseAcceptCompleted(this, sender, e);
            handled = true;
        }
        catch (Exception ex)
        {
            if (!Stopping)
                ReportAcceptFailure(ex);
        }
        finally
        {
            CloseLeftovers(accepted, handled);
        }
    }

    // base.Stop 只關得掉當時已經連上的連線；還在接的那條要在這裡關，否則停止（卸載）之後它仍會回呼進來。
    private void CloseLeftovers(Socket? accepted, bool handled)
    {
        try
        {
            var stopped = Stopping;
            if (stopped)
            {
                foreach (var session in Sessions.Values)
                    session.Disconnect();
            }

            if (stopped || !handled)
                accepted?.Dispose();
        }
        catch (Exception ex)
        {
            ReportAcceptFailure(ex);
        }
    }

    private void ReportAcceptFailure(Exception ex)
    {
        try
        {
            Logger.Log(LogLevel.Error,
                       $"Overlay WebSocket server failed to accept a connection; restart it from the settings window if overlays cannot connect: {ex}");
        }
        catch { }
    }

    protected override TcpSession CreateSession()
    {
        return new OverlaySession(this, Container);
    }

    protected override void OnError(SocketError error)
    {
        Logger.Log(LogLevel.Error, $"Overlay WebSocket server caught an error with code {error}");
    }
}
    
