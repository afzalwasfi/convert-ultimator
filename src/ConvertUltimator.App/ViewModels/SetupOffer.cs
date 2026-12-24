using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ConvertUltimator.App.Batch;
using ConvertUltimator.Core;

namespace ConvertUltimator.App.ViewModels;

/// <summary>A free program some files wait for: what it is, why, how big, and a button. Nothing is fetched before that click.</summary>
public sealed partial class SetupOffer(EngineSetup setup, IAppLog log, Action finished, Action<string> open) : ObservableObject
{
    private CancellationTokenSource? _stop;

    public EngineSetup Setup => setup;

    public string Name => setup.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial int Files { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(CanInstall), nameof(CanOpenSite))]
    public partial bool IsInstalling { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    public partial double Percent { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text), nameof(HasError), nameof(ButtonText))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    public string Title => $"{(Files == 1 ? "1 file waits" : $"{Texts.Number(Files)} files wait")} for {Name}";

    public string Text => IsInstalling ? $"Setting up {Name}, {Percent:0} %"
        : Error ?? $"A free program, {setup.Reason}, {setup.Size}.{(setup.InstallAsync is null ? " Install it from its website, then come back." : string.Empty)}";

    public string ButtonText => HasError ? "Try again" : $"Set up {Name}";

    public string SiteText => $"Open the {Name} website";

    public bool CanInstall => setup.InstallAsync is not null && !IsInstalling;

    public bool CanOpenSite => setup.InstallAsync is null;

    [RelayCommand]
    public async Task InstallAsync()
    {
        if (setup.InstallAsync is not { } install || IsInstalling)
        {
            return;
        }

        IsInstalling = true;
        Error = null;
        Percent = 0;
        _stop = new CancellationTokenSource();
        try
        {
            // Progress{T} brings the numbers back to the window's thread.
            await install(new Progress<double>(p => Percent = Math.Max(Percent, Math.Round(Math.Clamp(p, 0, 1) * 100))), _stop.Token);
            log.Info($"{Name} was set up");
        }
        catch (OperationCanceledException)
        {
            log.Info($"Setting up {Name} was cancelled");
        }
        catch (Exception ex)
        {
            log.Error($"Setting up {Name}", ex);
            Error = ex is ConversionException ? ex.Message : $"{Name} could not be set up. Check your internet connection and try again.";
        }
        finally
        {
            _stop.Dispose();
            _stop = null;
            IsInstalling = false;
        }

        finished();
    }

    [RelayCommand]
    public void Cancel() => _stop?.Cancel();

    [RelayCommand]
    private void OpenSite() => open(setup.Website);
}
