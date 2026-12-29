using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TBarX.Views;

internal sealed class StatusAreaBackgroundMediaController : IDisposable
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".mp4", ".mov"
    };

    private static readonly TimeSpan DefaultGifFrameDelay = TimeSpan.FromMilliseconds(100);

    private readonly Image _image;
    private readonly MediaElement _video;
    private readonly DispatcherTimer _gifTimer = new(DispatcherPriority.Render);
    private IReadOnlyList<BitmapFrame> _gifFrames = [];
    private int _gifFrameIndex;
    private string? _sourcePath;
    private bool _disposed;
    private bool _isActive = true;
    private bool _videoPausedForInactive;

    public event EventHandler? SourceFailed;

    public StatusAreaBackgroundMediaController(Image image, MediaElement video)
    {
        _image = image ?? throw new ArgumentNullException(nameof(image));
        _video = video ?? throw new ArgumentNullException(nameof(video));
        _gifTimer.Tick += GifTimer_Tick;
        _video.MediaOpened += Video_MediaOpened;
        _video.MediaEnded += Video_MediaEnded;
        _video.MediaFailed += Video_MediaFailed;
    }

    public static bool IsSupportedPath(string path)
        => SupportedExtensions.Contains(Path.GetExtension(path));

    public bool SetSource(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || !IsSupportedPath(path))
        {
            Stop();
            return false;
        }

        string fullPath = Path.GetFullPath(path);
        if (string.Equals(_sourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        Stop();
        _sourcePath = fullPath;
        string extension = Path.GetExtension(fullPath);
        try
        {
            if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".mov", StringComparison.OrdinalIgnoreCase))
            {
                _video.Source = new Uri(fullPath);
                _video.Visibility = System.Windows.Visibility.Visible;
                return true;
            }

            if (extension.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            {
                LoadGif(new Uri(fullPath));
                return true;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 520;
            bitmap.UriSource = new Uri(fullPath);
            bitmap.EndInit();
            bitmap.Freeze();
            _image.Source = bitmap;
            _image.Visibility = System.Windows.Visibility.Visible;
            return true;
        }
        catch (Exception exception)
        {
            App.LogException($"Loading status area background '{fullPath}'", exception);
            Stop();
            SourceFailed?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    public void Stop()
    {
        _gifTimer.Stop();
        _gifFrames = [];
        _gifFrameIndex = 0;
        _image.Source = null;
        _image.Visibility = System.Windows.Visibility.Collapsed;
        _video.Stop();
        _video.Source = null;
        _video.Visibility = System.Windows.Visibility.Collapsed;
        _videoPausedForInactive = false;
        _sourcePath = null;
    }

    public void SetActive(bool active)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isActive == active)
        {
            return;
        }

        _isActive = active;
        if (!active)
        {
            _gifTimer.Stop();
            if (_video.Source is not null)
            {
                _video.Pause();
                _videoPausedForInactive = true;
            }

            return;
        }

        if (_gifFrames.Count > 1)
        {
            _gifTimer.Start();
        }

        if (_videoPausedForInactive && _video.Source is not null)
        {
            _videoPausedForInactive = false;
            _video.Play();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Stop();
        _gifTimer.Tick -= GifTimer_Tick;
        _video.MediaOpened -= Video_MediaOpened;
        _video.MediaEnded -= Video_MediaEnded;
        _video.MediaFailed -= Video_MediaFailed;
        _disposed = true;
    }

    private void LoadGif(Uri uri)
    {
        var decoder = new GifBitmapDecoder(
            uri,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        _gifFrames = decoder.Frames;
        if (_gifFrames.Count == 0)
        {
            throw new InvalidDataException("The GIF does not contain any frames.");
        }

        foreach (BitmapFrame frame in _gifFrames)
        {
            if (frame.CanFreeze)
            {
                frame.Freeze();
            }
        }

        _image.Visibility = System.Windows.Visibility.Visible;
        ShowGifFrame(0);
        if (_isActive && _gifFrames.Count > 1)
        {
            _gifTimer.Start();
        }
    }

    private void ShowGifFrame(int index)
    {
        _gifFrameIndex = index;
        BitmapFrame frame = _gifFrames[index];
        _image.Source = frame;
        _gifTimer.Interval = GetGifFrameDelay(frame);
    }

    private void GifTimer_Tick(object? sender, EventArgs e)
    {
        if (_gifFrames.Count > 1)
        {
            ShowGifFrame((_gifFrameIndex + 1) % _gifFrames.Count);
        }
    }

    private static TimeSpan GetGifFrameDelay(BitmapFrame frame)
    {
        if (frame.Metadata is BitmapMetadata metadata &&
            metadata.ContainsQuery("/grctlext/Delay") &&
            metadata.GetQuery("/grctlext/Delay") is ushort delayHundredths)
        {
            return TimeSpan.FromMilliseconds(Math.Max(delayHundredths * 10, 20));
        }

        return DefaultGifFrameDelay;
    }

    private void Video_MediaOpened(object? sender, System.Windows.RoutedEventArgs e)
    {
        if (_isActive)
        {
            _video.Play();
        }
        else
        {
            _video.Pause();
            _videoPausedForInactive = true;
        }
    }

    private void Video_MediaEnded(object? sender, System.Windows.RoutedEventArgs e)
    {
        _video.Position = TimeSpan.Zero;
        _video.Play();
    }

    private void Video_MediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        App.LogException(
            $"Playing status area background '{_sourcePath}'",
            e.ErrorException ?? new InvalidOperationException("The media decoder could not open the video."));
        Stop();
        SourceFailed?.Invoke(this, EventArgs.Empty);
    }
}
