using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Tsuyu;

/// <summary>
/// Packages the Firefox WebExtension into `dist/tsuyu-firefox-*.xpi`.
/// </summary>
public static class ExtensionPacker
{
    public static string Pack(string? projectRoot = null)
    {
        var root = projectRoot ?? WebServer.LocateProjectRoot();
        var extDir = Path.Combine(root, "firefox-extension");
        var distDir = Path.Combine(root, "dist");

        var manifestPath = Path.Combine(extDir, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        if (manifest["manifest_version"]?.GetValue<int>() != 3)
            throw new TsuyuException("Expected Manifest V3 in firefox-extension/manifest.json");
        var version = manifest["version"]?.GetValue<string>() ?? "1.0.0";

        Directory.CreateDirectory(distDir);
        var xpiPath = Path.Combine(distDir, $"tsuyu-firefox-{version}.xpi");
        if (File.Exists(xpiPath)) File.Delete(xpiPath);

        using (var archive = ZipFile.Open(xpiPath, ZipArchiveMode.Create))
        {
            foreach (var filePath in Directory.EnumerateFiles(extDir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                if (Path.GetFileName(filePath).StartsWith('.')) continue;
                var rel = Path.GetRelativePath(extDir, filePath).Replace('\\', '/');
                archive.CreateEntryFromFile(filePath, rel, CompressionLevel.Optimal);
            }
        }

        return xpiPath;
    }
}
