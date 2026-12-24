using CommunityToolkit.Mvvm.ComponentModel;
using ConvertUltimator.App.Batch;
using ConvertUltimator.Core;

namespace ConvertUltimator.App.ViewModels;

public enum QualityLevel
{
    Smaller,
    Balanced,
    Best,
    Exact,
}

/// <param name="Width">A percentage when there is no height.</param>
public sealed record SizePreset(string Name, string Detail, int Width, int Height)
{
    public bool IsPercent => Width > 0 && Height == 0;

    public bool IsCustom => Width == 0;

    public override string ToString() => Detail.Length == 0 ? Name : $"{Name}, {Detail}";
}

/// <summary>The few choices that apply to the whole batch.</summary>
public sealed partial class OptionsViewModel : ObservableObject
{
    private const int SmallerQuality = 60;
    private const int BalancedQuality = 80;
    private const int BestQuality = 92;

    public static IReadOnlyList<SizePreset> SizePresets { get; } =
    [
        new("Full HD", "1920 × 1080", 1920, 1080),
        new("4K", "3840 × 2160", 3840, 2160),
        new("HD", "1280 × 720", 1280, 720),
        new("Square", "1080 × 1080", 1080, 1080),
        new("Half the size", "50 %", 50, 0),
        new("A quarter", "25 %", 25, 0),
        new("My own size", string.Empty, 0, 0),
    ];

    /// <summary>Something that decides the result has changed.</summary>
    public event Action? Changed;

    /// <summary>Only where the result goes has changed.</summary>
    public event Action? PlaceChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConvert), nameof(IsCompress), nameof(IsResize), nameof(ShowTargetSize))]
    public partial Job Job { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSmaller), nameof(IsBalanced), nameof(IsBest), nameof(QualityText))]
    public partial QualityLevel Quality { get; set; } = QualityLevel.Balanced;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QualityText))]
    public partial double ExactQuality { get; set; } = BalancedQuality;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQualityOpen))]
    public partial bool UseTargetSize { get; set; }

    [ObservableProperty]
    public partial decimal? TargetMegabytes { get; set; } = 10;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomSize), nameof(ShowFit), nameof(FitHint))]
    public partial SizePreset Size { get; set; } = SizePresets[0];

    [ObservableProperty]
    public partial decimal? CustomWidth { get; set; } = 1600;

    [ObservableProperty]
    public partial decimal? CustomHeight { get; set; } = 1200;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFit), nameof(FitHint))]
    public partial bool IsFill { get; set; }

    [ObservableProperty]
    public partial bool RemoveDetails { get; set; }

    [ObservableProperty]
    public partial bool Join { get; set; }

    /// <summary>Set by the window's view model: some lane could be joined.</summary>
    [ObservableProperty]
    public partial bool CanJoin { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNextToOriginals), nameof(OutputFolderText))]
    public partial bool UseFolder { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OutputFolderText))]
    public partial string? OutputFolder { get; set; }

    public bool IsConvert
    {
        get => Job == Job.Convert;
        set => Job = value ? Job.Convert : Job;
    }

    public bool IsCompress
    {
        get => Job == Job.Compress;
        set => Job = value ? Job.Compress : Job;
    }

    public bool IsResize
    {
        get => Job == Job.Resize;
        set => Job = value ? Job.Resize : Job;
    }

    public bool IsSmaller
    {
        get => Quality == QualityLevel.Smaller;
        set => Quality = value ? QualityLevel.Smaller : Quality;
    }

    public bool IsBalanced
    {
        get => Quality == QualityLevel.Balanced;
        set => Quality = value ? QualityLevel.Balanced : Quality;
    }

    public bool IsBest
    {
        get => Quality == QualityLevel.Best;
        set => Quality = value ? QualityLevel.Best : Quality;
    }

    public bool IsFit
    {
        get => !IsFill;
        set => IsFill = !value;
    }

    public bool IsNextToOriginals
    {
        get => !UseFolder;
        set => UseFolder = !value;
    }

    public bool ShowTargetSize => Job != Job.Resize;

    /// <summary>A size limit decides the quality by itself.</summary>
    public bool IsQualityOpen => !(UseTargetSize && ShowTargetSize);

    public string QualityText => $"{ExactQuality:0}";

    public bool IsCustomSize => Size.IsCustom;

    public bool ShowFit => !Size.IsPercent;

    public string FitHint => IsFill
        ? "Exactly this size. What sticks out is cut off."
        : "The whole picture, no larger than this. Small pictures stay as they are.";

    public string OutputFolderText => OutputFolder ?? "No folder chosen yet";

    public BatchOptions ToBatch()
    {
        var resize = Job != Job.Resize ? ResizeMode.None : Size.IsPercent ? ResizeMode.Percent : IsFill ? ResizeMode.Fill : ResizeMode.Fit;
        var (width, height) = resize == ResizeMode.None ? (0, 0)
            : Size.IsCustom ? ((int)(CustomWidth ?? 0), (int)(CustomHeight ?? 0))
            : (Size.Width, Size.Height);

        // A crop needs both sides; with one it can only be a fit.
        if (resize == ResizeMode.Fill && (width == 0 || height == 0))
        {
            resize = ResizeMode.Fit;
        }

        return new BatchOptions(
            Job,
            Quality == QualityLevel.Balanced ? null : (int)ExactQuality,
            UseTargetSize && ShowTargetSize && TargetMegabytes is > 0 and { } mb ? (long)(mb * 1024 * 1024) : null,
            resize,
            width,
            height,
            RemoveDetails);
    }

    /// <summary>Why nothing can start, or null.</summary>
    public string? Problem => Job == Job.Resize && Size.IsCustom && (CustomWidth ?? 0) == 0 && (CustomHeight ?? 0) == 0
        ? "Enter a width or a height."
        : UseTargetSize && ShowTargetSize && TargetMegabytes is not > 0 ? "Enter a size limit."
        : UseFolder && OutputFolder is null ? "Choose a folder to save in." : null;

    partial void OnJobChanged(Job value)
    {
        OnPropertyChanged(nameof(IsQualityOpen));
        Changed?.Invoke();
    }

    partial void OnQualityChanged(QualityLevel value)
    {
        ExactQuality = value switch
        {
            QualityLevel.Smaller => SmallerQuality,
            QualityLevel.Balanced => BalancedQuality,
            QualityLevel.Best => BestQuality,
            _ => ExactQuality,
        };
        Changed?.Invoke();
    }

    partial void OnExactQualityChanged(double value)
    {
        // The slider was moved by hand when it no longer matches the chosen level.
        var level = value switch
        {
            SmallerQuality => QualityLevel.Smaller,
            BalancedQuality => QualityLevel.Balanced,
            BestQuality => QualityLevel.Best,
            _ => QualityLevel.Exact,
        };
        if (level != Quality)
        {
            Quality = level;
        }
        else if (level == QualityLevel.Exact)
        {
            Changed?.Invoke();
        }
    }

    partial void OnUseTargetSizeChanged(bool value) => Changed?.Invoke();

    partial void OnTargetMegabytesChanged(decimal? value) => Changed?.Invoke();

    partial void OnSizeChanged(SizePreset value) => Changed?.Invoke();

    partial void OnCustomWidthChanged(decimal? value) => Changed?.Invoke();

    partial void OnCustomHeightChanged(decimal? value) => Changed?.Invoke();

    partial void OnIsFillChanged(bool value) => Changed?.Invoke();

    partial void OnRemoveDetailsChanged(bool value) => Changed?.Invoke();

    partial void OnJoinChanged(bool value) => Changed?.Invoke();

    partial void OnUseFolderChanged(bool value) => PlaceChanged?.Invoke();

    partial void OnOutputFolderChanged(string? value) => PlaceChanged?.Invoke();
}
