using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using ConvertUltimator.App.Batch;

namespace ConvertUltimator.App.Controls;

/// <summary>The flat colour of a kind of file with its sign on it. The same colour is its band on the tape.</summary>
public sealed class KindTile : Control
{
    public static readonly StyledProperty<FileKind> KindProperty = AvaloniaProperty.Register<KindTile, FileKind>(nameof(Kind));

    /// <summary>A light tile, for files without a preview.</summary>
    public static readonly StyledProperty<bool> IsQuietProperty = AvaloniaProperty.Register<KindTile, bool>(nameof(IsQuiet));

    static KindTile() => AffectsRender<KindTile>(KindProperty, IsQuietProperty);

    public FileKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public bool IsQuiet
    {
        get => GetValue(IsQuietProperty);
        set => SetValue(IsQuietProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property.Name == "ActualThemeVariant")
        {
            InvalidateVisual();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new NoneAutomationPeer(this);

    public override void Render(DrawingContext context) => Draw(this, context, Bounds.Size, Kind, IsQuiet);

    internal static void Draw(Control owner, DrawingContext context, Size size, FileKind kind, bool quiet)
    {
        IBrush? Find(string key) => owner.TryFindResource(key, owner.ActualThemeVariant, out var value) ? value as IBrush : null;
        context.DrawRectangle(Find(quiet ? $"{kind}TintBrush" : $"{kind}Brush"), null, new Rect(size), 4, 4);
        if (owner.TryFindResource($"Icon{kind}", owner.ActualThemeVariant, out var icon) && icon is Geometry shape && Find(quiet ? $"{kind}Brush" : "OnKindBrush") is { } ink)
        {
            var side = Math.Round(Math.Min(size.Width, size.Height) * 0.56);
            using (context.PushTransform(Matrix.CreateTranslation(Math.Round((size.Width - side) / 2), Math.Round((size.Height - side) / 2))))
            {
                IconView.Draw(context, new Size(side, side), shape, ink, 1.75);
            }
        }
    }
}
