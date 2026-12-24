using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;

namespace ConvertUltimator.App.Controls;

public enum StatusTone
{
    None,
    Done,
    Failed,
    Skipped,
    Setup,
}

/// <summary>The state of a row as a small drawing. Its meaning is always in words beside it, too.</summary>
public sealed class StatusIcon : Control
{
    public static readonly StyledProperty<StatusTone> ToneProperty = AvaloniaProperty.Register<StatusIcon, StatusTone>(nameof(Tone));

    static StatusIcon() => AffectsRender<StatusIcon>(ToneProperty);

    public StatusTone Tone
    {
        get => GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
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

    public override void Render(DrawingContext context)
    {
        var (icon, brush) = Tone switch
        {
            StatusTone.Done => ("IconCheck", "DoneBrush"),
            StatusTone.Failed => ("IconFailed", "FailedBrush"),
            StatusTone.Skipped => ("IconMinus", "MutedInkBrush"),
            StatusTone.Setup => ("IconSetup", "MutedInkBrush"),
            _ => (null, string.Empty),
        };
        if (icon is null || !this.TryFindResource(icon, ActualThemeVariant, out var shape) || !this.TryFindResource(brush, ActualThemeVariant, out var ink))
        {
            return;
        }

        IconView.Draw(context, Bounds.Size, (Geometry)shape!, (IBrush)ink!, 1.75);
    }
}
