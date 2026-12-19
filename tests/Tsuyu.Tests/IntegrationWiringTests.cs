using System.Text.Json.Nodes;
using Xunit;

namespace Tsuyu.Tests;

public class IntegrationWiringTests
{
    [Fact]
    public void FilterBookmarks_SupportsSourceAndFileKindFilters()
    {
        var entries = new List<BookmarkIndexEntry>
        {
            Models.ToIndexEntry(Models.MakeBookmark("https://www.instagram.com/reel/abc123/", title: "Pasta casera")),
            Models.ToIndexEntry(Models.MakeBookmark("https://www.tiktok.com/@chef/video/999", title: "Ramen rápido")),
            Models.ToIndexEntry(Models.MakeBookmark("", title: "Idea local", note: "Recordar libro", type: "note")),
        };
        var pdfBm = Models.MakeBookmark("", title: "Factura 2026", type: "document");
        pdfBm.Source = "file";
        pdfBm.FileKind = "pdf";
        entries.Add(Models.ToIndexEntry(pdfBm));

        Assert.Single(Models.FilterBookmarks(entries, query: "source:instagram"));
        Assert.Single(Models.FilterBookmarks(entries, query: "src:tiktok"));
        Assert.Single(Models.FilterBookmarks(entries, query: "source:note"));
        Assert.Single(Models.FilterBookmarks(entries, query: "file:pdf"));
        Assert.Single(Models.FilterBookmarks(entries, query: "source:file filekind:pdf"));
    }

    [Fact]
    public void FromImportedItem_MapsSocialNoteAndFileItemsCleanly()
    {
        var knownCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dev", "ai", "reading", "design" };

        var ig = new ImportedItem(
            "https://www.instagram.com/p/XYZ/",
            "Receta matcha",
            "Matcha ceremonial",
            "",
            "link",
            "instagram",
            ["receta"],
            "Cocina",
            "2026-01-10T12:00:00Z",
            null);
        var igBm = Models.FromImportedItem(ig, knownCols);
        Assert.Equal("instagram", igBm.Source);
        Assert.Equal("unsorted", igBm.CollectionId);
        Assert.Contains("cocina", igBm.Tags);
        Assert.Contains("receta", igBm.Tags);

        var note = new ImportedItem(
            "",
            "Notas de arquitectura",
            "Resumen",
            "# Notas\nContenido",
            "note",
            "note",
            ["arquitectura"],
            "dev",
            "2026-02-01T08:00:00Z",
            "markdown");
        var noteBm = Models.FromImportedItem(note, knownCols);
        Assert.Equal("note", noteBm.Type);
        Assert.Equal("note", noteBm.Source);
        Assert.Equal("markdown", noteBm.FileKind);
        Assert.Equal("dev", noteBm.CollectionId);
    }

    [Fact]
    public async Task McpServer_ClassifiesLocalDirectoryOfflineWithoutVaultCredentials()
    {
        var toolNames = McpServer.ToolsSchema.Select(t => t?["name"]?.GetValue<string>()).ToHashSet();
        Assert.Contains("tsuyu_classify_files", toolNames);
        Assert.Contains("tsuyu_import", toolNames);

        var tmpDir = Path.Combine(Path.GetTempPath(), "tsuyu_mcp_classify_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(tmpDir, "doc.pdf"), "%PDF-1.7\nhello"u8.ToArray());
            await File.WriteAllTextAsync(Path.Combine(tmpDir, "note.md"), "# Hola\nNota de prueba");

            var res = await McpServer.DispatchToolAsync("tsuyu_classify_files", new JsonObject { ["path"] = tmpDir });
            Assert.NotNull(res);
            var entries = res!["entries"]?.AsArray();
            Assert.NotNull(entries);
            Assert.Equal(2, entries!.Count);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}
