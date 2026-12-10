using System.Text.RegularExpressions;
namespace Airhand.WinUI;
internal readonly record struct ConnectionShare(string Code, string? Pairing)
{
    internal static ConnectionShare Parse(string text)
    {
        if (text.Length > 8192) throw new FormatException("连接信息过长");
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
            if (uri.Host != "connect" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 || (uri.AbsolutePath != "" && uri.AbsolutePath != "/")) throw new FormatException("无效的连接邀请");
            var fields = new Dictionary<string, string>();
            foreach (string parameter in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = parameter.Split('=', 2);
                string key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
                string field = Uri.UnescapeDataString((parts.Length == 2 ? parts[1] : "").Replace('+', ' '));
                if (key is not ("code" or "pairing") || !fields.TryAdd(key, field)) throw new FormatException("邀请包含重复或不支持的参数");
            }
            if (!fields.TryGetValue("code", out code!)) throw new FormatException("邀请缺少控制码");
            fields.TryGetValue("pairing", out pairing);
        }
        else
        {
            if (!Regex.IsMatch(value, @"^[\d\s-]+$", RegexOptions.CultureInvariant)) throw new FormatException("无效的连接信息");
            string digits = Regex.Replace(value, @"[\s-]", "");
            if (digits.Length is not (6 or 12)) throw new FormatException("需要六位控制码，或十二位控制码及配对码");
            code = digits[..6]; pairing = digits.Length == 12 ? digits[6..] : null;
        }
        if (!Regex.IsMatch(code, "^[1-9][0-9]{5}$") || pairing is not null && !Regex.IsMatch(pairing, "^[0-9]{6}$")) throw new FormatException("控制码或配对码格式不正确");
        return new ConnectionShare(code, pairing);
    }
}
