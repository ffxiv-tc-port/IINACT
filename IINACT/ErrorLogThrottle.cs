namespace IINACT;

// 每 frame／每幀會走到的錯誤路徑用：第一次照印，之後每 intervalMs 最多再印一次，並帶上這段期間略過幾次。
// 鎖內只算數字；呼叫端在鎖外寫 log。
internal sealed class ErrorLogThrottle
{
    private readonly long intervalMs;
    private readonly object gate = new();
    private bool printedOnce;
    private long lastPrintedAt;
    private long suppressed;

    public ErrorLogThrottle(long intervalMs = 60_000) => this.intervalMs = intervalMs;

    public bool ShouldLog(out long suppressedSinceLast)
    {
        lock (gate)
        {
            var now = Environment.TickCount64;
            if (printedOnce && now - lastPrintedAt < intervalMs)
            {
                suppressed++;
                suppressedSinceLast = 0;
                return false;
            }

            printedOnce = true;
            lastPrintedAt = now;
            suppressedSinceLast = suppressed;
            suppressed = 0;
            return true;
        }
    }

    public static string Suffix(long suppressedSinceLast) =>
        suppressedSinceLast == 0 ? "" : $"（上一行之後同樣的錯誤又發生 {suppressedSinceLast} 次，未逐行記錄）";
}
