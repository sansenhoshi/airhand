using System.Net.Http.Headers;
using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record ReleaseCheckResult(bool HasUpdate, string LatestTag, Uri DownloadUri);

internal static class UpdateChecker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    internal static async Task<ReleaseCheckResult> CheckLatestAsync(string repo, string currentVersionText, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        if (!TryParseVersion(currentVersionText, out var currentVersion))
            throw new FormatException(L.Text("无法识别当前版本号。", "Could not identify the current version number."));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Airhand", currentVersion.ToString()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await Http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException(L.Text("更新仓库不可访问，或尚无公开发布。", "The update repository is unavailable or has no public releases."));
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = document.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!TryParseVersion(tag, out var latestVersion))
            throw new FormatException(L.Text("无法识别 GitHub 发布的版本号。", "Could not identify the GitHub release version number."));
        Uri? download = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out var name) ||
                    name.GetString()?.EndsWith("-windows-x64-setup.exe", StringComparison.OrdinalIgnoreCase) != true ||
                    !asset.TryGetProperty("browser_download_url", out var url)) continue;
                download = GitHubLink(url.GetString(), repo, "/releases/download/");
                if (download is not null) break;
            }
        }
        if (download is null && root.TryGetProperty("html_url", out var releasePage))
            download = GitHubLink(releasePage.GetString(), repo, "/releases/tag/");
        download ??= new Uri($"https://github.com/{repo}/releases/latest");
        return new ReleaseCheckResult(latestVersion > currentVersion, tag, download);
    }

    private static Uri? GitHubLink(string? text, string repo, string prefix) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host == "github.com" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.AbsolutePath.StartsWith("/" + repo + prefix, StringComparison.OrdinalIgnoreCase) ? uri : null;

    private static bool TryParseVersion(string raw, out Version version)
    {
        string value = raw.Trim().TrimStart('v', 'V');
        int suffix = value.IndexOfAny(['-', '+']);
        if (Version.TryParse(suffix >= 0 ? value[..suffix] : value, out var parsed))
        {
            version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0));
            return true;
        }
        version = new Version();
        return false;
    }
}
