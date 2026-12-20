using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Tsuyu.Tests;

public class DailyUseImprovementsTests
{
    [Fact]
    public void BuildNoteExcerpt_StripsMarkdownImagesAndKeepsSearchableText()
    {
        var note = """
            ![x100vi](/api/attachments/att_20261220_abcd1234.png)
            **Classic Chrome** con DR400, WB +2R -3B y [guia.pdf](/api/attachments/att_20261220_ef567890.pdf).
            """;
        var excerpt = Models.BuildNoteExcerpt(note);
        Assert.DoesNotContain("/api/attachments/", excerpt);
        Assert.Contains("Classic Chrome", excerpt);
        Assert.Contains("DR400", excerpt);
        Assert.Contains("guia.pdf", excerpt);

        var files = Models.ExtractAttachmentFilenames(note);
        Assert.Equal(2, files.Count);
        Assert.Contains("att_20261220_abcd1234.png", files);
        Assert.Contains("att_20261220_ef567890.pdf", files);
    }

    [Fact]
    public async Task LocalVaultStore_PermanentDelete_CleansUpOrphanedAttachments()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"tsuyu-att-clean-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var store = new LocalVaultStore(tmpDir);
            await store.InitVaultAsync();

            var attName = "att_20261220_deadbeef.png";
            await store.SaveAttachmentAsync(attName, [137, 80, 78, 71]);
            Assert.NotNull(await store.GetAttachmentAsync(attName));

            var note = Models.MakeBookmark("", title: "Nota con foto", note: $"Texto util\n![foto](/api/attachments/{attName})", type: "note");
            await store.SaveBookmarksAsync([note]);

            // Soft delete keeps attachment intact (recoverable from trash)
            await store.DeleteBookmarkAsync(note.Id, permanent: false);
            Assert.NotNull(await store.GetAttachmentAsync(attName));

            // Permanent delete removes orphaned attachment
            await store.DeleteBookmarkAsync(note.Id, permanent: true);
            Assert.Null(await store.GetAttachmentAsync(attName));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WebServer_NoteAutoExcerpt_And_CollectionEditEndpoint_WorkEndToEnd()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"tsuyu-daily-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var port = Random.Shared.Next(32000, 48000);

        await using var app = WebServer.BuildApp(
            webRoot: Path.Combine(tmpDir, "web"),
            host: "127.0.0.1",
            port: port,
            apiKeyOverride: "",
            dataDirOverride: tmpDir);

        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        try
        {
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync("/api/setup/local", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

            // 1. Create note without explicit excerpt -> auto-populated for search
            var postNote = await http.PostAsync("/api/bookmarks", new StringContent("""
                {"type":"note","title":"Ajustes camara","note":"Simulacion Classic Chrome DR400 WB +2R -3B","async":false}
                """, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, postNote.StatusCode);
            var created = JsonNode.Parse(await postNote.Content.ReadAsStringAsync())!.AsObject();
            var bmId = created["bookmark"]!["id"]!.GetValue<string>();
            Assert.Contains("DR400", created["bookmark"]!["excerpt"]!.GetValue<string>());

            // Updating note body updates auto-derived excerpt too
            var putNote = await http.PutAsync($"/api/bookmarks/{bmId}", new StringContent("""
                {"note":"Nueva receta Provia DR200 grano suave","async":false}
                """, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, putNote.StatusCode);
            var updated = JsonNode.Parse(await putNote.Content.ReadAsStringAsync())!.AsObject();
            Assert.Contains("Provia DR200", updated["bookmark"]!["excerpt"]!.GetValue<string>());

            // 2. Create & Edit collection (title, icon, pill, description)
            var postCol = await http.PostAsync("/api/collections", new StringContent("""
                {"id":"recetas","title":"Recetas","icon":"REC","pill":"amber","description":"Cocina"}
                """, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, postCol.StatusCode);

            var putCol = await http.PutAsync("/api/collections/recetas", new StringContent("""
                {"title":"Cocina y Recetas","icon":"COC","pill":"coral","description":"Platos, cenas rapidas, postres e ingredientes"}
                """, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, putCol.StatusCode);
            var colJson = JsonNode.Parse(await putCol.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal("Cocina y Recetas", colJson["collection"]!["title"]!.GetValue<string>());
            Assert.Equal("COC", colJson["collection"]!["icon"]!.GetValue<string>());
            Assert.Equal("coral", colJson["collection"]!["pill"]!.GetValue<string>());
            Assert.Contains("ingredientes", colJson["collection"]!["description"]!.GetValue<string>());
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
