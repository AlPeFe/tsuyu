using System.Text;
using System.Text.Json;

namespace Tsuyu;

/// <summary>
/// Persistent runtime configuration saved in `{TSUYU_DATA_DIR}/server-settings.json` (mode 0600 on Unix)
/// so first-run setup works from the browser with zero required `.env` files.
/// Explicit environment variables always take precedence when set.
/// </summary>
public sealed class RuntimeSettings
{
    /// <summary>
    /// Official public GitHub OAuth App Client ID for Tsuyu (Device Flow enabled, no client secret).
    /// Can be overridden via TSUYU_GITHUB_CLIENT_ID if self-hosting a custom OAuth App.
    /// </summary>
    public const string DefaultGitHubClientId = "Ov23liRGrG1Ov8Qcx8FJ";

    public string StorageMode { get; set; } = ""; // "" (unconfigured) | "local" | "github"
    public string LocalVaultPath { get; set; } = "";
    public string GitHubRepo { get; set; } = "";
    public string GitHubBranch { get; set; } = "main";
    public string GitHubToken { get; set; } = "";
    public string GitHubClientId { get; set; } = DefaultGitHubClientId;
    public string ApiKey { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ApiKeyLockedByEnv { get; set; }

    public static string ResolveDataDir(string? dataDirOverride = null)
    {
        var env = dataDirOverride ?? Environment.GetEnvironmentVariable("TSUYU_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env.Trim());
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrWhiteSpace(home) ? Directory.GetCurrentDirectory() : home, ".tsuyu");
    }

    public static string SettingsFilePath(string? dataDirOverride = null) =>
        Path.Combine(ResolveDataDir(dataDirOverride), "server-settings.json");

    public static RuntimeSettings LoadFromDisk(string? dataDirOverride = null)
    {
        var path = SettingsFilePath(dataDirOverride);
        if (!File.Exists(path)) return new RuntimeSettings();
        try
        {
            return JsonSerializer.Deserialize<RuntimeSettings>(File.ReadAllText(path), JsonDefaults.Indented)
                   ?? new RuntimeSettings();
        }
        catch
        {
            return new RuntimeSettings();
        }
    }

    public static RuntimeSettings LoadEffective(string? dataDirOverride = null)
    {
        var s = LoadFromDisk(dataDirOverride);
        var dataDir = ResolveDataDir(dataDirOverride);

        var envStorage = Environment.GetEnvironmentVariable("TSUYU_STORAGE")?.Trim().ToLowerInvariant();
        var envRepo = Environment.GetEnvironmentVariable("TSUYU_REPO")?.Trim();
        var envToken = Environment.GetEnvironmentVariable("TSUYU_GITHUB_TOKEN")?.Trim();
        var envBranch = Environment.GetEnvironmentVariable("TSUYU_BRANCH")?.Trim();
        var envApiKey = Environment.GetEnvironmentVariable("TSUYU_API_KEY")?.Trim();
        var envClientId = Environment.GetEnvironmentVariable("TSUYU_GITHUB_CLIENT_ID")?.Trim();
        var envLocalPath = Environment.GetEnvironmentVariable("TSUYU_LOCAL_VAULT_DIR")?.Trim();

        if (!string.IsNullOrEmpty(envClientId)) s.GitHubClientId = envClientId;
        if (string.IsNullOrWhiteSpace(s.GitHubClientId)) s.GitHubClientId = DefaultGitHubClientId;
        if (!string.IsNullOrEmpty(envApiKey))
        {
            s.ApiKey = envApiKey;
            s.ApiKeyLockedByEnv = true;
        }
        if (!string.IsNullOrEmpty(envBranch)) s.GitHubBranch = envBranch;
        if (!string.IsNullOrEmpty(envLocalPath)) s.LocalVaultPath = envLocalPath;

        if (envStorage == "local")
        {
            s.StorageMode = "local";
            if (string.IsNullOrWhiteSpace(s.LocalVaultPath))
                s.LocalVaultPath = Path.Combine(dataDir, "vault");
        }
        else if (!string.IsNullOrEmpty(envRepo) && !string.IsNullOrEmpty(envToken))
        {
            s.StorageMode = "github";
            s.GitHubRepo = envRepo;
            s.GitHubToken = envToken;
        }

        if (string.IsNullOrWhiteSpace(s.LocalVaultPath))
            s.LocalVaultPath = Path.Combine(dataDir, "vault");
        if (string.IsNullOrWhiteSpace(s.GitHubBranch))
            s.GitHubBranch = "main";

        return s;
    }

    public bool IsConfigured =>
        (StorageMode.Equals("local", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(LocalVaultPath))
        || (StorageMode.Equals("github", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(GitHubRepo)
            && GitHubRepo.Contains('/')
            && !string.IsNullOrWhiteSpace(GitHubToken));

    public void SaveToDisk(string? dataDirOverride = null)
    {
        var path = SettingsFilePath(dataDirOverride);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        var jsonBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            .GetBytes(JsonSerializer.Serialize(this, JsonDefaults.Indented) + "\n");
        if (!OperatingSystem.IsWindows())
        {
            var opts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var fs = new FileStream(tmp, opts))
                fs.Write(jsonBytes, 0, jsonBytes.Length);
        }
        else
        {
            File.WriteAllBytes(tmp, jsonBytes);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public IVaultStore CreateStore()
    {
        if (StorageMode.Equals("local", StringComparison.OrdinalIgnoreCase))
            return new LocalVaultStore(LocalVaultPath);

        if (StorageMode.Equals("github", StringComparison.OrdinalIgnoreCase))
        {
            var parts = GitHubRepo.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
                throw new TsuyuException("TSUYU_REPO debe tener el formato propietario/repositorio.");
            var apiBase = Environment.GetEnvironmentVariable("TSUYU_GITHUB_API") ?? "https://api.github.com";
            return new GitHubVaultStore(parts[0], parts[1], GitHubToken, GitHubBranch, apiBase);
        }

        throw new TsuyuException("Tsuyu aún no está configurado. Completa el asistente inicial.");
    }
}
