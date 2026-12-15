#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;

namespace RainbowMage.OverlayPlugin.WebSocket;

// 決定哪些疊加層網站可以連上 WebSocket。
// 契約：只在握手時判斷一次（Admit，網路執行緒），連上之後不再檢查；清單由設定頁在框架執行緒上改，
//       改法是整個陣列換掉，讀取端拿到的一定是完整的一份。
// 放行：沒帶來源（本機程式）、file:、http(s) 的 localhost／本機迴路位址、內建清單、使用者清單。
// null（現行瀏覽器核心開啟本機網頁檔時送的來源）看「允許本機檔案疊加層」開關，過渡期和網站清單分開算。
// 其餘在過渡期內照舊放行並提示，過渡期後擋下並提示。比對整個主機名，不分大小寫、不看埠與 http／https。
public sealed class OverlayOriginPolicy
{
    // 內建疊加層範本以外的常見站台：cactbot 官方頁面、舊版範本用過的代理站。
    private static readonly string[] ExtraBuiltInSites = { "overlayplugin.github.io", "proxy.iinact.com" };

    // 每次載入最多記這麼多種來源，避免灌爆 log 與聊天視窗。
    private const int MaxRecorded = 32;

    // 全形括號不可能出現在主機名裡，不會和名叫 null 的網站混在一起。
    private const string LocalFileSource = "null（本機檔案）";

    private readonly IPluginConfig config;
    private readonly ILogger logger;
    private readonly ChatEcho? chatEcho;
    private readonly ConcurrentDictionary<(string Source, Verdict Verdict), byte> recorded = new();
    private readonly ConcurrentDictionary<string, byte> unlistedSites = new(StringComparer.OrdinalIgnoreCase);
    private int overflowLogged;

    private enum Verdict { Allowed, Grace, Blocked }

    public OverlayOriginPolicy(TinyIoCContainer container)
    {
        config = container.Resolve<IPluginConfig>();
        logger = container.Resolve<ILogger>();
        container.TryResolve(out chatEcho);

        BuiltInSites = container.Resolve<Registry>().OverlayTemplates
                                .OfType<OverlayTemplate>()
                                .SelectMany(t => new[] { t.Uri, t.PlaintextUri })
                                .Select(url => TryParseSite(url, out var site, out _) ? site : null)
                                .OfType<string>()
                                .Concat(ExtraBuiltInSites)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();
        Enforcing = DateTime.UtcNow >= config.WSOriginEnforceFrom;
        EnforcingLocalFiles = DateTime.UtcNow >= config.WSLocalFileEnforceFrom;
    }

    public IReadOnlyList<string> BuiltInSites { get; }

    public IReadOnlyList<string> UserSites => config.WSAllowedOriginSites;

    // 載入時決定一次，這次載入期間不變：同一個來源不會先提示「還能連」、途中又默默被擋。
    public bool Enforcing { get; }

    public DateTime EnforceFromLocal => config.WSOriginEnforceFrom.ToLocalTime();

    // 同 Enforcing，載入時決定一次；開關本身隨時可改，下次連線生效。
    public bool EnforcingLocalFiles { get; }

    public DateTime LocalFileEnforceFromLocal => config.WSLocalFileEnforceFrom.ToLocalTime();

    // 這次載入擋下過本機檔案疊加層；設定頁用來提醒。
    public bool LocalFileBlocked => recorded.ContainsKey((LocalFileSource, Verdict.Blocked));

    // 這次載入連過、目前不在清單上的網站；設定頁用來一鍵加入。
    public IEnumerable<string> UnlistedSites => unlistedSites.Keys.Where(site => !IsListed(site));

    // 網路執行緒。false＝擋下。
    public bool Admit(string? origin)
    {
        var verdict = Judge(origin, out var source, out var site);
        Record(verdict, source, site);
        return verdict != Verdict.Blocked;
    }

    // 收網址或主機名；看不懂就回 false。存檔由呼叫端負責。
    public bool TryAllow(string text)
    {
        text = text.Trim();
        if (!TryParseSite(text.Contains("://") ? text : "https://" + text, out var site, out _))
            return false;
        if (!IsListed(site))
            config.WSAllowedOriginSites = config.WSAllowedOriginSites.Append(site).ToArray();
        return true;
    }

    public void Remove(string site) =>
        config.WSAllowedOriginSites = config.WSAllowedOriginSites.Where(s => s != site).ToArray();

    private bool IsListed(string site) =>
        BuiltInSites.Contains(site, StringComparer.OrdinalIgnoreCase) ||
        config.WSAllowedOriginSites.Contains(site, StringComparer.OrdinalIgnoreCase);

    // source 給 log 用；site 只有「不在清單上、但可以加進清單」的網站才有值。
    private Verdict Judge(string? origin, out string source, out string? site)
    {
        site = null;
        origin = origin?.Trim();
        if (string.IsNullOrEmpty(origin))
        {
            source = "無";
            return Verdict.Allowed;
        }

        if (string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase))
        {
            source = LocalFileSource;
            if (config.WSAllowLocalFileOverlays)
                return Verdict.Allowed;
            return EnforcingLocalFiles ? Verdict.Blocked : Verdict.Grace;
        }

        if (!TryParseSite(origin, out var parsed, out var isLocal))
        {
            source = "（無法解析）";
        }
        else
        {
            source = parsed;
            if (isLocal || IsListed(parsed))
                return Verdict.Allowed;
            site = parsed;
        }

        return Enforcing ? Verdict.Blocked : Verdict.Grace;
    }

    // http(s) 的網站以主機名代表；其他配置（例：應用程式自己的頁面）以「配置://主機」代表，避免和同名網站混在一起。
    private static bool TryParseSite(string text, out string site, out bool isLocal)
    {
        site = "";
        isLocal = false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            return false;
        if (uri.IsFile)
        {
            site = "file:";
            isLocal = true;
            return true;
        }

        if (uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return false;

        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.Scheme is "http" or "https")
        {
            site = host;
            isLocal = host == "localhost" || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
        }
        else
        {
            site = $"{uri.Scheme}://{host}";
        }

        return true;
    }

    // 同一來源、同一結果每次載入只記一次、只提示一次。
    private void Record(Verdict verdict, string source, string? site)
    {
        if (recorded.ContainsKey((source, verdict)))
            return;
        if (recorded.Count >= MaxRecorded)
        {
            if (Interlocked.Exchange(ref overflowLogged, 1) == 0)
                logger.Log(LogLevel.Info, $"疊加層連線來源已記 {MaxRecorded} 種，之後的新來源不再記錄與提示");
            return;
        }

        if (!recorded.TryAdd((source, verdict), 0))
            return;
        if (site != null)
            unlistedSites.TryAdd(site, 0);

        var isLocalFile = source == LocalFileSource;
        var reason = isLocalFile ? "沒有打開「允許本機檔案疊加層」" : "不在允許清單";
        var enforceFrom = isLocalFile ? LocalFileEnforceFromLocal : EnforceFromLocal;
        var result = verdict switch
        {
            Verdict.Allowed => "允許",
            Verdict.Grace => $"{reason}，過渡期放行到 {enforceFrom:yyyy-MM-dd}",
            _ => $"{reason}，已擋下",
        };
        logger.Log(LogLevel.Info, $"疊加層連線來源：{source}（{result}；每次載入每種來源只記一次）");

        if (verdict != Verdict.Allowed)
            chatEcho?.Post("OverlayOrigin:" + source, isLocalFile ? LocalFileChatText(verdict) : ChatText(verdict, site),
                           verdict == Verdict.Blocked);
    }

    private string LocalFileChatText(Verdict verdict)
    {
        const string howTo = "請輸入 /iinact，到「WebSocket 伺服器」分頁勾選「允許本機檔案疊加層」";
        return verdict == Verdict.Blocked
                   ? $"IINACT：已擋下本機檔案疊加層（存在電腦裡的網頁檔）的連線。要使用它，{howTo}，再重新整理疊加層。沒有在用的話不必打開。"
                   : $"IINACT：本機檔案疊加層（存在電腦裡的網頁檔）目前還能連線，{LocalFileEnforceFromLocal:M 月 d 日}起要打開開關才能用。" +
                     $"要繼續使用它，{howTo}。沒有在用的話不必打開。";
    }

    private string ChatText(Verdict verdict, string? site)
    {
        var name = site == null ? "看不出名稱的疊加層網站" : $"疊加層網站 {site} ";
        var state = verdict == Verdict.Blocked
                        ? $"已擋下{name}的連線。"
                        : $"{name}不在允許清單，目前還能連線，{EnforceFromLocal:M 月 d 日}起會擋下。";
        var howTo = site == null
                        ? ""
                        : "要使用它，請輸入 /iinact，到「WebSocket 伺服器」分頁按它旁邊的「加入」" +
                          (verdict == Verdict.Blocked ? "，再重新整理疊加層。" : "。");
        return $"IINACT：{state}{howTo}";
    }
}
