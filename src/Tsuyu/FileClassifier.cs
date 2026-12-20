using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tsuyu;

public sealed record FileClassificationResult(
    string FilePath,
    string FileName,
    long SizeBytes,
    string Label,
    string Group,
    string MimeType,
    double Score,
    bool IsText,
    string TsuyuType,
    string SuggestedCollection,
    List<string> SuggestedTags,
    string Engine);

public sealed record DirectoryOrganizationEntry(
    string SourcePath,
    string TargetPath,
    string Subfolder,
    FileClassificationResult Classification);

public sealed record DirectoryOrganizationPlan(
    string SourceDirectory,
    List<DirectoryOrganizationEntry> Entries,
    Dictionary<string, int> SummaryBySubfolder);

public sealed record DirectoryOrganizationResult(
    string SourceDirectory,
    int MovedCount,
    int SkippedCount,
    List<string> Errors,
    List<(string Source, string Target)> MovedFiles);

public static class FileClassifier
{
    private const int BatchSize = 100;
    private const int MagikaTimeoutSeconds = 15;
    private const int HeaderSampleBytes = 512;

    private static readonly HashSet<string> ImageLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpeg", "jpg", "gif", "webp", "svg", "bmp", "ico", "avif", "tiff", "tif", "heic", "heif", "figma",
    };

    private static readonly HashSet<string> DesignLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "svg", "figma", "psd", "ai", "sketch", "xd", "eps", "blender", "xcf",
    };

    private static readonly HashSet<string> VideoLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp4", "mkv", "webm", "mov", "avi", "flv", "wmv", "m4v", "mpeg", "mpg", "3gp",
    };

    private static readonly HashSet<string> AudioLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "wav", "ogg", "flac", "m4a", "m4b", "aac", "opus", "midi", "wma",
    };

    private static readonly HashSet<string> DocumentLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "epub", "doc", "docx", "ppt", "pptx", "xls", "xlsx", "odt", "ods", "odp", "rtf", "mobi", "azw3",
    };

    private static readonly HashSet<string> NoteLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "markdown", "md", "txt", "rst", "org", "asciidoc", "adoc",
    };

    private static readonly HashSet<string> DevLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "csharp", "cs", "python", "javascript", "typescript", "rust", "go", "golang",
        "java", "kotlin", "swift", "c", "cpp", "h", "hpp", "html", "css", "scss", "less",
        "sql", "shell", "bash", "zsh", "powershell", "json", "jsonl", "yaml", "yml",
        "toml", "ini", "xml", "dockerfile", "makefile", "gitignore", "patch", "diff",
        "ruby", "php", "perl", "lua", "r", "scala", "clojure", "elixir", "erlang",
        "haskell", "zig", "nix", "hcl", "terraform", "proto", "graphql", "vue", "svelte",
        "batch", "cmake",
    };

    private static readonly HashSet<string> ReadingLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "pdf", "epub", "markdown", "md", "doc", "docx", "odt", "rtf", "mobi", "azw3", "txt", "rst", "org", "asciidoc",
    };

    public static async Task<FileClassificationResult> ClassifyAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return BuildResult("", "unknown", "unknown", "application/octet-stream", 0.0, false, "heuristic", 0);
        }

        var batch = await ClassifyBatchAsync([filePath], ct);
        return batch.Count > 0 ? batch[0] : ClassifyHeuristic(filePath);
    }

    public static async Task<List<FileClassificationResult>> ClassifyBatchAsync(
        IEnumerable<string> filePaths,
        CancellationToken ct = default)
    {
        var orderedPaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFullPath(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (orderedPaths.Count == 0)
            return [];

        var results = new Dictionary<string, FileClassificationResult>(StringComparer.Ordinal);
        var existingPaths = orderedPaths.Where(File.Exists).ToList();

        var magikaBin = Environment.GetEnvironmentVariable("TSUYU_MAGIKA_BIN");
        if (string.IsNullOrWhiteSpace(magikaBin))
            magikaBin = "magika";

        bool magikaUnavailable = false;

        foreach (var chunk in existingPaths.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            if (magikaUnavailable)
                break;

            var parsed = await TryRunMagikaAsync(magikaBin, chunk, ct);
            if (parsed is null)
            {
                magikaUnavailable = true;
                break;
            }

            foreach (var item in parsed)
            {
                if (string.IsNullOrWhiteSpace(item.FilePath))
                    continue;

                var key = Path.GetFullPath(item.FilePath);
                if (chunk.Contains(key, StringComparer.Ordinal))
                {
                    results[key] = item;
                }
                else if (chunk.Length == 1 &&
                         string.Equals(Path.GetFileName(item.FilePath), Path.GetFileName(chunk[0]), StringComparison.Ordinal))
                {
                    results[chunk[0]] = item with { FilePath = chunk[0], FileName = Path.GetFileName(chunk[0]) };
                }
            }
        }

        var output = new List<FileClassificationResult>(orderedPaths.Count);
        foreach (var path in orderedPaths)
        {
            if (results.TryGetValue(path, out var classified))
                output.Add(classified);
            else
                output.Add(ClassifyHeuristic(path));
        }

        return output;
    }

    private static async Task<List<FileClassificationResult>?> TryRunMagikaAsync(
        string magikaBin,
        string[] paths,
        CancellationToken ct)
    {
        if (paths.Length == 0)
            return [];

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(MagikaTimeoutSeconds));

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = magikaBin,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--json");
            psi.ArgumentList.Add("--");
            foreach (var p in paths)
                psi.ArgumentList.Add(p);

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            await proc.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            _ = await stderrTask;

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                return null;

            var parsed = ParseMagikaJson(stdout);
            return parsed.Count > 0 ? parsed : null;
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses JSON output from google/magika CLI supporting both v0.6/v1.0+
    /// (<c>result.value.output</c> / <c>result.value.dl</c> / <c>result.value.score</c>)
    /// and legacy v0.5.x top-level (<c>output</c> / <c>dl</c>) schemas.
    /// </summary>
    public static List<FileClassificationResult> ParseMagikaJson(string json)
    {
        var list = new List<FileClassificationResult>();
        if (string.IsNullOrWhiteSpace(json))
            return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var elem in root.EnumerateArray())
                {
                    var item = ParseMagikaEntry(elem);
                    if (item is not null)
                        list.Add(item);
                }
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                var item = ParseMagikaEntry(root);
                if (item is not null)
                    list.Add(item);
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return list;
    }

    private static FileClassificationResult? ParseMagikaEntry(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return null;

        var path = GetStringProperty(entry, "path") ?? "";
        double score = 0.0;
        JsonElement? typeObj = null;

        // Schema A: Magika v0.6 / v1.0+ -> { path, result: { status: "ok", value: { output: {...}, dl: {...}, score: ... } } }
        if (entry.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Object)
        {
            var status = GetStringProperty(resultEl, "status");
            if (!string.IsNullOrEmpty(status) && !string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                return null;

            if (resultEl.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.Object)
            {
                score = GetDoubleProperty(valueEl, "score") ?? 0.0;
                if (valueEl.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.Object)
                    typeObj = outEl;
                else if (valueEl.TryGetProperty("dl", out var dlEl) && dlEl.ValueKind == JsonValueKind.Object)
                    typeObj = dlEl;
            }
        }

        // Schema B: Legacy / top-level -> { path, output: {...}, dl: {...}, score?: ... }
        if (typeObj is null)
        {
            score = GetDoubleProperty(entry, "score") ?? score;
            if (entry.TryGetProperty("output", out var topOut) && topOut.ValueKind == JsonValueKind.Object)
                typeObj = topOut;
            else if (entry.TryGetProperty("dl", out var topDl) && topDl.ValueKind == JsonValueKind.Object)
                typeObj = topDl;
        }

        if (typeObj is not JsonElement t)
            return null;

        var label = GetStringProperty(t, "label")
                    ?? GetStringProperty(t, "ct_label")
                    ?? "unknown";
        var group = GetStringProperty(t, "group") ?? "unknown";
        var mime = GetStringProperty(t, "mime_type") ?? "application/octet-stream";
        var isText = GetBoolProperty(t, "is_text") ?? IsLikelyTextMime(mime);
        if (score <= 0.0)
            score = GetDoubleProperty(t, "score") ?? 0.0;

        long sizeBytes = 0;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try { sizeBytes = new FileInfo(path).Length; }
            catch { sizeBytes = 0; }
        }

        return BuildResult(path, label, group, mime, score, isText, "magika", sizeBytes);
    }

    public static FileClassificationResult ClassifyHeuristic(string filePath)
    {
        var fullPath = string.IsNullOrWhiteSpace(filePath) ? "" : filePath;
        long sizeBytes = 0;
        byte[] header = [];

        if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
        {
            try
            {
                var fi = new FileInfo(fullPath);
                sizeBytes = fi.Length;
                int toRead = (int)Math.Min(HeaderSampleBytes, fi.Length);
                if (toRead > 0)
                {
                    header = new byte[toRead];
                    using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    int total = 0;
                    while (total < toRead)
                    {
                        int n = fs.Read(header, total, toRead - total);
                        if (n <= 0) break;
                        total += n;
                    }
                    if (total < toRead)
                        Array.Resize(ref header, total);
                }
            }
            catch
            {
                header = [];
            }
        }

        var ext = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant();

        // 1. Magic byte signatures take priority over extension
        if (header.Length > 0)
        {
            var magic = DetectMagicBytes(header, ext);
            if (magic is not null)
            {
                return BuildResult(
                    fullPath,
                    magic.Value.Label,
                    magic.Value.Group,
                    magic.Value.Mime,
                    magic.Value.Score,
                    magic.Value.IsText,
                    "heuristic",
                    sizeBytes);
            }
        }

        // 2. Extension mapping
        var extMatch = DetectByExtension(ext);
        if (extMatch is not null)
        {
            return BuildResult(
                fullPath,
                extMatch.Value.Label,
                extMatch.Value.Group,
                extMatch.Value.Mime,
                extMatch.Value.Score,
                extMatch.Value.IsText,
                "heuristic",
                sizeBytes);
        }

        // 3. UTF-8 text check on sample bytes
        if (header.Length > 0 && IsValidUtf8Text(header))
        {
            return BuildResult(fullPath, "txt", "text", "text/plain", 0.65, true, "heuristic", sizeBytes);
        }

        return BuildResult(fullPath, "unknown", "unknown", "application/octet-stream", 0.2, false, "heuristic", sizeBytes);
    }

    private static (string Label, string Group, string Mime, double Score, bool IsText)? DetectMagicBytes(
        byte[] h,
        string ext)
    {
        // PDF: %PDF-
        if (StartsWith(h, "%PDF-"u8))
            return ("pdf", "document", "application/pdf", 0.99, false);

        // PNG
        if (StartsWith(h, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
            return ("png", "image", "image/png", 0.99, false);

        // JPEG
        if (StartsWith(h, [0xFF, 0xD8, 0xFF]))
            return ("jpeg", "image", "image/jpeg", 0.98, false);

        // GIF
        if (StartsWith(h, "GIF87a"u8) || StartsWith(h, "GIF89a"u8))
            return ("gif", "image", "image/gif", 0.98, false);

        // WEBP: RIFF....WEBP
        if (h.Length >= 12 && StartsWith(h, "RIFF"u8) && h.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return ("webp", "image", "image/webp", 0.98, false);

        // WAV: RIFF....WAVE
        if (h.Length >= 12 && StartsWith(h, "RIFF"u8) && h.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            return ("wav", "audio", "audio/wav", 0.98, false);

        // SQLite: "SQLite format 3\0"
        if (StartsWith(h, "SQLite format 3\0"u8))
            return ("sqlite", "application", "application/x-sqlite3", 0.99, false);

        // ELF executable
        if (StartsWith(h, [0x7F, 0x45, 0x4C, 0x46]))
            return ("elf", "executable", "application/x-elf", 0.99, false);

        // GZIP
        if (StartsWith(h, [0x1F, 0x8B]))
            return ("gzip", "archive", "application/gzip", 0.97, false);

        // MP4 / M4A / MOV (ftyp at offset 4)
        if (h.Length >= 12 && h.AsSpan(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = Encoding.ASCII.GetString(h, 8, 4);
            if (brand.StartsWith("M4A", StringComparison.OrdinalIgnoreCase) ||
                brand.StartsWith("M4B", StringComparison.OrdinalIgnoreCase))
                return ("m4a", "audio", "audio/mp4", 0.95, false);

            return ("mp4", "video", "video/mp4", 0.96, false);
        }

        // MP3 (ID3 tag or MPEG frame sync)
        if (StartsWith(h, "ID3"u8) ||
            (h.Length >= 2 && h[0] == 0xFF && (h[1] == 0xFB || h[1] == 0xF3 || h[1] == 0xF2)))
            return ("mp3", "audio", "audio/mpeg", 0.95, false);

        // OGG
        if (StartsWith(h, "OggS"u8))
            return ("ogg", "audio", "audio/ogg", 0.96, false);

        // FLAC
        if (StartsWith(h, "fLaC"u8))
            return ("flac", "audio", "audio/flac", 0.97, false);

        // ZIP and ZIP-based containers (DOCX, XLSX, PPTX, EPUB, JAR)
        if (StartsWith(h, [0x50, 0x4B, 0x03, 0x04]) ||
            StartsWith(h, [0x50, 0x4B, 0x05, 0x06]) ||
            StartsWith(h, [0x50, 0x4B, 0x07, 0x08]))
        {
            return ext switch
            {
                "docx" => ("docx", "document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", 0.96, false),
                "xlsx" => ("xlsx", "document", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", 0.96, false),
                "pptx" => ("pptx", "document", "application/vnd.openxmlformats-officedocument.presentationml.presentation", 0.96, false),
                "epub" => ("epub", "document", "application/epub+zip", 0.96, false),
                "odt" => ("odt", "document", "application/vnd.oasis.opendocument.text", 0.95, false),
                "ods" => ("ods", "document", "application/vnd.oasis.opendocument.spreadsheet", 0.95, false),
                "jar" => ("jar", "archive", "application/java-archive", 0.95, false),
                _ => ("zip", "archive", "application/zip", 0.95, false),
            };
        }

        return null;
    }

    private static (string Label, string Group, string Mime, double Score, bool IsText)? DetectByExtension(string ext) =>
        ext switch
        {
            "md" or "markdown" => ("markdown", "text", "text/markdown", 0.9, true),
            "txt" or "log" => ("txt", "text", "text/plain", 0.85, true),
            "rst" => ("rst", "text", "text/x-rst", 0.85, true),
            "org" => ("org", "text", "text/org", 0.85, true),
            "csv" => ("csv", "text", "text/csv", 0.88, true),
            "json" or "jsonl" => ("json", "code", "application/json", 0.9, true),
            "yaml" or "yml" => ("yaml", "code", "application/x-yaml", 0.88, true),
            "toml" => ("toml", "code", "application/toml", 0.88, true),
            "ini" or "cfg" or "conf" or "env" => ("ini", "code", "text/plain", 0.8, true),
            "xml" => ("xml", "code", "application/xml", 0.88, true),
            "cs" => ("csharp", "code", "text/x-csharp", 0.9, true),
            "py" => ("python", "code", "text/x-python", 0.9, true),
            "js" or "mjs" or "cjs" or "jsx" => ("javascript", "code", "application/javascript", 0.9, true),
            "ts" or "tsx" => ("typescript", "code", "application/typescript", 0.9, true),
            "rs" => ("rust", "code", "text/x-rust", 0.9, true),
            "go" => ("go", "code", "text/x-go", 0.9, true),
            "html" or "htm" => ("html", "code", "text/html", 0.9, true),
            "css" or "scss" or "less" => ("css", "code", "text/css", 0.88, true),
            "sql" => ("sql", "code", "application/sql", 0.88, true),
            "sh" or "bash" or "zsh" => ("shell", "code", "application/x-sh", 0.88, true),
            "svg" => ("svg", "image", "image/svg+xml", 0.9, true),
            "fig" => ("figma", "image", "application/octet-stream", 0.85, false),
            "pdf" => ("pdf", "document", "application/pdf", 0.8, false),
            "epub" => ("epub", "document", "application/epub+zip", 0.8, false),
            "docx" => ("docx", "document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", 0.8, false),
            "xlsx" => ("xlsx", "document", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", 0.8, false),
            "pptx" => ("pptx", "document", "application/vnd.openxmlformats-officedocument.presentationml.presentation", 0.8, false),
            "png" => ("png", "image", "image/png", 0.78, false),
            "jpg" or "jpeg" => ("jpeg", "image", "image/jpeg", 0.78, false),
            "gif" => ("gif", "image", "image/gif", 0.78, false),
            "webp" => ("webp", "image", "image/webp", 0.78, false),
            "bmp" => ("bmp", "image", "image/bmp", 0.78, false),
            "ico" => ("ico", "image", "image/x-icon", 0.78, false),
            "avif" => ("avif", "image", "image/avif", 0.78, false),
            "mp4" => ("mp4", "video", "video/mp4", 0.78, false),
            "mkv" => ("mkv", "video", "video/x-matroska", 0.78, false),
            "webm" => ("webm", "video", "video/webm", 0.78, false),
            "mov" => ("mov", "video", "video/quicktime", 0.78, false),
            "avi" => ("avi", "video", "video/x-msvideo", 0.78, false),
            "mp3" => ("mp3", "audio", "audio/mpeg", 0.78, false),
            "wav" => ("wav", "audio", "audio/wav", 0.78, false),
            "ogg" => ("ogg", "audio", "audio/ogg", 0.78, false),
            "flac" => ("flac", "audio", "audio/flac", 0.78, false),
            "m4a" => ("m4a", "audio", "audio/mp4", 0.78, false),
            "opus" => ("opus", "audio", "audio/opus", 0.78, false),
            "zip" => ("zip", "archive", "application/zip", 0.78, false),
            "tar" => ("tar", "archive", "application/x-tar", 0.78, false),
            "gz" or "gzip" => ("gzip", "archive", "application/gzip", 0.78, false),
            "xz" => ("xz", "archive", "application/x-xz", 0.78, false),
            "7z" => ("7z", "archive", "application/x-7z-compressed", 0.78, false),
            _ => null,
        };

    private static FileClassificationResult BuildResult(
        string filePath,
        string label,
        string group,
        string mimeType,
        double score,
        bool isText,
        string engine,
        long sizeBytes)
    {
        var normLabel = NormalizeTag(label);
        if (string.IsNullOrEmpty(normLabel)) normLabel = "unknown";
        var normGroup = NormalizeTag(group);
        if (string.IsNullOrEmpty(normGroup)) normGroup = "unknown";
        var normMime = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType.Trim().ToLowerInvariant();

        var (tsuyuType, collection, tags) = MapClassification(normLabel, normGroup, normMime);
        var fileName = string.IsNullOrEmpty(filePath) ? "" : Path.GetFileName(filePath);

        return new FileClassificationResult(
            filePath,
            fileName,
            sizeBytes,
            normLabel,
            normGroup,
            normMime,
            Math.Clamp(score, 0.0, 1.0),
            isText,
            tsuyuType,
            collection,
            tags,
            engine);
    }

    public static (string TsuyuType, string SuggestedCollection, List<string> SuggestedTags) MapClassification(
        string label,
        string group,
        string mimeType)
    {
        string tsuyuType;
        if (group == "image" || mimeType.StartsWith("image/", StringComparison.Ordinal) || ImageLabels.Contains(label))
            tsuyuType = "image";
        else if (group == "video" || mimeType.StartsWith("video/", StringComparison.Ordinal) || VideoLabels.Contains(label))
            tsuyuType = "video";
        else if (group == "audio" || mimeType.StartsWith("audio/", StringComparison.Ordinal) || AudioLabels.Contains(label))
            tsuyuType = "audio";
        else if (group == "document" || DocumentLabels.Contains(label))
            tsuyuType = "document";
        else if (NoteLabels.Contains(label))
            tsuyuType = "note";
        else
            tsuyuType = "file";

        string collection;
        if (group == "code" || DevLabels.Contains(label))
            collection = "dev";
        else if (tsuyuType == "image" || DesignLabels.Contains(label))
            collection = "design";
        else if (group == "document" || ReadingLabels.Contains(label))
            collection = "reading";
        else
            collection = "unsorted";

        var tags = new List<string>();
        void AddTag(string candidate)
        {
            var t = NormalizeTag(candidate);
            if (string.IsNullOrEmpty(t) || t is "unknown" or "other" or "generic" or "file" or "application")
                return;
            if (!tags.Contains(t, StringComparer.Ordinal))
                tags.Add(t);
        }

        AddTag(tsuyuType);
        AddTag(group);
        AddTag(label);
        if (collection != "unsorted")
            AddTag(collection);

        if (tags.Count > 4)
            tags = tags.Take(4).ToList();

        return (tsuyuType, collection, tags);
    }

    /// <summary>
    /// Classifies all files in <paramref name="sourceDir"/> and builds a deterministic dry-run
    /// organization plan grouped into subfolders by typology. Does NOT move or modify any file.
    /// </summary>
    public static DirectoryOrganizationPlan OrganizeDirectoryPlan(string sourceDir, bool recursive = false)
    {
        if (string.IsNullOrWhiteSpace(sourceDir))
            throw new ArgumentException("Source directory is required.", nameof(sourceDir));

        var fullSource = Path.GetFullPath(sourceDir);
        if (!Directory.Exists(fullSource))
            throw new DirectoryNotFoundException($"Directory not found: {fullSource}");

        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(fullSource, "*", searchOption)
            .Select(Path.GetFullPath)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var classifications = files.Count == 0
            ? []
            : Task.Run(() => ClassifyBatchAsync(files)).GetAwaiter().GetResult();

        var entries = new List<DirectoryOrganizationEntry>(classifications.Count);
        var summary = new Dictionary<string, int>(StringComparer.Ordinal);
        var reservedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cls in classifications)
        {
            var subfolder = DetermineSubfolder(cls);
            var targetDir = Path.Combine(fullSource, subfolder);
            var candidate = Path.Combine(targetDir, cls.FileName);

            if (reservedTargets.Contains(candidate))
            {
                var stem = Path.GetFileNameWithoutExtension(cls.FileName);
                var ext = Path.GetExtension(cls.FileName);
                int idx = 2;
                while (reservedTargets.Contains(candidate))
                {
                    candidate = Path.Combine(targetDir, $"{stem} ({idx}){ext}");
                    idx++;
                }
            }

            reservedTargets.Add(candidate);
            entries.Add(new DirectoryOrganizationEntry(cls.FilePath, candidate, subfolder, cls));
            summary[subfolder] = summary.GetValueOrDefault(subfolder, 0) + 1;
        }

        return new DirectoryOrganizationPlan(fullSource, entries, summary);
    }

    /// <summary>
    /// Executes a plan produced by <see cref="OrganizeDirectoryPlan"/>, moving files into their
    /// target typology subfolders. Skips files that are already at their destination or when
    /// target exists and <paramref name="overwrite"/> is false.
    /// </summary>
    public static DirectoryOrganizationResult ApplyDirectoryOrganization(
        DirectoryOrganizationPlan plan,
        bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(plan);

        int moved = 0;
        int skipped = 0;
        var errors = new List<string>();
        var movedFiles = new List<(string Source, string Target)>();

        foreach (var entry in plan.Entries)
        {
            try
            {
                if (!File.Exists(entry.SourcePath))
                {
                    skipped++;
                    continue;
                }

                if (string.Equals(
                        Path.GetFullPath(entry.SourcePath),
                        Path.GetFullPath(entry.TargetPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }

                if (File.Exists(entry.TargetPath) && !overwrite)
                {
                    skipped++;
                    continue;
                }

                var targetDir = Path.GetDirectoryName(entry.TargetPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);

                File.Move(entry.SourcePath, entry.TargetPath, overwrite);
                moved++;
                movedFiles.Add((entry.SourcePath, entry.TargetPath));
            }
            catch (Exception ex)
            {
                errors.Add($"{entry.SourcePath} -> {entry.TargetPath}: {ex.Message}");
            }
        }

        return new DirectoryOrganizationResult(plan.SourceDirectory, moved, skipped, errors, movedFiles);
    }

    private static string DetermineSubfolder(FileClassificationResult cls)
    {
        if (cls.TsuyuType == "image") return "images";
        if (cls.TsuyuType == "video") return "videos";
        if (cls.TsuyuType == "audio") return "audio";
        if (cls.TsuyuType == "document") return "documents";
        if (cls.TsuyuType == "note") return "notes";
        if (cls.SuggestedCollection == "dev") return "code";
        if (cls.Group == "archive") return "archives";
        return "files";
    }

    private static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix) =>
        data.Length >= prefix.Length && data[..prefix.Length].SequenceEqual(prefix);

    private static bool IsValidUtf8Text(byte[] bytes)
    {
        // Reject null bytes immediately (binary indicator).
        foreach (var b in bytes)
        {
            if (b == 0x00)
                return false;
        }

        var span = bytes.AsSpan();
        string decoded;
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            decoded = strictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            if (bytes.Length < HeaderSampleBytes)
                return false;

            // Retry excluding up to 3 trailing bytes in case a UTF-8 char was sliced at the 512-byte boundary.
            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                decoded = strictUtf8.GetString(bytes.AsSpan(0, Math.Max(0, bytes.Length - 3)));
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        if (decoded.Length == 0)
            return false;

        int controlCount = 0;
        foreach (char c in decoded)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
                controlCount++;
        }

        return (double)controlCount / decoded.Length < 0.05;
    }

    private static bool IsLikelyTextMime(string mime) =>
        mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        mime.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        mime.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
        mime.Contains("yaml", StringComparison.OrdinalIgnoreCase) ||
        mime.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var lower = raw.Trim().ToLowerInvariant();
        lower = Regex.Replace(lower, @"[^a-z0-9]+", "-").Trim('-');
        return lower;
    }

    private static string? GetStringProperty(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    private static double? GetDoubleProperty(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v))
            return v;
        return null;
    }

    private static bool? GetBoolProperty(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
            return null;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}
