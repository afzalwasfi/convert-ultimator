using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ConvertUltimator.App.Branding;

/// <summary>
/// The app mark drawn live for the header. It draws at the physical pixel size so the
/// hand-placed small variants stay on the pixel grid at any display scaling.
/// </summary>
public sealed class AppMarkView : Control
{
    /// <summary>Only the shapes, for use on the orange band.</summary>
    public bool IsBare { get; set; }

    public override void Render(DrawingContext context)
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var physical = (int)Math.Round(Math.Min(Bounds.Width, Bounds.Height) * scaling);
        if (physical <= 0)
        {
            return;
        }

        using (context.PushTransform(Matrix.CreateScale(1 / scaling, 1 / scaling)))
        {
            IconArt.Draw(context, physical, IsBare);
        }
    }
}
