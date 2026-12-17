#nullable enable

using System;
using System.IO;

namespace RainbowMage.OverlayPlugin.WebSocket;

// NetCoreServer 8.0.7 的接收解析只有在標頭一次收齊時才正確：frame 標頭被切開時，接續那段的長度欄與遮罩鍵從頭重數、
// 多吃位元組（遮罩錯位＝訊息變亂碼被丟掉；位置算成負的＝擲例外、連線被關）；HTTP 請求結尾的空行被切開時找不到（不回 101）。
// 這裡只改每次交給它的切法：標頭湊齊才交，位元組照原順序、原內容交出；payload 被切開它處理得對，不另外緩衝。
// 只在 OnReceived 那條接收執行緒上使用，不加鎖。
internal sealed class WsReceiveAligner
{
    private const int MaxFrameHeader = 14;
    // 超過就不再等空行、照原本的方式交出（改前也沒有上限）。
    private const int MaxRequestHeader = 64 * 1024;

    private readonly Action<byte[], long, long> forward;
    private readonly byte[] frameHeader = new byte[MaxFrameHeader];
    private int frameHeaderCount;
    private long payloadLeft;
    private MemoryStream? request;
    private bool requestDone;

    public WsReceiveAligner(Action<byte[], long, long> forward) => this.forward = forward;

    // 握手完成時（OnWsConnected，在 forward 裡同步呼叫）設成 true；之後收到的都當 frame。
    public bool Handshaked { get; set; }

    public void Feed(byte[] buffer, long offset, long size)
    {
        if (size <= 0)
            return;
        if (!requestDone)
            FeedRequest(buffer, offset, size);
        else if (Handshaked)
            FeedFrames(buffer, offset, size);
        else
            forward(buffer, offset, size);
    }

    private void FeedRequest(byte[] buffer, long offset, long size)
    {
        byte[] data;
        long start, end, from;
        if (request == null)
        {
            (data, start, end, from) = (buffer, offset, offset + size, offset);
        }
        else
        {
            from = Math.Max(0, request.Length - 3);
            request.Write(buffer, (int)offset, (int)size);
            (data, start, end) = (request.GetBuffer(), 0, request.Length);
        }

        var blank = FindBlankLine(data, from, end);
        if (blank < 0)
        {
            if (request == null)
            {
                request = new MemoryStream();
                request.Write(buffer, (int)offset, (int)size);
            }

            if (request.Length > MaxRequestHeader)
            {
                requestDone = true;
                var all = request.ToArray();
                request = null;
                forward(all, 0, all.Length);
            }

            return;
        }

        requestDone = true;
        request = null;
        forward(data, start, blank - start);
        // 握手後緊接著的位元組（若有）交給 frame 那段；改前這些會被當成請求本文丟掉。
        Feed(data, blank, end - blank);
    }

    private void FeedFrames(byte[] buffer, long offset, long size)
    {
        var end = offset + size;
        var pos = offset;
        if (frameHeaderCount > 0)
        {
            while (pos < end && !HeaderComplete(frameHeader, frameHeaderCount))
                frameHeader[frameHeaderCount++] = buffer[pos++];
            if (!HeaderComplete(frameHeader, frameHeaderCount))
                return;
            payloadLeft = PayloadLength(frameHeader, 0);
            var length = frameHeaderCount;
            frameHeaderCount = 0;
            forward(frameHeader, 0, length);
        }

        var start = pos;
        while (pos < end)
        {
            if (payloadLeft > 0)
            {
                var n = Math.Min(payloadLeft, end - pos);
                pos += n;
                payloadLeft -= n;
                continue;
            }

            var header = HeaderLength(buffer, pos, end - pos);
            if (header == 0 || end - pos < header)
            {
                frameHeaderCount = (int)(end - pos);
                Array.Copy(buffer, pos, frameHeader, 0, frameHeaderCount);
                break;
            }

            payloadLeft = PayloadLength(buffer, pos);
            pos += header;
        }

        if (pos > start)
            forward(buffer, start, pos - start);
    }

    private static long FindBlankLine(byte[] data, long from, long end)
    {
        for (var i = from; i + 3 < end; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i + 4;
        }

        return -1;
    }

    private static bool HeaderComplete(byte[] b, int count)
    {
        var header = HeaderLength(b, 0, count);
        return header > 0 && count >= header;
    }

    // 0＝還不知道（不到 2 個位元組）。
    private static int HeaderLength(byte[] b, long at, long available)
    {
        if (available < 2)
            return 0;
        var length7 = b[at + 1] & 0x7F;
        return 2 + (length7 == 126 ? 2 : length7 == 127 ? 8 : 0) + ((b[at + 1] & 0x80) != 0 ? 4 : 0);
    }

    // 64 位元長度只收到 2^31-1：8.0.7 對更大的值算法不同，記帳會和它對不上。
    private static long PayloadLength(byte[] b, long at)
    {
        var length7 = b[at + 1] & 0x7F;
        if (length7 <= 125)
            return length7;
        if (length7 == 126)
            return (b[at + 2] << 8) | b[at + 3];
        if ((b[at + 2] | b[at + 3] | b[at + 4] | b[at + 5]) != 0 || b[at + 6] >= 0x80)
            throw new InvalidDataException("WebSocket frame length exceeds 2^31-1.");
        return (b[at + 6] << 24) | (b[at + 7] << 16) | (b[at + 8] << 8) | b[at + 9];
    }
}
