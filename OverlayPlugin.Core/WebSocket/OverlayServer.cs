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

    // 這三個成員是 NetCoreServer 8.0.7 的私有成員（csproj 鎖死此版），換套件版本時要重驗；
    // 前兩個對不上的話伺服器會啟動失敗並顯示在設定頁，StartAccept 對不上＝第一次接受失敗後，恢復接受連續失敗到上限就停止接受並顯示在設定頁。
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_acceptorEventArg")]
    private static extern ref SocketAsyncEventArgs AcceptorEventArg(TcpServer server);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "OnAsyncCompleted")]
    private static extern void BaseAcceptCompleted(TcpServer server, object? sender, SocketAsyncEventArgs e);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "StartAccept")]
    private static extern void BaseStartAccept(TcpServer server, SocketAsyncEventArgs e);

    // 同一輪裡「等新連線這一步」或「恢復接受」連續失敗幾次才放棄接受。
    private const int MaxAcceptRestartFailures = 3;
    private const int MaxLoggedAcceptFailures = 20;
    private int loggedAcceptFailures;
    private volatile Exception? acceptFailure;

    /// <summary>不再接受新連線的原因；null＝仍在接受或已經停止。</summary>
    public Exception? AcceptFailure => Stopping ? null : acceptFailure;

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
        try
        {
            // 要先取：基底處理完會把 AcceptSocket 清掉、接著等下一條連線。
            accepted = e.AcceptSocket;
            if (!Stopping)
                AcceptAndResume(sender, e);
        }
        catch (Exception ex)
        {
            if (!Stopping)
                ReportAcceptFailure(ex, "while accepting a connection");
        }
        finally
        {
            CloseLeftovers(accepted);
        }
    }

    // 基底接到一條就接著等下一條，同步完成時遞迴處理，所以例外可能來自後面任何一條。
    // 失敗只收掉出事那條（例外當下的 AcceptSocket），然後重新排下一次接受；不重排的話之後的連線全都收不到。
    // 不變式：恢復接受（resume）擲例外一律計數，保證在上限內停下而不在 IO 執行緒上空轉；
    // 唯一例外是出事那條是已連上的真連線（Connect 中途失敗）：每次都耗掉一條排隊的連線、不會空轉，比照單一連線失敗不計數。
    private void AcceptAndResume(object? sender, SocketAsyncEventArgs e) =>
        AcceptAndResume(sender, e, static (s, x, ev) => BaseAcceptCompleted(s, x, ev), static (s, ev) => BaseStartAccept(s, ev));

    // 兩個基底呼叫可替換，只為了離線測試能模擬別的 NetCoreServer 版本的行為。
    internal void AcceptAndResume(object? sender, SocketAsyncEventArgs e,
        Action<TcpServer, object?, SocketAsyncEventArgs> acceptCompleted, Action<TcpServer, SocketAsyncEventArgs> startAccept)
    {
        var resume = false;
        var restartFailures = 0;
        while (true)
        {
            try
            {
                if (resume)
                    startAccept(this, e);
                else
                    acceptCompleted(this, sender, e);
                return;
            }
            catch (Exception ex)
            {
                var failed = e.AcceptSocket;
                var realConnection = failed is { Connected: true };
                if (!Stopping)
                    ReportAcceptFailure(ex, failed == null ? "while waiting for connections" : "for one connection; that connection was closed");
                CloseFailedConnection(failed);
                // 已經關掉了；不清的話，不先清 AcceptSocket 的基底會拿這條已關的 socket 去接下一條。
                e.AcceptSocket = null;
                if (Stopping)
                    return;
                if ((resume || failed == null) && !realConnection && ++restartFailures >= MaxAcceptRestartFailures)
                {
                    acceptFailure = ex;
                    ReportAcceptFailure(ex, "repeatedly and stopped accepting connections; restart it from the settings window", always: true);
                    return;
                }

                resume = true;
            }
        }
    }

    // 已經交給 session 的就連 session 一起收掉；Connect 中途擲例外的 session 還沒連上，Disconnect 不會動它，要自己移出清單。
    private void CloseFailedConnection(Socket? failed)
    {
        if (failed == null)
            return;
        try
        {
            foreach (var session in Sessions.Values)
            {
                if (!ReferenceEquals(session.Socket, failed))
                    continue;
                if (session.IsConnected)
                    session.Disconnect();
                Sessions.TryRemove(session.Id, out _);
                break;
            }
        }
        catch (Exception ex)
        {
            ReportAcceptFailure(ex, "while closing a failed connection");
        }
        finally
        {
            try { failed.Dispose(); } catch { }
        }
    }

    // base.Stop 只關得掉當時已經連上的連線；還在接的那條要在這裡關，否則停止（卸載）之後它仍會回呼進來。
    private void CloseLeftovers(Socket? accepted)
    {
        try
        {
            if (!Stopping)
                return;
            foreach (var session in Sessions.Values)
                session.Disconnect();
            accepted?.Dispose();
        }
        catch (Exception ex)
        {
            ReportAcceptFailure(ex, "while closing connections during stop");
        }
    }

    private void ReportAcceptFailure(Exception ex, string context, bool always = false)
    {
        try
        {
            var n = always ? 0 : Interlocked.Increment(ref loggedAcceptFailures);
            if (n > MaxLoggedAcceptFailures)
                return;
            var tail = n == MaxLoggedAcceptFailures ? " (further accept failures are not logged)" : "";
            Logger.Log(LogLevel.Error, $"Overlay WebSocket server failed {context}{tail}: {ex}");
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
    
