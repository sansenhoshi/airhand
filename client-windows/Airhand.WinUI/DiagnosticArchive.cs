using System.IO.Compression;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Airhand.WinUI;

internal static class DiagnosticArchive
{
    private sealed record Source(string Root, string Prefix, string Pattern, int Limit, long MaxBytes, bool GroupParts = false);
    private sealed record Candidate(string Path, string EntryName, long MaxBytes);
    private sealed record ExportedFile(string Name, long Lines, long FilteredLines, long Bytes);
    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private static readonly Regex DisplaySwitchName = new(
        @"^display-switch-\d{8}-\d{6}-\d{3}-p\d+-[a-f0-9]{32}(?:\.part\d+)?\.jsonl$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex NetworkPathName = new(
        @"^network-path-\d+-p\d+\.jsonl$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HostVideoName = new(
        @"^host-video(?:\.previous)?\.jsonl$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DisplayPartSuffix = new(
        @"\.part\d+\.jsonl$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static async Task<string> ExportAsync(
        string destination,
        string controllerDirectory,
        string hostDirectory,
        DateTimeOffset? sinceUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(controllerDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostDirectory);

        string destinationPath = Path.GetFullPath(destination);
        string destinationDirectory = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(destinationDirectory);

        var sources = new[]
        {
            new Source(controllerDirectory, "controller", "display-switch-*.jsonl", 5, 17L * 1024 * 1024, GroupParts: true),
            new Source(controllerDirectory, "controller", "network-path-*.jsonl", 5, 9L * 1024 * 1024),
            new Source(hostDirectory, "host", "host-video*.jsonl", 2, 4L * 1024 * 1024)
        };
        List<Candidate> candidates = SelectCandidates(sources);
        if (candidates.Count == 0)
            throw NoLogsFound();

        var exported = new List<ExportedFile>();
        DateTimeOffset exportStartedUtc = DateTimeOffset.UtcNow;
        bool createdDestination = false;
        try
        {
            await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            createdDestination = true;
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (Candidate candidate in candidates)
                {
                    ExportedFile? item = await AddFileAsync(archive, candidate, sinceUtc);
                    if (item is not null)
                        exported.Add(item);
                }

                if (exported.Count == 0)
                    throw NoLogsInRange();

                var manifest = new
                {
                    schema = 1,
                    exportedAtUtc = exportStartedUtc,
                    sinceUtc,
                    files = exported.Select(file => new
                    {
                        file.Name,
                        file.Lines,
                        file.FilteredLines,
                        file.Bytes
                    })
                };
                ZipArchiveEntry manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var manifestStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifest, cancellationToken: CancellationToken.None);
            }
            await output.FlushAsync();
        }
        catch
        {
            if (createdDestination)
                TryDelete(destinationPath);
            throw;
        }

        return destinationPath;
    }

    private static List<Candidate> SelectCandidates(IReadOnlyList<Source> sources)
    {
        var result = new List<Candidate>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Source source in sources)
        {
            string? root = SafeDirectory(source.Root);
            if (root is null)
                continue;

            IEnumerable<string> pathsInRoot;
            try
            {
                pathsInRoot = Directory.EnumerateFiles(root, source.Pattern, SearchOption.TopDirectoryOnly).ToArray();
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            var files = new List<FileInfo>();
            foreach (string path in pathsInRoot)
            {
                try
                {
                    var file = new FileInfo(path);
                    file.Refresh();
                    if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        file.Length > source.MaxBytes || !Matches(source, file.Name))
                        continue;
                    files.Add(file);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            IEnumerable<FileInfo> selected = source.GroupParts
                ? SelectRecentGroups(files, source.Limit)
                : files.OrderByDescending(file => file.LastWriteTimeUtc).Take(source.Limit);

            foreach (FileInfo file in selected)
            {
                string fullPath = Path.GetFullPath(file.FullName);
                if (!paths.Add(fullPath))
                    continue;
                result.Add(new Candidate(fullPath, $"{source.Prefix}/{file.Name}", source.MaxBytes));
            }
        }

        return result;
    }

    private static IEnumerable<FileInfo> SelectRecentGroups(IEnumerable<FileInfo> files, int limit)
    {
        var groups = files
            .GroupBy(file => DisplayPartSuffix.Replace(file.Name, ".jsonl"), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(file => file.LastWriteTimeUtc).Take(2).ToArray())
            .OrderByDescending(group => group[0].LastWriteTimeUtc)
            .Take(limit);

        foreach (FileInfo[] group in groups)
            foreach (FileInfo file in group)
                yield return file;
    }

    private static bool Matches(Source source, string name) => source.Prefix switch
    {
        "controller" when source.GroupParts => DisplaySwitchName.IsMatch(name),
        "controller" => NetworkPathName.IsMatch(name),
        "host" => HostVideoName.IsMatch(name),
        _ => false
    };

    private static async Task<ExportedFile?> AddFileAsync(ZipArchive archive, Candidate candidate, DateTimeOffset? sinceUtc)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(candidate.Path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return null;

            await using var input = new FileStream(candidate.Path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length > candidate.MaxBytes)
                return null;

            byte[] snapshot = await ReadSnapshotAsync(input, (int)input.Length);
            if (snapshot.Length == 0)
                return null;

            if (sinceUtc is null)
                return await CopyWholeFileAsync(archive, candidate, snapshot);

            return await CopyRecentLinesAsync(archive, candidate, snapshot, sinceUtc.Value.ToUniversalTime());
        }
        catch (FileNotFoundException)
        {
            // The diagnostic writer may rotate the file while it is exported.
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static async Task<byte[]> ReadSnapshotAsync(Stream input, int length)
    {
        var snapshot = new byte[length];
        int offset = 0;
        while (offset < snapshot.Length)
        {
            int read = await input.ReadAsync(snapshot.AsMemory(offset));
            if (read == 0)
                break;
            offset += read;
        }
        return offset == snapshot.Length ? snapshot : snapshot[..offset];
    }

    private static async Task<ExportedFile?> CopyWholeFileAsync(ZipArchive archive, Candidate candidate, byte[] snapshot)
    {
        ZipArchiveEntry entry = archive.CreateEntry(candidate.EntryName, CompressionLevel.Fastest);
        await using Stream output = entry.Open();
        long lines = 0;
        foreach (byte value in snapshot)
            if (value == (byte)'\n')
                ++lines;
        if (snapshot.Length > 0 && snapshot[^1] != (byte)'\n')
            ++lines;
        await output.WriteAsync(snapshot);
        return new ExportedFile(candidate.EntryName, lines, 0, snapshot.Length);
    }

    private static async Task<ExportedFile?> CopyRecentLinesAsync(
        ZipArchive archive,
        Candidate candidate,
        byte[] snapshot,
        DateTimeOffset sinceUtc)
    {
        ZipArchiveEntry? entry = null;
        Stream? output = null;
        long included = 0;
        long filtered = 0;
        long bytes = 0;
        using var memory = new MemoryStream(snapshot, writable: false);
        using var reader = new StreamReader(memory, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 16 * 1024, leaveOpen: true);

        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.Length == 0)
                    continue;

                if (!IsRecentRecord(line, sinceUtc))
                {
                    ++filtered;
                    continue;
                }

                entry ??= archive.CreateEntry(candidate.EntryName, CompressionLevel.Fastest);
                output ??= entry.Open();
                byte[] encoded = Encoding.UTF8.GetBytes(line);
                await output.WriteAsync(encoded);
                await output.WriteAsync(NewLine);
                ++included;
                bytes += encoded.Length + 1;
            }
        }
        finally
        {
            if (output is not null)
                await output.DisposeAsync();
        }

        return included == 0 ? null : new ExportedFile(candidate.EntryName, included, filtered, bytes);
    }

    private static bool IsRecentRecord(string line, DateTimeOffset sinceUtc)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("timestampUtc", out JsonElement timestampUtc) &&
                timestampUtc.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(timestampUtc.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset parsedUtc))
                return parsedUtc.ToUniversalTime() >= sinceUtc;

            if (root.TryGetProperty("timestampMs", out JsonElement timestampMs) &&
                timestampMs.ValueKind == JsonValueKind.Number && timestampMs.TryGetInt64(out long milliseconds))
                return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) >= sinceUtc;

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static string? SafeDirectory(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
            var current = new DirectoryInfo(fullPath);
            while (current is not null)
            {
                current.Refresh();
                if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    return null;
                current = current.Parent;
            }
            return fullPath;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private static Exception NoLogsFound() => new InvalidOperationException(
        L.Text("未找到可导出的调试日志。请开启调试模式并重现问题后重试。", "No diagnostic logs are available. Enable debug mode, reproduce the issue, and try again."));

    private static Exception NoLogsInRange() => new InvalidOperationException(
        L.Text("选定时间范围内没有可导出的调试记录。请扩大时间范围后重试。", "No diagnostic records are available in the selected time range. Widen the time range and try again."));

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
