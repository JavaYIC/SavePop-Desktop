using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SavePop.Core;
using SavePop.Protocol;

namespace SavePop.App;

public partial class PostPicker : Window
{
    private readonly DownloadQueue queue;
    private readonly PostHint[] hints;
    private readonly CancellationTokenSource lifetime = new();
    private PostTile[] tiles = [];
    private bool submitting;
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(nameof(Columns), typeof(int), typeof(PostPicker), new PropertyMetadata(3));
    public int Columns { get => (int)GetValue(ColumnsProperty); private set => SetValue(ColumnsProperty, value); }
    internal PostAddress Post { get; }
    internal int Added { get; private set; }

    internal PostPicker(DownloadQueue queue, PostAddress post, PostHint[] hints)
    {
        this.queue = queue;
        this.hints = hints;
        Post = post;
        InitializeComponent();
        SiteTitle.Text = post.Site == PostSite.Zhihu ? "知乎" : post.Site.ToString();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 32);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height - 32);
        Scroller.SizeChanged += (_, _) => AdjustColumns();
        Loaded += async (_, _) => await ReadAsync();
    }

    private void AdjustColumns() =>
        Columns = Math.Min(Math.Max(1, tiles.Length), Math.Clamp((int)(Scroller.ActualWidth / 194), 2, 5));

    private async void RetryRead(object sender, RoutedEventArgs e) => await ReadAsync();

    private async Task ReadAsync()
    {
        var token = lifetime.Token;
        Retry.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Message.Text = "正在读取帖子…";
        try
        {
            var data = await queue.InspectPostAsync(Post, hints, token);
            if (token.IsCancellationRequested) return;
            if (data.Items.Count == 0)
            {
                ShowError(data.Notice ?? "没有可选的媒体。");
                return;
            }
            State.Visibility = Visibility.Collapsed;
            Filters.Visibility = Scroller.Visibility = Visibility.Visible;
            tiles = data.Items.Select(m => new PostTile(m, Post.Requested == m.Number ||
                (data.Items.Count == 1 && Post.Requested is null), UpdateCount)).ToArray();
            Tiles.ItemsSource = tiles;
            AdjustColumns();
            SetupGroup(Photos, PostMediaKind.Photo, "图片");
            SetupGroup(Gifs, PostMediaKind.Gif, "GIF");
            SetupGroup(Videos, PostMediaKind.Video, "视频");
            SetNotice(Post.Requested is not null && !tiles.Any(t => t.Selected)
                ? "链接指定的项目不可用，请核对后选择其他项目。" : data.Notice);
            UpdateCount();
            AllButton.Focus();
            await Parallel.ForEachAsync(tiles, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                async (tile, ct) =>
                {
                    var data = await queue.PostPreviewAsync(tile.Item, ct).ConfigureAwait(false);
                    if (data is null || Preview(data) is not { } image || ct.IsCancellationRequested) return;
                    await Dispatcher.InvokeAsync(() => tile.SetImage(image), System.Windows.Threading.DispatcherPriority.Background, ct);
                });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"Post picker: {ex.GetType().Name}");
            if (tiles.Length == 0) ShowError("读取帖子失败，请检查页面和网络后重试。");
            else SetNotice("部分预览不可用，仍可按序号选择。");
        }
    }

    private static BitmapImage? Preview(byte[] data)
    {
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile |
                BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if (width < 1 || height < 1 || (long)width * height > 48_000_000) return null;
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (width >= height) image.DecodePixelWidth = Math.Min(280, width);
            else image.DecodePixelHeight = Math.Min(280, height);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or
            InvalidOperationException or FormatException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private void ShowError(string text)
    {
        Message.Text = text;
        Progress.Visibility = Visibility.Collapsed;
        Retry.Visibility = Visibility.Visible;
        Retry.Focus();
    }

    private void SetNotice(string? text, bool error = false)
    {
        Notice.Text = text;
        Notice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        Notice.SetResourceReference(ForegroundProperty, error ? "Danger" : "Muted");
    }

    private void SetupGroup(Button button, PostMediaKind kind, string label)
    {
        int count = tiles.Count(t => t.Item.Kind == kind);
        button.Content = $"{label} {count}";
        button.ToolTip = $"只选{label}";
        button.Visibility = count > 0 && count < tiles.Length ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCount()
    {
        int selected = tiles.Count(tile => tile.Selected);
        Count.Text = $"已选 {selected} / {tiles.Length} 项";
        Confirm.IsEnabled = !submitting && selected > 0;
        ClearButton.IsEnabled = selected > 0;
    }

    private void SelectGroup(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || submitting) return;
        foreach (var tile in tiles) tile.Selected = tag == "All" || tile.Item.Kind.ToString() == tag;
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (submitting || !Confirm.IsEnabled) return;
        var selection = tiles.Where(t => t.Selected).Select(t => t.Item).ToArray();
        var token = lifetime.Token;
        submitting = true;
        Filters.IsEnabled = Scroller.IsEnabled = Confirm.IsEnabled = Cancel.IsEnabled = false;
        try
        {
            var result = await queue.EnqueuePostAsync(selection, token);
            if (token.IsCancellationRequested) return;
            if (result.Ok)
            {
                Added = selection.Length;
                submitting = false;
                Close();
                return;
            }
            SetNotice(result.Error, true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            submitting = false;
            if (!token.IsCancellationRequested)
            {
                Filters.IsEnabled = Scroller.IsEnabled = Cancel.IsEnabled = true;
                UpdateCount();
            }
        }
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Close();

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) SelectGroup(AllButton, e);
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) Submit(Confirm, e);
        else return;
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (submitting) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        lifetime.Cancel();
        lifetime.Dispose();
        base.OnClosed(e);
    }
}

internal sealed class PostTile(PostMedia item, bool selected, Action changed) : INotifyPropertyChanged
{
    public PostMedia Item => item;
    public string Caption => $"{item.Number:D2}   " + (item.Kind switch
    {
        PostMediaKind.Photo => "图片",
        PostMediaKind.Gif => "GIF",
        _ => "视频"
    });
    public string Size => item.Width > 0 && item.Height > 0 ? $"{item.Width} × {item.Height}" : "";
    public string AccessibleName => $"{(item.Post.Site == PostSite.Zhihu ? item.Title : Caption)} {Size}".Trim();
    public string Icon => item.Kind == PostMediaKind.Video ? "\uE714" : "\uEB9F";
    public bool Selected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            changed();
        }
    }

    public BitmapImage? Thumbnail { get; private set; }
    public bool HasThumbnail => Thumbnail is not null;

    internal void SetImage(BitmapImage image)
    {
        Thumbnail = image;
        PropertyChanged?.Invoke(this, new(nameof(Thumbnail)));
        PropertyChanged?.Invoke(this, new(nameof(HasThumbnail)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
