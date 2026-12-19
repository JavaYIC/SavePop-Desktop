using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SavePop.App;
using SavePop.Core;
using SavePop.Protocol;

internal static partial class DesktopChecks
{
    private sealed class PostFixture : HttpMessageHandler
    {
        private readonly byte[] png;
        public PostFixture()
        {
            using var stream = new MemoryStream();
            var bitmap = BitmapSource.Create(32, 24, 96, 96, PixelFormats.Bgra32, null, new byte[32 * 24 * 4], 32 * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(stream);
            png = stream.ToArray();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string html = """
                <script id="__PWS_INITIAL_PROPS__">
                {"initialReduxState":{"pins":{"321":{"id":"321","carousel_data":{"carousel_slots":[
                  {"images":{"orig":{"url":"https://i.pinimg.com/01.png","width":320,"height":200}}},
                  {"images":{"orig":{"url":"https://i.pinimg.com/02.gif"}}},
                  {"videos":{"video_list":{"V":{"url":"https://v.pinimg.com/03.mp4","width":640,"height":360}}}},
                  {"images":{"orig":{"url":"https://i.pinimg.com/04.png"}}}
                ]}}}}}
                </script>
                """;
            var url = request.RequestUri!;
            if (url.AbsolutePath.Contains("/404/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = url.Host == "www.pinterest.com" ? new StringContent(html) : new ByteArrayContent(png)
            });
        }
    }

    private static void CheckPostWindow(string root, string ffmpeg)
    {
        string run = Directory.CreateDirectory(Path.Combine(root, "picker")).FullName;
        string folder = Path.Combine(run, "files");
        var store = new SavePopSettingsStore(run, folder);
        store.Save(new(folder, CheckUpdatesAutomatically: false));
        using var client = new HttpClient(new PostFixture());
        var queue = new DownloadQueue(run, folder, Path.GetDirectoryName(ffmpeg)!, new PostNetwork(client));
        var window = new MainWindow(queue, store)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -20000,
            Top = -20000
        };
        const string original = "https://www.pinterest.com/pin/321/";
        try
        {
            window.Show();
            window.UrlBox.Text = original;
            window.UpdateLayout();
            Click(window.PostButton);
            PostPicker Picker() => window.OwnedWindows.OfType<PostPicker>().Single();
            var picker = Picker();
            Check(!picker.ShowInTaskbar && picker.Owner == window, "typed post stays attached to the desktop window");
            Wait(() => picker.Tiles.Items.Count == 4 && picker.Tiles.Items.OfType<PostTile>().Any(t => t.HasThumbnail),
                "WPF shows post previews");
            Check(queue.Snapshot().Count == 0 && !picker.Confirm.IsEnabled, "opening a post never downloads it");
            foreach (var (width, height) in new[] { (420, 365), (680, 566), (980, 730) })
            {
                picker.Width = width;
                picker.Height = height;
                picker.UpdateLayout();
                Check(new FrameworkElement[] { picker.AllButton, picker.Photos, picker.Gifs, picker.Videos,
                    picker.ClearButton, picker.Confirm, picker.Count }.All(c => Fits(c, picker)) &&
                    picker.Confirm.TranslatePoint(new Point(0, picker.Confirm.ActualHeight), picker).Y <= picker.ActualHeight &&
                    Children(picker.Tiles).OfType<CheckBox>().All(c => Fits(c, picker)),
                    $"picker controls fit {width}x{height}");
            }
            Click(picker.AllButton);
            Check(picker.Count.Text == "已选 4 / 4 项", "all post items selectable");
            Click(picker.ClearButton);
            Check(!picker.Confirm.IsEnabled, "empty selection cannot be sent");
            Click(picker.Videos);
            Check(picker.Tiles.Items.OfType<PostTile>().Single(t => t.Selected).Item.Number == 3, "video selection");
            Click(picker.Gifs);
            Check(picker.Tiles.Items.OfType<PostTile>().Single(t => t.Selected).Item.Number == 2, "GIF selection");
            Click(picker.Photos);
            Check(picker.Count.Text == "已选 2 / 4 项", "photo selection");
            var box = Children(picker.Tiles).OfType<CheckBox>().First();
            var peer = new CheckBoxAutomationPeer(box);
            ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!).Toggle();
            Wait(() => picker.Count.Text == "已选 1 / 4 项", "accessible tile toggles");
            Click(picker.Confirm);
            Wait(() => !picker.IsVisible && queue.Snapshot().Count == 1 &&
                queue.Snapshot().Single().Status == DownloadStatus.Completed, "WPF saves only the checked item");
            var row = new DownloadRow(queue.Snapshot().Single(), queue.Plugins);
            Check(row.CanShowFile && !row.CanExtractAudio && row.Matches("图片") &&
                row.Title.EndsWith("04") && window.UrlBox.Text == "", "photo row can be located, never offers audio");
            window.UrlBox.Text = "https://example.invalid/keep-typed";
            var pipeName = "test-picker-" + Guid.NewGuid().ToString("N");
            var server = new PipeServer(queue, pipeName, window.OpenPostFromEdgeAsync);
            try
            {
                var opening = Task.Run(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                    await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await pipe.ConnectAsync(timeout.Token);
                    var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "select", url = original });
                    await BridgeFrames.WriteAsync(pipe, request, timeout.Token);
                    var bytes = await BridgeFrames.ReadAsync(pipe, timeout.Token);
                    return bytes is not null && JsonSerializer.Deserialize<BridgeReply>(bytes, JsonSerializerOptions.Web)!.Ok;
                });
                PostPicker? FromEdge() => Application.Current.Windows.OfType<PostPicker>().SingleOrDefault();
                Wait(() => opening.IsCompletedSuccessfully && opening.Result && FromEdge()?.IsLoaded == true,
                    "native selection frame opens real desktop picker");
                var browserPicker = FromEdge()!;
                Check(browserPicker.ShowInTaskbar && browserPicker.Owner is null &&
                    browserPicker.WindowStartupLocation == WindowStartupLocation.CenterScreen,
                    "Edge picker has its own taskbar entry");
                Wait(() => browserPicker.Tiles.Items.Count == 4, "browser post loaded");
                Click(browserPicker.Photos);
                browserPicker.WindowState = WindowState.Minimized;
                var reopen = window.OpenPostFromEdgeAsync(browserPicker.Post, [], CancellationToken.None);
                Wait(() => reopen.IsCompletedSuccessfully && reopen.Result.Ok && FromEdge() == browserPicker &&
                    browserPicker.WindowState == WindowState.Normal && browserPicker.Count.Text == "已选 2 / 4 项",
                    "same Edge post restores the existing picker and selection");
                Click(browserPicker.Cancel);
            }
            finally { server.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            Check(window.UrlBox.Text.EndsWith("keep-typed") && queue.Snapshot().Count == 1, "cancel preserves typed link and queue");
            window.UrlBox.Text = "https://www.pinterest.com/pin/404/";
            Click(window.PostButton);
            Wait(() => Picker().Retry.IsVisible && !Picker().Confirm.IsEnabled, "failed discovery offers retry");
            Click(Picker().Cancel);
            var last = window.OpenPostFromEdgeAsync(PostAddress.Parse(original)!, [], CancellationToken.None);
            Wait(() => last.IsCompletedSuccessfully && last.Result.Ok, "reopen after picker cancel");
            window.Close();
            Check(!Application.Current.Windows.OfType<PostPicker>().Any(), "closing SavePop leaves no orphan browser picker");
        }
        finally
        {
            queue.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (window.IsVisible) window.Close();
        }
    }
}
