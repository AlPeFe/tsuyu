using Xunit;

namespace Tsuyu.Tests;

public class Phase2SocialExtractorTests
{
    [Theory]
    [InlineData("https://x.com/dotnet/status/1234567890", "x")]
    [InlineData("https://twitter.com/user/status/987654321", "x")]
    [InlineData("https://mobile.twitter.com/user/status/987654321", "x")]
    [InlineData("https://fxtwitter.com/user/status/987654321", "x")]
    [InlineData("https://www.tiktok.com/@creator/video/7123456789012345678", "tiktok")]
    [InlineData("https://vm.tiktok.com/ZM1234567/", "tiktok")]
    [InlineData("https://vt.tiktok.com/ZS9876543/", "tiktok")]
    [InlineData("https://www.instagram.com/p/C1234567890/", "instagram")]
    [InlineData("https://instagram.com/reel/D0987654321/", "instagram")]
    [InlineData("https://instagr.am/p/ABC123/", "instagram")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "youtube")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", "youtube")]
    [InlineData("https://music.youtube.com/watch?v=dQw4w9WgXcQ", "youtube")]
    [InlineData("https://github.com/dotnet/runtime", "web")]
    [InlineData("https://netflix.com/title/12345", "web")]
    [InlineData("https://example.com/x.com/path", "web")]
    [InlineData("", "web")]
    [InlineData(null, "web")]
    public void DetectSocialPlatform_IdentifiesSupportedHostsOnly(string? url, string expected)
    {
        Assert.Equal(expected, SocialExtractors.DetectSocialPlatform(url));
    }

    [Fact]
    public void ExtractTweetInfo_ParsesUserAndId()
    {
        var (u1, id1) = SocialExtractors.ExtractTweetInfo("https://x.com/alpefe/status/1899999999999999999?s=20");
        Assert.Equal("alpefe", u1);
        Assert.Equal("1899999999999999999", id1);

        var (u2, id2) = SocialExtractors.ExtractTweetInfo("https://twitter.com/i/web/status/424242");
        Assert.Null(u2);
        Assert.Equal("424242", id2);

        var (u3, id3) = SocialExtractors.ExtractTweetInfo("https://x.com/home");
        Assert.Null(u3);
        Assert.Null(id3);
    }

    [Fact]
    public void ExtractYouTubeVideoId_HandlesCommonUrlShapes()
    {
        Assert.Equal("dQw4w9WgXcQ", SocialExtractors.ExtractYouTubeVideoId("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=12s"));
        Assert.Equal("dQw4w9WgXcQ", SocialExtractors.ExtractYouTubeVideoId("https://youtu.be/dQw4w9WgXcQ"));
        Assert.Equal("dQw4w9WgXcQ", SocialExtractors.ExtractYouTubeVideoId("https://www.youtube.com/shorts/dQw4w9WgXcQ"));
        Assert.Null(SocialExtractors.ExtractYouTubeVideoId("https://www.youtube.com/@dotnet"));
    }

    [Fact]
    public void ParseFxTwitterJson_ExtractsPhotoTweetMetadataAndSnapshot()
    {
        const string json = """
            {
              "code": 200,
              "message": "OK",
              "tweet": {
                "url": "https://twitter.com/alpefe/status/123456",
                "id": "123456",
                "text": "Probando .NET 10 sin dependencias externas.\n\nMuy limpio para #dotnet y #SelfHosted!",
                "author": {
                  "name": "Alvaro",
                  "screen_name": "alpefe"
                },
                "created_at": "Wed Dec 17 10:00:00 +0000 2026",
                "likes": 42,
                "retweets": 7,
                "replies": 3,
                "media": {
                  "photos": [
                    { "url": "https://pbs.twimg.com/media/sample.jpg" }
                  ]
                },
                "quote": {
                  "text": "Simplicidad ante todo.",
                  "author": { "name": "Equipo", "screen_name": "equipo" }
                }
              }
            }
            """;

        var meta = SocialExtractors.ParseFxTwitterJson(json, "https://x.com/alpefe/status/123456");

        Assert.NotNull(meta);
        Assert.Equal("x", meta.Source);
        Assert.Equal("Alvaro (@alpefe)", meta.Author);
        Assert.Equal("link", meta.Type);
        Assert.Equal("https://pbs.twimg.com/media/sample.jpg", meta.Cover);
        Assert.Equal("Wed Dec 17 10:00:00 +0000 2026", meta.PublishedAt);
        Assert.Contains("Probando .NET 10", meta.Title);
        Assert.Contains("dotnet", meta.SuggestedTags);
        Assert.Contains("selfhosted", meta.SuggestedTags);
        Assert.Contains("x", meta.SuggestedTags);
        Assert.NotNull(meta.SnapshotMarkdown);
        Assert.Contains("Alvaro (@alpefe)", meta.SnapshotMarkdown);
        Assert.Contains("42 likes · 7 reposts · 3 replies", meta.SnapshotMarkdown);
        Assert.Contains("> Simplicidad ante todo.", meta.SnapshotMarkdown);
        Assert.Contains("https://pbs.twimg.com/media/sample.jpg", meta.SnapshotMarkdown);
    }

    [Fact]
    public void ParseFxTwitterJson_VideoTweetSetsVideoTypeAndThumbnail()
    {
        const string json = """
            {
              "code": 200,
              "tweet": {
                "text": "Demo rápida en vídeo #ui",
                "author": { "name": "Dev", "screen_name": "dev" },
                "media": {
                  "videos": [
                    {
                      "url": "https://video.twimg.com/ext_tw_video/1/vid.mp4",
                      "thumbnail_url": "https://pbs.twimg.com/ext_tw_video_thumb/1/thumb.jpg"
                    }
                  ]
                }
              }
            }
            """;

        var meta = SocialExtractors.ParseFxTwitterJson(json, "https://x.com/dev/status/99", includeSnapshot: false);

        Assert.NotNull(meta);
        Assert.Equal("video", meta.Type);
        Assert.Equal("https://pbs.twimg.com/ext_tw_video_thumb/1/thumb.jpg", meta.Cover);
        Assert.Null(meta.SnapshotMarkdown);
    }

    [Fact]
    public void ParseFxTwitterJson_ReturnsNullOnErrorCodeOrInvalidJson()
    {
        Assert.Null(SocialExtractors.ParseFxTwitterJson("""{"code":404,"message":"Not found"}""", "https://x.com/a/status/1"));
        Assert.Null(SocialExtractors.ParseFxTwitterJson("not-json", "https://x.com/a/status/1"));
        Assert.Null(SocialExtractors.ParseFxTwitterJson("", "https://x.com/a/status/1"));
    }

    [Fact]
    public void ParseOEmbedJson_HandlesXFallbackBlockquote()
    {
        const string json = """
            {
              "author_name": "DotNet Team",
              "author_url": "https://twitter.com/dotnet",
              "provider_name": "Twitter",
              "html": "<blockquote class=\"twitter-tweet\"><p>Hola &amp; bienvenidos a #dotnet 10!</p>&mdash; DotNet Team (@dotnet)</blockquote>"
            }
            """;

        var meta = SocialExtractors.ParseOEmbedJson(json, "x", "https://x.com/dotnet/status/555");

        Assert.NotNull(meta);
        Assert.Equal("x", meta.Source);
        Assert.Equal("DotNet Team (@dotnet)", meta.Author);
        Assert.Contains("Hola & bienvenidos a #dotnet 10!", meta.Excerpt);
        Assert.Contains("dotnet", meta.SuggestedTags);
        Assert.Contains("x", meta.SuggestedTags);
        Assert.NotNull(meta.SnapshotMarkdown);
    }

    [Fact]
    public void ParseOEmbedJson_HandlesTikTokAndYouTubeThumbnailFallback()
    {
        const string ttJson = """
            {
              "title": "Truco de diseño retro #pixelart #ui",
              "author_name": "studio_retro",
              "thumbnail_url": "https://p16-sign.tiktokcdn.com/thumb.jpg",
              "provider_name": "TikTok"
            }
            """;

        var tt = SocialExtractors.ParseOEmbedJson(ttJson, "tiktok", "https://www.tiktok.com/@studio_retro/video/123");
        Assert.NotNull(tt);
        Assert.Equal("tiktok", tt.Source);
        Assert.Equal("video", tt.Type);
        Assert.Equal("studio_retro", tt.Author);
        Assert.Equal("https://p16-sign.tiktokcdn.com/thumb.jpg", tt.Cover);
        Assert.Contains("pixelart", tt.SuggestedTags);
        Assert.Contains("ui", tt.SuggestedTags);

        const string ytJson = """
            {
              "title": "Architecture walkthrough",
              "author_name": "TechChannel",
              "provider_name": "YouTube"
            }
            """;

        var yt = SocialExtractors.ParseOEmbedJson(ytJson, "youtube", "https://youtu.be/dQw4w9WgXcQ");
        Assert.NotNull(yt);
        Assert.Equal("youtube", yt.Source);
        Assert.Equal("video", yt.Type);
        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", yt.Cover);
    }

    [Fact]
    public void ParseYtDlpJson_HandlesInstagramReelAndPhotoAndYouTubeFixtures()
    {
        const string igReelJson = """
            {
              "title": "Video by minimal_design",
              "description": "Sistema de color putty stone\nInspirado en hardware japonés #design #tokyo",
              "uploader": "Minimal Design",
              "uploader_id": "minimal_design",
              "thumbnail": "https://cdninstagram.com/reel-thumb.jpg",
              "upload_date": "20261215",
              "duration": 42.5,
              "vcodec": "h264",
              "webpage_url": "https://www.instagram.com/reel/D12345/"
            }
            """;

        var igReel = SocialExtractors.ParseYtDlpJson(igReelJson, "instagram", "https://www.instagram.com/reel/D12345/");
        Assert.NotNull(igReel);
        Assert.Equal("instagram", igReel.Source);
        Assert.Equal("video", igReel.Type);
        Assert.Equal("Sistema de color putty stone", igReel.Title);
        Assert.Equal("Minimal Design (@minimal_design)", igReel.Author);
        Assert.Equal("2026-12-15", igReel.PublishedAt);
        Assert.Equal("https://cdninstagram.com/reel-thumb.jpg", igReel.Cover);
        Assert.Contains("design", igReel.SuggestedTags);
        Assert.Contains("tokyo", igReel.SuggestedTags);
        Assert.Contains("0:42", igReel.SnapshotMarkdown);

        const string igPhotoJson = """
            {
              "title": "Post by analog_cam",
              "description": "Lente 35mm en Shinjuku #film",
              "uploader": "analog_cam",
              "thumbnail": "https://cdninstagram.com/photo.jpg",
              "vcodec": "none"
            }
            """;

        var igPhoto = SocialExtractors.ParseYtDlpJson(igPhotoJson, "instagram", "https://www.instagram.com/p/ABC/");
        Assert.NotNull(igPhoto);
        Assert.Equal("image", igPhoto.Type);
        Assert.Equal("Lente 35mm en Shinjuku #film", igPhoto.Title);
        Assert.Contains("film", igPhoto.SuggestedTags);

        const string ytJson = """
            {
              "id": "abc123def45",
              "title": "Zero-dependency .NET 10 APIs",
              "description": "Full notes in description #dotnet",
              "channel": "CodeLab",
              "upload_date": "20261130",
              "duration_string": "12:34",
              "tags": ["csharp", "minimal-api"],
              "thumbnails": [
                { "url": "https://i.ytimg.com/vi/abc123def45/default.jpg" },
                { "url": "https://i.ytimg.com/vi/abc123def45/maxresdefault.jpg" }
              ]
            }
            """;

        var yt = SocialExtractors.ParseYtDlpJson(ytJson, "youtube", "https://www.youtube.com/watch?v=abc123def45");
        Assert.NotNull(yt);
        Assert.Equal("youtube", yt.Source);
        Assert.Equal("video", yt.Type);
        Assert.Equal("Zero-dependency .NET 10 APIs", yt.Title);
        Assert.Equal("https://i.ytimg.com/vi/abc123def45/maxresdefault.jpg", yt.Cover);
        Assert.Equal("2026-11-30", yt.PublishedAt);
        Assert.Contains("csharp", yt.SuggestedTags);
        Assert.Contains("minimal-api", yt.SuggestedTags);
        Assert.Contains("dotnet", yt.SuggestedTags);
        Assert.Contains("12:34", yt.SnapshotMarkdown);
    }

    [Fact]
    public void ExtractUrlFromSharedText_HandlesAndroidShareSheetVariants()
    {
        var (u1, note1) = SocialExtractors.ExtractUrlFromSharedText(
            "Mira este reel increíble https://www.instagram.com/reel/D12345/?igsh=abc muy top");
        Assert.Equal("https://www.instagram.com/reel/D12345/?igsh=abc", u1);
        Assert.Equal("Mira este reel increíble muy top", note1);

        var (u2, note2) = SocialExtractors.ExtractUrlFromSharedText(
            "¡Brutal! https://vm.tiktok.com/ZM12345/.");
        Assert.Equal("https://vm.tiktok.com/ZM12345/", u2);
        Assert.Equal("¡Brutal! .", note2);

        var (u3, note3) = SocialExtractors.ExtractUrlFromSharedText(
            "Referencia útil", "https://x.com/user/status/999");
        Assert.Equal("https://x.com/user/status/999", u3);
        Assert.Equal("Referencia útil", note3);

        var (u4, note4) = SocialExtractors.ExtractUrlFromSharedText(
            "(lee https://es.wikipedia.org/wiki/Tsuyu_(clima))");
        Assert.Equal("https://es.wikipedia.org/wiki/Tsuyu_(clima)", u4);
        Assert.Equal("(lee )", note4);

        var (u5, note5) = SocialExtractors.ExtractUrlFromSharedText("Idea rápida sin enlace");
        Assert.Null(u5);
        Assert.Equal("Idea rápida sin enlace", note5);

        var (u6, note6) = SocialExtractors.ExtractUrlFromSharedText("   ");
        Assert.Null(u6);
        Assert.Equal("", note6);
    }

    [Fact]
    public void PageMetadata_DefaultsRemainBackwardCompatible()
    {
        var meta = new PageMetadata();
        Assert.Equal("web", meta.Source);
        Assert.Null(meta.Author);
        Assert.Empty(meta.SuggestedTags);
        Assert.Equal("link", meta.Type);
    }
}
