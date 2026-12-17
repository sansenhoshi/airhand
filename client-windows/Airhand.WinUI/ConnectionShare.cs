using System.Text.RegularExpressions;
namespace Airhand.WinUI;
internal readonly record struct ConnectionShare(string Code, string? Pairing)
{
    internal static ConnectionShare Parse(string text)
    {
        if (text.Length > 8192) throw new FormatException(L.Text("连接信息过长", "The connection information is too long"));
        string value = text.Trim().TrimStart('\uFEFF');
        if (!value.StartsWith("airhand://", StringComparison.Ordinal))
        {
            var embedded = Regex.Match(value, @"airhand://connect(?:\?[^\s""'<>]+)?", RegexOptions.CultureInvariant);
            if (embedded.Success) value = embedded.Value;
        }
        string code; string? pairing = null;
        if (value.StartsWith("airhand://", StringComparison.Ordinal))
        {
            var uri = new Uri(value);
            if (uri.Host != "connect" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 || (uri.AbsolutePath != "" && uri.AbsolutePath != "/")) throw new FormatException(L.Text("无效的连接邀请", "Invalid connection invitation"));
            var fields = new Dictionary<string, string>();
            foreach (string parameter in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = parameter.Split('=', 2);
                string key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
                string field = Uri.UnescapeDataString((parts.Length == 2 ? parts[1] : "").Replace('+', ' '));
                if (key is not ("code" or "pairing") || !fields.TryAdd(key, field)) throw new FormatException(L.Text("邀请包含重复或不支持的参数", "The invitation contains a duplicate or unsupported parameter"));
            }
            if (!fields.TryGetValue("code", out code!)) throw new FormatException(L.Text("邀请缺少控制码", "The invitation has no control code"));
            fields.TryGetValue("pairing", out pairing);
        }
        else
        {
            if (!Regex.IsMatch(value, @"^[\d\s-]+$", RegexOptions.CultureInvariant)) throw new FormatException(L.Text("无效的连接信息", "Invalid connection information"));
            string digits = Regex.Replace(value, @"[\s-]", "");
            if (digits.Length is not (6 or 12)) throw new FormatException(L.Text("需要六位控制码，或十二位控制码及配对码", "Enter the 6-digit control code, or the 6-digit control code followed by the 6-digit pairing code"));
            code = digits[..6]; pairing = digits.Length == 12 ? digits[6..] : null;
        }
        if (!Regex.IsMatch(code, "^[1-9][0-9]{5}$") || pairing is not null && !Regex.IsMatch(pairing, "^[0-9]{6}$")) throw new FormatException(L.Text("控制码或配对码格式不正确", "Invalid control code or pairing code"));
        return new ConnectionShare(code, pairing);
    }
}
