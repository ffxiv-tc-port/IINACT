using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RainbowMage.OverlayPlugin.EventSources;

// 疊加層連線（WebSocket／IPC）送進來的字串在碰檔案系統或網路之前都先過這裡。
// 拒收時只記一次、不記內容：連線端可以無限重送，內容本身也不該進 log。
internal static class OverlayInputGuard
{
    internal const int MaxOverlayDataEntryChars = 256 * 1024;
    internal const int MaxOverlayDataTotalChars = 4 * 1024 * 1024;
    private const long MaxPointerFileBytes = 1024 * 1024;

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
    private static readonly int[] loggedOnce = new int[Enum.GetValues<Reject>().Length];

    internal enum Reject
    {
        OpenWebsite,
        OverlayName,
        DataSource,
        PlaySound,
        ChooseDirectory,
        SaveDataTooLarge,
    }

    internal static void LogOnce(ILogger logger, Reject kind, string message)
    {
        if (Interlocked.Exchange(ref loggedOnce[(int)kind], 1) == 0)
            logger.Log(LogLevel.Warning, message + " (further occurrences are not logged)");
    }

    // 只收單一資料夾名稱；其餘一律當成沒給（呼叫端照 null 的既有行為處理）。
    internal static bool IsPlainOverlayName(string name) =>
        !string.IsNullOrEmpty(name)
        && name.IndexOfAny(InvalidNameChars) < 0
        && name != "." && !name.Contains("..")
        && !Path.IsPathRooted(name);

    internal static bool IsUnderDirectory(string path, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNetworkOrDevicePath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    internal static bool IsHttpUri(Uri uri) =>
        uri.IsAbsoluteUri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    // 本機磁碟上的 .html/.htm 指標檔；不碰網路路徑，檔案不存在或過大回 false。
    internal static bool TryGetLocalPointerFile(string url, out string localPath)
    {
        localPath = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc)
            return false;
        var path = uri.LocalPath;
        if (IsNetworkOrDevicePath(path) || !Path.IsPathFullyQualified(path))
            return false;
        var ext = Path.GetExtension(path);
        if (!ext.Equals(".html", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            return false;
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaxPointerFileBytes)
            return false;
        localPath = path;
        return true;
    }

    internal enum UserDirectoryProblem
    {
        None,
        NotAbsolute,
        NetworkPath,
        NotLocalDisk,
        Missing,
    }

    // 使用者目錄是疊加層存檔資料裡的一個值 ⇒ 每次使用前驗：本機磁碟上存在的絕對路徑才收，其餘呼叫端退回預設。
    internal static UserDirectoryProblem CheckLocalUserDirectory(string configured)
    {
        try
        {
            if (string.IsNullOrEmpty(configured))
                return UserDirectoryProblem.NotAbsolute;
            if (IsNetworkOrDevicePath(configured))
                return UserDirectoryProblem.NetworkPath;

            var path = configured;
            if (Uri.TryCreate(configured, UriKind.Absolute, out var uri))
            {
                if (!uri.IsFile)
                    return UserDirectoryProblem.NotAbsolute;
                if (uri.IsUnc)
                    return UserDirectoryProblem.NetworkPath;
                path = uri.LocalPath;
            }

            if (IsNetworkOrDevicePath(path))
                return UserDirectoryProblem.NetworkPath;
            if (!Path.IsPathFullyQualified(path))
                return UserDirectoryProblem.NotAbsolute;

            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
                return UserDirectoryProblem.NotAbsolute;
            if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                return UserDirectoryProblem.NotLocalDisk;

            return Directory.Exists(path) ? UserDirectoryProblem.None : UserDirectoryProblem.Missing;
        }
        catch (Exception)
        {
            return UserDirectoryProblem.NotAbsolute;
        }
    }

    internal static bool IsLocalWavFile(string file)
    {
        if (string.IsNullOrEmpty(file) || IsNetworkOrDevicePath(file) || !Path.IsPathFullyQualified(file))
            return false;
        if (!Path.GetExtension(file).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            return false;
        return File.Exists(file);
    }

    // 呼叫端必須持有 dict 的鎖。超過單鍵或總量上限回 false、不寫入。
    internal static bool FitsOverlayData(Dictionary<string, JToken> dict, string key, JToken data)
    {
        var entry = key.Length + (data?.ToString(Formatting.None).Length ?? 0);
        if (entry > MaxOverlayDataEntryChars)
            return false;
        long total = entry;
        foreach (var kv in dict)
        {
            if (kv.Key == key)
                continue;
            total += kv.Key.Length + (kv.Value?.ToString(Formatting.None).Length ?? 0);
            if (total > MaxOverlayDataTotalChars)
                return false;
        }
        return true;
    }
}
