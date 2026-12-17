using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace WorkshopModManager;

internal static class SteamWorkshopLink
{
    // 输入可以是项目编号、工坊网页地址或 Steam 客户端链接。打开页面时重新按编号生成地址。
    public static bool TryReadId(string text, out ulong id)
    {
        text = text.Trim();
        if (TryReadNumber(text, out id))
            return true;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || !url.IsDefaultPort || url.UserInfo.Length > 0)
            return false;

        if (url.Scheme == "steam" && url.Host == "url" &&
            url.AbsolutePath.StartsWith("/CommunityFilePage/", StringComparison.OrdinalIgnoreCase))
            return TryReadNumber(url.AbsolutePath["/CommunityFilePage/".Length..], out id);

        if (url.Scheme is not ("https" or "http") || url.IdnHost is not ("steamcommunity.com" or "www.steamcommunity.com") ||
            url.AbsolutePath.TrimEnd('/') is not ("/sharedfiles/filedetails" or "/workshop/filedetails"))
            return false;

        var parameters = url.Query.TrimStart('?').Split('&');
        var ids = parameters.Where(part => part.StartsWith("id=", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return ids.Length == 1 && TryReadNumber(Uri.UnescapeDataString(ids[0][3..]), out id);
    }

    private static bool TryReadNumber(string text, out ulong id) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    public static string ClientAddress(ulong id) => FormattableString.Invariant($"steam://url/CommunityFilePage/{id}");

    public static void Open(ulong id)
    {
        // Windows 没有可用的 Steam 协议处理器时，让用户从 Steam 社区网页继续。
        try
        {
            using var client = Process.Start(new ProcessStartInfo(ClientAddress(id)) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            var address = FormattableString.Invariant($"https://steamcommunity.com/sharedfiles/filedetails/?id={id}");
            using var browser = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
        }
    }
}
