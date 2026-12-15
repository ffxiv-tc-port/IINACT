using System;

namespace RainbowMage.OverlayPlugin.NetworkProcessors
{
    // 封包處理函式每個封包都會跑，同一處的例外只記第一次。旗標由各處理函式自己持有，彼此不會互相蓋掉。
    internal static class PacketErrorLog
    {
        internal static void Once(ref bool logged, ILogger logger, string source, string action, Exception e)
        {
            if (logged) return;
            logged = true;
            logger.Log(LogLevel.Error, $"{source}: Exception {action}: {e}");
        }
    }
}
