using System.Text.Json;

namespace Airhand.WinUI;

// Path and atomic-write helpers shared by preferences and the device snapshot cache.
internal static class LocalFileStore
{
    internal static void EnsureRegularPath(string path)
    {
        for (string? p = Path.GetFullPath(path); p is not null; p = Path.GetDirectoryName(p))
            if ((File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(L.Text("设置路径不能包含符号链接或重解析点", "The settings path cannot contain symbolic links or reparse points."));
    }
    internal static async Task WriteAtomicAsync<T>(string path, T value)
    {
        EnsureRegularPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            { await JsonSerializer.SerializeAsync(stream, value, new JsonSerializerOptions { WriteIndented = true }); await stream.FlushAsync(); stream.Flush(true); }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
