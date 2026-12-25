using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace GithubReleaseWatch;

/// <summary>配置读写；先完整写入临时文件，再原子替换，避免中断留下半份 JSON。</summary>
public static class ConfigStore
{
    private static readonly string DefaultPath = Path.Combine(AppContext.BaseDirectory, "config.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static string? LastError { get; private set; }

    public static AppConfig Load(string? path = null)
    {
        path ??= DefaultPath;
        LastError = null;
        try
        {
            var config = JsonSerializer.Deserialize<AppConfig>(ReadOrCreate(path), JsonOptions) ?? new();
            config.Repos ??= new();
            config.Repos = config.Repos.Where(r => r != null).ToList();
            foreach (var repo in config.Repos)
            {
                repo.Owner ??= "";
                repo.Repo ??= "";
                repo.Url ??= "";
                repo.CurrentVersion ??= "";
                if (GitHubRepository.TryParse(repo.Url, out var parsed))
                {
                    repo.Owner = parsed.Owner;
                    repo.Repo = parsed.Name;
                    repo.Url = parsed.Url;
                }
            }
            if (config.Proxy?.ValidationError() is { } proxyError)
            {
                config.Proxy.Enabled = false;
                LastError = $"代理配置无效，已暂时停用：{proxyError}";
            }
            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LastError = $"配置读取失败：{ex.Message}";
            Trace.WriteLine(LastError);
            // 避免随后保存默认设置时覆盖唯一一份损坏配置。
            try { File.Copy(path, path + $".corrupt-{Guid.NewGuid():N}"); }
            catch (Exception backupError) { Trace.WriteLine($"[ConfigStore] Backup: {backupError.Message}"); }
            return new();
        }
    }

    private static string ReadOrCreate(string path)
    {
        if (File.Exists(path)) return File.ReadAllText(path);

        using var stream = typeof(ConfigStore).Assembly.GetManifestResourceStream("DefaultConfig.json")
            ?? throw new IOException("内置默认配置缺失。");
        using var reader = new StreamReader(stream);
        string defaults = reader.ReadToEnd();
        try { WriteAtomically(path, defaults, overwrite: false); }
        catch (IOException) when (File.Exists(path))
        {
            // 检查后已有其他进程创建了配置，直接使用它。
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastError = $"无法创建 config.json，暂用默认配置。请将程序放在可写目录。{ex.Message}";
            Trace.WriteLine(LastError);
        }
        return defaults;
    }

    public static bool Save(AppConfig config, string? path = null)
    {
        try
        {
            WriteAtomically(path ?? DefaultPath, JsonSerializer.Serialize(config, JsonOptions), overwrite: true);
            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LastError = $"配置保存失败：{ex.Message}";
            Trace.WriteLine(LastError);
            return false;
        }
    }

    private static void WriteAtomically(string path, string content, bool overwrite)
    {
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) { Trace.WriteLine($"[ConfigStore] Cleanup: {ex.Message}"); }
        }
    }
}
