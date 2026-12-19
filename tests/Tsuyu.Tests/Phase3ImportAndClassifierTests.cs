using System.Text;
using Tsuyu;
using Xunit;

namespace Tsuyu.Tests;

public sealed class Phase3ImportAndClassifierTests : IDisposable
{
    private readonly string _tempDir;

    public Phase3ImportAndClassifierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tsuyu-p3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on temp directories
        }
    }

    [Fact]
    public void ParseMagikaJson_V06AndV10Schema_ParsesCorrectly()
    {
        const string json = """
            [
              {
                "path": "/tmp/example/app.py",
                "result": {
                  "status": "ok",
                  "value": {
                    "dl": {
                      "label": "python",
                      "group": "code",
                      "mime_type": "text/x-python",
                      "is_text": true
                    },
                    "output": {
                      "label": "python",
                      "group": "code",
                      "mime_type": "text/x-python",
                      "is_text": true
                    },
                    "score": 0.994
                  }
                }
              },
              {
                "path": "/tmp/example/photo.png",
                "result": {
                  "status": "ok",
                  "value": {
                    "output": {
                      "label": "png",
                      "group": "image",
                      "mime_type": "image/png",
                      "is_text": false
                    },
                    "score": 0.999
                  }
                }
              },
              {
                "path": "/tmp/example/broken.bin",
                "result": {
                  "status": "error"
                }
              }
            ]
            """;

        var results = FileClassifier.ParseMagikaJson(json);

        Assert.Equal(2, results.Count);

        var py = results[0];
        Assert.Equal("app.py", py.FileName);
        Assert.Equal("python", py.Label);
        Assert.Equal("code", py.Group);
        Assert.Equal("text/x-python", py.MimeType);
        Assert.Equal(0.994, py.Score, 3);
        Assert.True(py.IsText);
        Assert.Equal("file", py.TsuyuType);
        Assert.Equal("dev", py.SuggestedCollection);
        Assert.Equal("magika", py.Engine);
        Assert.Contains("python", py.SuggestedTags);

        var png = results[1];
        Assert.Equal("photo.png", png.FileName);
        Assert.Equal("png", png.Label);
        Assert.Equal("image", png.TsuyuType);
        Assert.Equal("design", png.SuggestedCollection);
        Assert.False(png.IsText);
        Assert.Equal("magika", png.Engine);
    }

    [Fact]
    public void ParseMagikaJson_LegacyV05TopLevelSchema_ParsesCorrectly()
    {
        const string json = """
            [
              {
                "path": "/tmp/paper.pdf",
                "dl": {
                  "ct_label": "pdf",
                  "score": 0.98,
                  "group": "document",
                  "mime_type": "application/pdf"
                },
                "output": {
                  "ct_label": "pdf",
                  "score": 1.0,
                  "group": "document",
                  "mime_type": "application/pdf"
                }
              },
              {
                "path": "/tmp/fallback_dl.md",
                "dl": {
                  "label": "markdown",
                  "group": "text",
                  "mime_type": "text/markdown",
                  "is_text": true,
                  "score": 0.92
                }
              }
            ]
            """;

        var results = FileClassifier.ParseMagikaJson(json);

        Assert.Equal(2, results.Count);
        Assert.Equal("pdf", results[0].Label);
        Assert.Equal("document", results[0].TsuyuType);
        Assert.Equal("reading", results[0].SuggestedCollection);
        Assert.Equal(1.0, results[0].Score, 3);
        Assert.Equal("magika", results[0].Engine);

        Assert.Equal("markdown", results[1].Label);
        Assert.Equal("note", results[1].TsuyuType);
        Assert.Equal("reading", results[1].SuggestedCollection);
        Assert.True(results[1].IsText);
    }

    [Fact]
    public void ClassifyHeuristic_DetectsMagicBytesAndExtensions()
    {
        // PDF header disguised with .bin extension
        var pdfPath = Path.Combine(_tempDir, "disguised.bin");
        File.WriteAllBytes(pdfPath, "%PDF-1.7\n%fake pdf content"u8.ToArray());

        // PNG header disguised with .txt extension
        var pngPath = Path.Combine(_tempDir, "image.txt");
        File.WriteAllBytes(pngPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);

        // Markdown note
        var mdPath = Path.Combine(_tempDir, "notes.md");
        File.WriteAllText(mdPath, "# Hello\n\nSome markdown text.");

        // Python script
        var pyPath = Path.Combine(_tempDir, "script.py");
        File.WriteAllText(pyPath, "print('hello tsuyu')\n");

        // JSON config
        var jsonPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(jsonPath, "{\"enabled\":true}");

        var pdf = FileClassifier.ClassifyHeuristic(pdfPath);
        Assert.Equal("pdf", pdf.Label);
        Assert.Equal("document", pdf.TsuyuType);
        Assert.Equal("reading", pdf.SuggestedCollection);
        Assert.Equal("heuristic", pdf.Engine);

        var png = FileClassifier.ClassifyHeuristic(pngPath);
        Assert.Equal("png", png.Label);
        Assert.Equal("image", png.TsuyuType);
        Assert.Equal("design", png.SuggestedCollection);
        Assert.False(png.IsText);

        var md = FileClassifier.ClassifyHeuristic(mdPath);
        Assert.Equal("markdown", md.Label);
        Assert.Equal("note", md.TsuyuType);
        Assert.Equal("reading", md.SuggestedCollection);
        Assert.True(md.IsText);

        var py = FileClassifier.ClassifyHeuristic(pyPath);
        Assert.Equal("python", py.Label);
        Assert.Equal("dev", py.SuggestedCollection);
        Assert.True(py.IsText);

        var json = FileClassifier.ClassifyHeuristic(jsonPath);
        Assert.Equal("json", json.Label);
        Assert.Equal("application/json", json.MimeType);
        Assert.Equal("dev", json.SuggestedCollection);
        Assert.True(json.IsText);
    }

    [Fact]
    public void OrganizeDirectoryPlan_IsDryRunAndDeterministic_ThenApplyMovesFiles()
    {
        var orgDir = Path.Combine(_tempDir, "messy");
        Directory.CreateDirectory(orgDir);

        File.WriteAllBytes(Path.Combine(orgDir, "report.pdf"), "%PDF-1.4\n"u8.ToArray());
        File.WriteAllBytes(Path.Combine(orgDir, "banner.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        File.WriteAllText(Path.Combine(orgDir, "main.py"), "x = 1\n");
        File.WriteAllText(Path.Combine(orgDir, "ideas.md"), "# Ideas\n\nBuild Tsuyu.");

        var plan = FileClassifier.OrganizeDirectoryPlan(orgDir, recursive: false);

        // Plan must be dry-run safe (all originals still in root folder)
        Assert.Equal(4, plan.Entries.Count);
        Assert.Equal(4, Directory.GetFiles(orgDir).Length);
        Assert.Equal(1, plan.SummaryBySubfolder["documents"]);
        Assert.Equal(1, plan.SummaryBySubfolder["images"]);
        Assert.Equal(1, plan.SummaryBySubfolder["code"]);
        Assert.Equal(1, plan.SummaryBySubfolder["notes"]);

        // Entries ordered deterministically by source path
        var orderedNames = plan.Entries.Select(e => e.Classification.FileName).ToList();
        Assert.Equal(["banner.png", "ideas.md", "main.py", "report.pdf"], orderedNames);

        // Apply actually moves files
        var applied = FileClassifier.ApplyDirectoryOrganization(plan);
        Assert.Equal(4, applied.MovedCount);
        Assert.Equal(0, applied.SkippedCount);
        Assert.Empty(applied.Errors);
        Assert.True(File.Exists(Path.Combine(orgDir, "documents", "report.pdf")));
        Assert.True(File.Exists(Path.Combine(orgDir, "images", "banner.png")));
        Assert.True(File.Exists(Path.Combine(orgDir, "code", "main.py")));
        Assert.True(File.Exists(Path.Combine(orgDir, "notes", "ideas.md")));
    }

    [Fact]
    public void ParseNetscapeHtml_PreservesNestedFoldersTagsDatesAndDescriptions()
    {
        const string html = """
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <META HTTP-EQUIV="Content-Type" CONTENT="text/html; charset=UTF-8">
            <TITLE>Bookmarks</TITLE>
            <H1>Bookmarks</H1>
            <DL><p>
                <DT><H3 ADD_DATE="1700000000">Tech</H3>
                <DL><p>
                    <DT><H3 ADD_DATE="1700000001">DotNet</H3>
                    <DL><p>
                        <DT><A HREF="https://learn.microsoft.com/dotnet" ADD_DATE="1700000100" TAGS="csharp, docs">DotNet Docs</A>
                        <DD>Official .NET 10 documentation &amp; guides
                    </DL><p>
                    <DT><A HREF="https://youtu.be/dQw4w9WgXcQ" ADD_DATE="1700000200">Cool Video</A>
                </DL><p>
                <DT><A HREF="javascript:alert(1)">Skip Me</A>
            </DL><p>
            """;

        Assert.Equal(ImportFormat.NetscapeHtml, UniversalImporter.DetectFormat("bookmarks.html", html));
        var items = UniversalImporter.ParseAuto("bookmarks.html", html);

        Assert.Equal(2, items.Count);

        var first = items[0];
        Assert.Equal("https://learn.microsoft.com/dotnet", first.Url);
        Assert.Equal("DotNet Docs", first.Title);
        Assert.Equal("Tech / DotNet", first.CollectionHint);
        Assert.Equal(["csharp", "docs"], first.Tags);
        Assert.Equal("Official .NET 10 documentation & guides", first.Excerpt);
        Assert.Equal("2023-11-14T22:15:00Z", first.CreatedIso);
        Assert.Equal("bookmark-import", first.Source);
        Assert.Equal("html", first.FileKind);

        var second = items[1];
        Assert.Equal("https://youtu.be/dQw4w9WgXcQ", second.Url);
        Assert.Equal("video", second.Type);
        Assert.Equal("Tech", second.CollectionHint);
    }

    [Fact]
    public void ParseInstagramExportJson_HandlesSavedPostsAndCollections()
    {
        const string savedPosts = """
            {
              "saved_saved_media": [
                {
                  "title": "design.studio",
                  "string_map_data": {
                    "Saved on": {
                      "href": "https://www.instagram.com/p/ABC123/",
                      "timestamp": 1710000000
                    }
                  }
                },
                {
                  "title": "reel.creator",
                  "string_map_data": {
                    "Saved on": {
                      "href": "https://www.instagram.com/reel/XYZ789/",
                      "timestamp": 1710003600
                    }
                  }
                }
              ]
            }
            """;

        Assert.Equal(ImportFormat.InstagramJson, UniversalImporter.DetectFormat("saved_posts.json", savedPosts));
        var posts = UniversalImporter.ParseAuto("saved_posts.json", savedPosts);

        Assert.Equal(2, posts.Count);
        Assert.Equal("https://www.instagram.com/p/ABC123/", posts[0].Url);
        Assert.Equal("image", posts[0].Type);
        Assert.Equal("instagram", posts[0].Source);
        Assert.Equal("2024-03-09T16:00:00Z", posts[0].CreatedIso);
        Assert.Equal("video", posts[1].Type);
        Assert.Contains("reel", posts[1].Tags);

        const string savedCollections = """
            {
              "saved_saved_collections": [
                {
                  "title": "COLLECTION",
                  "string_map_data": {
                    "Name": { "value": "Architecture" }
                  }
                },
                {
                  "string_map_data": {
                    "Name": {
                      "value": "arch.daily",
                      "href": "https://www.instagram.com/p/COL001/",
                      "timestamp": 1710010000
                    }
                  }
                },
                {
                  "title": "Typography",
                  "media_list_data": [
                    {
                      "title": "type.club",
                      "string_map_data": {
                        "Saved on": {
                          "href": "https://www.instagram.com/p/COL002/",
                          "timestamp": 1710020000
                        }
                      }
                    }
                  ]
                }
              ]
            }
            """;

        var colItems = UniversalImporter.ParseInstagramExportJson(savedCollections);
        Assert.Equal(2, colItems.Count);
        Assert.Equal("Architecture", colItems[0].CollectionHint);
        Assert.Equal("https://www.instagram.com/p/COL001/", colItems[0].Url);
        Assert.Equal("Typography", colItems[1].CollectionHint);
        Assert.Equal("https://www.instagram.com/p/COL002/", colItems[1].Url);
    }

    [Fact]
    public void ParseTikTokExportJson_HandlesOfficialJsonAndPlainText()
    {
        const string json = """
            {
              "Activity": {
                "Favorite Videos": {
                  "FavoriteVideoList": [
                    {
                      "Date": "2024-05-01 12:30:45",
                      "Link": "https://www.tiktokv.com/share/video/7364000000000000001/"
                    }
                  ]
                }
              }
            }
            """;

        Assert.Equal(ImportFormat.TikTokJson, UniversalImporter.DetectFormat("user_data_tiktok.json", json));
        var items = UniversalImporter.ParseAuto("user_data_tiktok.json", json);
        Assert.Single(items);
        Assert.Equal("tiktok", items[0].Source);
        Assert.Equal("video", items[0].Type);
        Assert.Equal("2024-05-01T12:30:45Z", items[0].CreatedIso);
        Assert.Contains("7364000000000000001", items[0].Title);

        const string txt = """
            Date: 2024-06-15 08:15:00
            Link: https://www.tiktok.com/@user/video/7379000000000000002

            Date: 2024-06-16 09:20:00
            Link: https://www.tiktok.com/@user/video/7379000000000000003
            """;

        Assert.Equal(ImportFormat.TikTokJson, UniversalImporter.DetectFormat("Favorite Videos.txt", txt));
        var txtItems = UniversalImporter.ParseAuto("Favorite Videos.txt", txt);
        Assert.Equal(2, txtItems.Count);
        Assert.Equal("text", txtItems[0].FileKind);
        Assert.Equal("2024-06-16T09:20:00Z", txtItems[1].CreatedIso);
    }

    [Fact]
    public void ParseTwitterXExportJson_HandlesYtdWrapperAndCommunityJson()
    {
        const string ytd = """
            window.YTD.like.part0 = [
              {
                "like": {
                  "tweetId": "1800000000000000001",
                  "fullText": "Building zero-dependency CLI tools in #dotnet is great!",
                  "expandedUrl": "https://twitter.com/i/web/status/1800000000000000001"
                }
              }
            ];
            """;

        Assert.Equal(ImportFormat.TwitterXJson, UniversalImporter.DetectFormat("like.js", ytd));
        var ytdItems = UniversalImporter.ParseAuto("like.js", ytd);
        Assert.Single(ytdItems);
        Assert.Equal("twitter", ytdItems[0].Source);
        Assert.Equal("https://twitter.com/i/web/status/1800000000000000001", ytdItems[0].Url);
        Assert.Contains("x", ytdItems[0].Tags);
        Assert.Contains("dotnet", ytdItems[0].Tags);

        const string community = """
            [
              {
                "id_str": "1800000000000000002",
                "screen_name": "polaper",
                "full_text": "Local-first bookmarking ideas\nSecond line of the thread.",
                "created_at": "Thu Oct 10 20:19:24 +0000 2024",
                "folder": "Research"
              }
            ]
            """;

        Assert.Equal(ImportFormat.TwitterXJson, UniversalImporter.DetectFormat("bookmarks.json", community));
        var commItems = UniversalImporter.ParseAuto("bookmarks.json", community);
        Assert.Single(commItems);
        Assert.Equal("https://x.com/polaper/status/1800000000000000002", commItems[0].Url);
        Assert.Equal("Local-first bookmarking ideas", commItems[0].Title);
        Assert.Equal("Research", commItems[0].CollectionHint);
        Assert.Equal("2024-10-10T20:19:24Z", commItems[0].CreatedIso);
    }

    [Fact]
    public void ParseMarkdownNote_ExtractsYamlFrontmatterAndBody()
    {
        const string md = """
            ---
            title: "Tsuyu Architecture Notes"
            url: https://example.com/tsuyu
            collection: reading
            date: 2025-02-10
            tags:
              - local-first
              - dotnet
            ---
            # Tsuyu Architecture Notes

            Zero external NuGet dependencies in the core binary.
            Second summary line for excerpt generation.

            More detailed notes below.
            """;

        Assert.Equal(ImportFormat.MarkdownNote, UniversalImporter.DetectFormat("arch.md", md));
        var items = UniversalImporter.ParseAuto("arch.md", md);
        Assert.Single(items);

        var note = items[0];
        Assert.Equal("Tsuyu Architecture Notes", note.Title);
        Assert.Equal("https://example.com/tsuyu", note.Url);
        Assert.Equal("reading", note.CollectionHint);
        Assert.Equal(["local-first", "dotnet"], note.Tags);
        Assert.Equal("note", note.Type);
        Assert.Equal("note", note.Source);
        Assert.Equal("markdown", note.FileKind);
        Assert.Equal("2025-02-10T00:00:00Z", note.CreatedIso);
        Assert.Contains("Zero external NuGet dependencies", note.Excerpt);
        Assert.Contains("More detailed notes below.", note.Note);
    }

    [Fact]
    public async Task ImportFromDirectoryAsync_ImportsMarkdownNotesAndClassifiesFiles()
    {
        var dir = Path.Combine(_tempDir, "import-dir");
        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);

        await File.WriteAllTextAsync(Path.Combine(dir, "idea.md"), "---\ntitle: Idea\ntags: [alpha, beta]\n---\n\nQuick note body.");
        await File.WriteAllBytesAsync(Path.Combine(sub, "spec.pdf"), "%PDF-1.7\n"u8.ToArray());

        var items = await UniversalImporter.ImportFromDirectoryAsync(dir, recursive: true);

        Assert.Equal(2, items.Count);
        var note = Assert.Single(items, i => i.Type == "note");
        Assert.Equal("Idea", note.Title);
        Assert.Equal(["alpha", "beta"], note.Tags);
        Assert.StartsWith("file://", note.Url);

        var pdf = Assert.Single(items, i => i.Type == "document");
        Assert.Equal("spec.pdf", pdf.Title);
        Assert.Equal("file-import", pdf.Source);
        Assert.Equal("pdf", pdf.FileKind);
        Assert.Equal("reading", pdf.CollectionHint);
    }

    [Fact]
    public void DetectFormat_UnknownContent_ReturnsUnknown()
    {
        Assert.Equal(ImportFormat.Unknown, UniversalImporter.DetectFormat("data.bin", "\x01\x02\x03binary"));
        Assert.Empty(UniversalImporter.ParseAuto("data.bin", "\x01\x02\x03binary"));
    }
}
