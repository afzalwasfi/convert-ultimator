using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Services;
using ConvertUltimator.App.ViewModels;

namespace ConvertUltimator.App.Controls;

/// <summary>The picture of a row, fetched only while the row is on screen. Until then, and for other files, the sign of its kind.</summary>
public sealed class Thumbnail : Control
{
    private CancellationTokenSource? _pending;
    private Bitmap? _image;

    /// <summary>Set once by the app.</summary>
    internal static Thumbnails? Source { get; set; }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Fetch();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Fetch();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _pending?.Cancel();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new NoneAutomationPeer(this);

    private void Fetch()
    {
        _pending?.Cancel();
        _pending = null;
        _image = null;
        if (DataContext is FileRow row && Source is { } source && Thumbnails.Handles(row.File))
        {
            var pending = _pending = new CancellationTokenSource();
            if (!source.TryGet(row.File, out _image, image => Dispatcher.UIThread.Post(() => Show(image, pending), DispatcherPriority.Background), pending.Token))
            {
                _image = null;
            }
        }

        InvalidateVisual();
    }

    private void Show(Bitmap? image, CancellationTokenSource asked)
    {
        if (!asked.IsCancellationRequested && asked == _pending)
        {
            _image = image;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_image is not { } image)
        {
            if (DataContext is FileRow row)
            {
                KindTile.Draw(this, context, Bounds.Size, FileKinds.Of(row.File.Format), quiet: true);
            }

            return;
        }

        // Fills the square from the middle of the picture.
        var side = Math.Min(image.Size.Width, image.Size.Height);
        var from = new Rect((image.Size.Width - side) / 2, (image.Size.Height - side) / 2, side, side);
        var to = new Rect(Bounds.Size);
        using (context.PushClip(new RoundedRect(to, 4)))
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
        {
            context.DrawImage(image, from, to);
        }
    }
}
