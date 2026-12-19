using System.Net;
using SavePop.Core;
using SavePop.Protocol;

internal static class PostChecks
{
    private const string Pin = "https://www.pinterest.com/pin/321/";
    private const string Photo = "https://i.pinimg.com/originals/first.png?transient=discard";
    private const string Other = "https://i.pinimg.com/originals/other.png";
    private const string Movie = "https://v.pinimg.com/videos/clip.mp4";

    private sealed class Fixture(byte[] png, byte[] mp4) : HttpMessageHandler
    {
        public bool Block { get; set; }
        public bool Reverse { get; set; }
        public bool Replace { get; set; }
        public int OtherRequests;
        public int OutsideRequests;
        public int EquivalentRequests;
        public HttpStatusCode PhotoStatus = HttpStatusCode.Forbidden;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/pin/404/") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (request.Headers.Authorization is not null || request.Headers.Contains("Cookie"))
                throw new Exception("Unexpected credentials");
            if (url.AbsoluteUri == Pin)
            {
                var first = new { images_orig = new { url = Replace ? Other : Photo } };
                var other = new { images_orig = new { url = Other } };
                var movie = new { videos = new { video_list = new { V720P = new { url = Movie, width = 1280, height = 720 } } } };
                object[] slots = Reverse ? [other, movie, first] : [first, other, movie];
                var data = new { entityId = "321", carouselData = new { carouselSlots = slots } };
                var json = System.Text.Json.JsonSerializer.Serialize(new { data = new { v3GetPinQueryv2 = new { data } } });
                return new(HttpStatusCode.OK) { Content = new StringContent($"<script>window.__PWS_RELAY_REGISTER_COMPLETED_REQUEST__('a',{json});</script>") };
            }
            if (url.AbsolutePath == "/refused.png")
                return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://127.0.0.1/file.png") } };
            if (url.AbsolutePath == "/originals/story.png" && PhotoStatus != HttpStatusCode.OK)
                return new HttpResponseMessage(PhotoStatus);
            if (url.AbsolutePath == "/736x/story.png") Interlocked.Increment(ref EquivalentRequests);
            if (url.Host == "127.0.0.1") Interlocked.Increment(ref OutsideRequests);
            if (url.AbsoluteUri == Other) Interlocked.Increment(ref OtherRequests);
            if (url.AbsoluteUri == Photo && Block)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            var bytes = url.AbsolutePath switch
            {
                "/truncated.png" => png[..^5],
                "/invalid.gif" => "<html>request denied</html>"u8.ToArray(),
                "/videos/clip.mp4" or "/tweet_video/example.mp4" => mp4,
                _ => png
            };
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }

    private static void CheckXCarousel(Action<bool, string> check)
    {
        // The media dictionary is in the opposite order to the slides. Both videos share a poster.
        const string card = """
            {"layout":{"type":"swipeable","data":{"slides":[["caption","first"],["second","caption"]]}},
             "component_objects":{"second":{"type":"media","data":{"id":"13_22"}},
              "caption":{"type":"details","data":{"id":"13_33"}},"first":{"type":"media","data":{"id":"13_11"}}},
             "media_entities":{
              "13_22":{"type":"video","media_url_https":"https://pbs.twimg.com/media/shared.jpg",
                "video_info":{"variants":[{"url":"https://video.twimg.com/vid/720x720/b.mp4"}]}},
              "13_11":{"type":"video","media_url_https":"https://pbs.twimg.com/media/shared.jpg",
                "video_info":{"variants":[{"url":"https://video.twimg.com/vid/320x320/a.mp4"},
                  {"url":"https://video.twimg.com/vid/720x720/a.mp4"},{"url":"https://invalid.test/vid/1080x1080/a.mp4"},
                  {"url":"https://video.twimg.com/vid/master.m3u8"}]}},
              "13_33":{"type":"photo","media_url_https":"https://pbs.twimg.com/media/unrelated.jpg"}}}
            """;
        static PostBuilder Read(string json, string id = "456")
        {
            var post = new PostBuilder(PostAddress.Parse("https://x.com/example/status/456/video/2")!);
            var binding = new { key = "unified_card", value = new { string_value = json } };
            var tweet = new { rest_id = id, legacy = new { }, card = new { legacy = new { binding_values = new[] { binding } } } };
            var data = new { tweetResult = new { result = new { tweet } } };
            PostParser.ReadX(post, System.Text.Json.JsonSerializer.Serialize(new { data }));
            return post;
        }
        var pair = Read(card);
        check(!pair.Partial && pair.Items.Count == 2 && pair.Post.Requested == 2 &&
            pair.Items.Select(item => item.Number).SequenceEqual([1, 2]) &&
            pair.Items.All(item => item.Kind == PostMediaKind.Video && item.Pick(null).Height == 720),
            "X carousel groups MP4 variants by the two referenced slide IDs");
        var first = pair.Items[0];
        var second = pair.Items[1];
        check(first.Files.Count == 2 && first.Pick(540).Height == 320 &&
            first.Pick(null).Url.AbsolutePath.EndsWith("/a.mp4") && second.Pick(null).Url.AbsolutePath.EndsWith("/b.mp4") &&
            !second.Matches(first.Selection), "X uses slide order, not dictionary order or shared poster");
        var missing = Read(card.Replace("\"id\":\"13_11\"", "\"id\":\"missing\""));
        check(missing.Partial && missing.Items.Count == 1 && missing.Items[0].Number == 2 &&
            missing.Items[0].Matches(second.Selection), "missing X slide never renumbers the next selection");
        var changed = Read(card.Replace("shared.jpg", "changed.jpg"));
        check(changed.Items[0].Matches(first.Selection), "X selection survives a thumbnail change");
        var oldCard = new { binding_values = new { unified_card = new { string_value = card } } };
        var flat = new PostBuilder(pair.Post);
        PostParser.ReadX(flat, System.Text.Json.JsonSerializer.Serialize(new { id_str = "456", card = oldCard }));
        check(flat.Items.Select(item => item.Selection).SequenceEqual(pair.Items.Select(item => item.Selection)),
            "flat X card and wrapped X tweet produce the same selections");
        var ordinary = new PostBuilder(pair.Post);
        var mediaDetails = new { one = new { type = "photo", media_url_https = "https://pbs.twimg.com/media/photo.jpg" } };
        PostParser.ReadX(ordinary, System.Text.Json.JsonSerializer.Serialize(new { id_str = "456", mediaDetails, card = oldCard }));
        check(ordinary.Items.Count == 1 && ordinary.Items[0].Kind == PostMediaKind.Photo,
            "an ordinary X attachment takes priority over embedded card assets");
        check(Read(card, "999").Items.Count == 0 && Read("{bad input").Items.Count == 0,
            "ignore a malformed or unrelated X card");

        var recent = new RecentXPost();
        var catalog = new PostCatalog(pair.Items);
        var firstLink = PostAddress.Parse("https://x.com/example/status/456/video/1")!;
        long secondTicks = System.Diagnostics.Stopwatch.Frequency;
        recent.Remember(pair.Post, catalog, 0);
        check(recent.Find(firstLink, secondTicks) == catalog && recent.Find(pair.Post, 45 * secondTicks) is null,
            "reopening an X carousel reuses the complete list briefly across slide links");
        check(recent.Find(PostAddress.Parse("https://x.com/example/status/456/video/3")!, 0) is null &&
            recent.Find(PostAddress.Parse("https://x.com/example/status/999")!, 0) is null,
            "a different post or missing slide requires fresh discovery");
        foreach (var unavailable in new PostCatalog[] { new([]), new([first]), new(pair.Items, "partial") })
        {
            recent.Remember(pair.Post, unavailable, 0);
            check(recent.Find(firstLink, secondTicks) is null, "never reuse an empty, partial or single-media X response");
        }
    }

    internal static async Task Run(string root, string ffmpeg, byte[] mp4, Action<bool, string> check)
    {
        CheckXCarousel(check);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var profile = Directory.CreateDirectory(Path.Combine(root, "post-profile")).FullName;
        var downloads = Directory.CreateDirectory(Path.Combine(root, "post-media")).FullName;
        var tools = Path.GetDirectoryName(ffmpeg) ?? root;
        var info = VideoDownloader.CreateToolStartInfo(ffmpeg, root,
            ["-v", "error", "-nostdin", "-i", "video.mp4", "-frames:v", "1", "photo.png"]);
        check(await VideoDownloader.RunToolAsync(info, _ => { }, _ => { }, ct) == 0, "created local post image");
        var png = File.ReadAllBytes(Path.Combine(root, "photo.png"));
        var handler = new Fixture(png, mp4);
        using var client = new HttpClient(handler);
        var network = new PostNetwork(client);
        DownloadQueue Open() => new(profile, downloads, tools, network);
        async Task<DownloadState> Wait(DownloadQueue q, Guid id)
        {
            while (true)
            {
                var row = q.Snapshot().Single(r => r.Id == id);
                if (row.Status is DownloadStatus.Failed or DownloadStatus.Completed or DownloadStatus.Canceled) return row;
                await Task.Delay(30, ct);
            }
        }

        foreach (string bad in new[] { "https://x.com", "https://instagram.com.invalid/p/test",
            "https://www.pinterest.com/user", "https://i.pinimg.com.evil.test/a.jpg",
            "file:///c:/test.png", "https://localhost/foo.jpg", "https://x.com:444/a/status/1",
            "https://bad@x.com/a/status/1", "https://www.tiktok.com/@creator", "https://pbs.twimg.com/user/profile" })
            check(PostAddress.Parse(bad) is null, "post picker rejects unrelated or unsafe addresses");
        var instagram = PostAddress.Parse("https://instagram.com/u/p/ABC/?img_index=2&tracking=ignore")!;
        check(instagram.Requested == 2 && instagram.Url.AbsoluteUri == "https://www.instagram.com/p/ABC/",
            "Instagram media index remains separate from the canonical address");
        var ig = new PostBuilder(instagram);
        PostParser.ReadExtractor(ig, """{"id":"item1","playlist_index":1,"thumbnail":"https://a.cdninstagram.com/p.jpg","thumbnails":[]}""");
        PostParser.ReadExtractor(ig, """{"id":"item2","playlist_index":2,"vcodec":"avc","ext":"mp4","url":"https://a.cdninstagram.com/v.mp4"}""");
        check(ig.Items.Count == 2 && ig.Items[0].Kind == PostMediaKind.Photo && ig.Items[1].ExtractorId == "item2",
            "mixed Instagram entries preserve the original index and media ID");
        var x = new PostBuilder(PostAddress.Parse("https://twitter.com/i/web/status/789/video/2?track=drop")!);
        PostParser.ReadX(x, """
            {"data":{"tweetResult":{"result":{"rest_id":"789","legacy":{"extended_entities":{"media":[
             {"type":"photo","media_url_https":"https://pbs.twimg.com/media/A.jpg"},
             {"type":"video","media_url_https":"https://pbs.twimg.com/media/B.jpg","video_info":{"variants":[
                {"url":"https://video.twimg.com/vid/1920x1080/a.mp4"},{"url":"https://video.twimg.com/vid/640x360/b.mp4"},
                {"url":"https://attacker.invalid/vid/3840x2160/redirect.mp4"}]}},
             {"type":"animated_gif","video_info":{"variants":[{"url":"https://video.twimg.com/tweet_video/example.mp4"}]}}
            ]}}}}}}
            """);
        check(x.Items.Count == 3 && x.Items[0].Files[0].Url.Query == "?name=orig" &&
            x.Items[1].Pick(null).Height == 1080 && x.Items[1].Pick(720).Height == 360 &&
            x.Items[2].Kind == PostMediaKind.Gif, "X photos, quality cap and animated GIF detection");
        var tt = new PostBuilder(PostAddress.Parse("https://www.tiktok.com/@demo/photo/123")!);
        PostParser.ReadTikTok(tt, """
            <script id="__UNIVERSAL_DATA_FOR_REHYDRATION__" type="application/json">
            {"__DEFAULT_SCOPE__":{"webapp.video-detail":{"itemInfo":{"itemStruct":{"id":"123","imagePost":{"images":[
                {"imageWidth":640,"imageHeight":480,"imageURL":{"urlList":["https://p16.tiktokcdn.com/a.jpg"]}},
                {"imageURL":{"urlList":["https://invalid.test/ignored.jpg"]}},
                {"imageURL":{"urlList":["https://p19.tiktokcdn.com/b.jpg"]}}
            ]}}}}}}</script>
            """);
        check(tt.Items.Select(p => p.Number).SequenceEqual([1, 3]) && tt.Partial,
            "TikTok slides preserve numbering despite an unavailable entry");
        var pin = PostAddress.Parse("https://jp.pinterest.com/pin/slug--321/")!;
        var story = new PostBuilder(pin);
        PostParser.ReadPinterest(story, """
            <script id="__PWS_INITIAL_PROPS__">{"initialReduxState":{"pins":{"321":{"id":"321","story_pin_data":{
             "pages":[{"blocks":[{"image":{"images":{"originals":{"url":"https://i.pinimg.com/z.gif"}}}}]},
              {"blocks":[{"image":{"images":{"originals":{"url":"https://i.pinimg.com/y.jpg"}}}}]}]},
              "images":{"orig":{"url":"https://i.pinimg.com/cover.jpg"}}},
              "999":{"images":{"orig":{"url":"https://i.pinimg.com/other.jpg"}}}}}}</script>
            """);
        check(story.Items.Count == 2 && story.Items[0].Kind == PostMediaKind.Gif &&
            story.Items[1].Files[0].Url.AbsolutePath == "/y.jpg", "Pinterest pages exclude covers and unrelated pins");

        const string redux = """
            <script id="__PWS_INITIAL_PROPS__">{"initialReduxState":{"pins":{"321":{"id":"321","story_pin_data":{
             "pages":[{"blocks":[{"image":{"images":{
               "originals":{"url":"https://i.pinimg.com/originals/story.png","width":225,"height":400},
               "750x":{"url":"https://i.pinimg.com/736x/story.png","width":225,"height":400}}}}]}]}}}}}</script>
            """;
        PostMedia PinImage(string html)
        {
            var parsed = new PostBuilder(pin);
            PostParser.ReadPinterest(parsed, html);
            return parsed.Items.Single();
        }
        var picture = PinImage(redux);
        var relay = PinImage("""
            <script>window.__PWS_RELAY_REGISTER_COMPLETED_REQUEST__('a',{"data":{"v3GetPinQueryv2":{"data":{
              "entityId":"321","storyPinData":{"pages":[{"blocks":[{"images_750x":{
                "url":"https://i.pinimg.com/736x/story.png","width":225,"height":400}}]}]}}}}});</script>
            """);
        var oldKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            "Pinterest/321/Photo//736x/story.png"u8).AsSpan(0, 16));
        check(picture.Selection == relay.Selection && picture.Matches(relay.Selection with { Key = oldKey }) &&
            !picture.Matches(story.Items[1].Selection), "Pinterest keys survive response variants and old selection records");
        check(picture.Files[0].EquivalentPhoto?.AbsolutePath == "/736x/story.png" &&
            relay.Files[0].EquivalentPhoto is null, "only declared same-size Pinterest copies are considered");
        foreach (var wrong in new[]
        {
            redux.Replace("736x/story.png", "736x/other.png"),
            redux.Replace("736x/story.png", "474x/story.png"),
            redux.Replace("i.pinimg.com/736x/", "other.invalid/736x/"),
            redux.Replace("736x/story.png\",\"width\":225", "736x/story.png\",\"width\":112")
        })
            check(PinImage(wrong).Files[0].EquivalentPhoto is null, "non-equivalent picture or thumbnail excluded");

        await using (var copies = new DownloadQueue(Path.Combine(root, "pin-copy-profile"), downloads, tools, network))
        {
            check((await copies.EnqueuePostAsync([picture], ct)).Ok, "Pinterest story image submitted");
            var completed = await Wait(copies, copies.Snapshot().Single().Id);
            check(completed.FilePath is not null && File.ReadAllBytes(completed.FilePath).SequenceEqual(png) &&
                handler.EquivalentRequests == 1, "unavailable original falls back once to the same full-size image");
            handler.PhotoStatus = HttpStatusCode.TooManyRequests;
            check(await network.PreviewAsync(picture, ct) is null && handler.EquivalentRequests == 1,
                "rate-limited Pinterest does not issue extra requests");
            handler.PhotoStatus = HttpStatusCode.OK;
            check(await network.PreviewAsync(picture, ct) is not null && handler.EquivalentRequests == 1,
                "available Pinterest original stays preferred");
        }

        Guid canceled, movie;
        await using (var q = Open())
        {
            q.Plugins.SetEnabled(DownloadPlugin.AudioId, false);
            var catalog = await q.InspectPostAsync(pin, null, ct);
            check(catalog.Items.Count == 3 && q.Snapshot().Count == 0, "inspection is independent of plugins and queues nothing");
            var gated = PostAddress.Parse("https://www.pinterest.com/pin/404/")!;
            var browser = await q.InspectPostAsync(gated, [
                new("https://wrong.invalid/x.jpg", "image"),
                new("https://i.pinimg.com/a.jpg?variant=one", "image", 800, 600, 2),
                new("https://i.pinimg.com/a.jpg?variant=two", "image"),
                new("https://pbs.twimg.com/media/b.jpg", "image"),
                new("https://i.pinimg.com/clip.mp4", "image"),
                new("file:///C:/example.png", "image")], ct);
            check(browser.Items is [{ Number: 2, Kind: PostMediaKind.Photo, Width: 800 }] &&
                browser.Notice?.Contains("Edge") == true && q.Snapshot().Count == 0,
                "browser fallback keeps only unique, matching public media and requires confirmation");
            handler.Block = true;
            check((await q.EnqueuePostAsync([catalog.Items[0], catalog.Items[2]], ct)).Ok, "two selected items accepted atomically");
            await handler.Started.Task.WaitAsync(ct);
            var snapshot = q.Snapshot();
            canceled = snapshot.Single(r => r.Media!.Number == 1).Id;
            movie = snapshot.Single(r => r.Media!.Number == 3).Id;
            check(!(await q.EnqueuePostAsync([catalog.Items[1], catalog.Items[0]], ct)).Ok && q.Snapshot().Count == 2,
                "duplicate item rejects entire second batch");
            check(q.Cancel(canceled).Ok && (await Wait(q, canceled)).CanRetry, "cancel selected item without canceling siblings");
            var saved = await Wait(q, movie);
            check(saved.FilePath is not null && File.ReadAllBytes(saved.FilePath).SequenceEqual(mp4) &&
                handler.OtherRequests == 0, "exact video saved and unchecked media not downloaded");
            check(!File.ReadAllText(Path.Combine(profile, "downloads.json")).Contains("transient") &&
                !File.ReadAllText(Path.Combine(profile, "downloads.json")).Contains("pinimg.com"), "no temporary CDN URLs in history");
        }

        handler.Block = false;
        handler.Reverse = true;
        await using (var q = Open())
        {
            check((await q.RetryAsync(canceled, ct)).Ok, "restarted post job accepted");
            var restored = await Wait(q, canceled);
            check(restored.FilePath is not null && File.ReadAllBytes(restored.FilePath).SequenceEqual(png) &&
                handler.OtherRequests == 0, "stable identity keeps retry on the same photo after reordering");
            check((await q.EnqueuePostAsync([x.Items[2]], ct)).Ok, "animated X GIF queued");
            var gif = await Wait(q, q.Snapshot().Single(r => r.Media?.Kind == PostMediaKind.Gif).Id);
            check(gif.FilePath is not null && gif.FilePath.EndsWith(".gif") &&
                File.ReadAllBytes(gif.FilePath).AsSpan().StartsWith("GIF89a"u8), "animated MP4 encoded as genuine GIF");
            foreach (var path in new[] { "invalid.gif", "truncated.png", "refused.png" })
            {
                var direct = PostAddress.Parse("https://i.pinimg.com/" + path)!;
                var batch = await q.InspectPostAsync(direct, null, ct);
                await q.EnqueuePostAsync(batch.Items, ct);
                var failed = await Wait(q, q.Snapshot().Single(r => r.Url.EndsWith(path)).Id);
                check(failed.Status == DownloadStatus.Failed && failed.FilePath is null && handler.OutsideRequests == 0,
                    "rejected unsafe post output " + path);
            }
            handler.Replace = true;
            bool missing = false;
            try { await new PostReader(new VideoDownloader(tools), network).ResolveAsync(pin.Url, restored.Media!, ct); }
            catch (DownloadException) { missing = true; }
            check(missing && handler.OtherRequests == 0, "changed post cannot substitute a different file on retry");
        }
        await using (var q = Open())
        {
            check(q.HistoryWarning is null && q.Snapshot().Count(r => r.FilePath is not null) == 3,
                "reloaded photo, GIF and video history with no legacy data damage");
        }
    }
}
