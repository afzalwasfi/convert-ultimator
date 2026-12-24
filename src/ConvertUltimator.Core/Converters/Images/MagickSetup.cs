using ImageMagick;
using ImageMagick.Configuration;

namespace ConvertUltimator.Core.Converters.Images;

/// <summary>
/// Locks the picture library down before its first use. Anything else that uses Magick.NET must call <see cref="Ensure"/> first,
/// because the library reads its rules only once.
/// </summary>
public static class MagickSetup
{
    // Only plain picture formats. Everything that can fetch, run or include something else (URL, MSL, MVG, MSVG, PS, PDF, text) stays shut.
    private const string Policy =
        """
        <policymap>
          <policy domain="delegate" rights="none" pattern="*"/>
          <policy domain="filter" rights="none" pattern="*"/>
          <policy domain="coder" rights="none" pattern="*"/>
          <policy domain="coder" rights="read|write" pattern="{JPEG,JPG,PNG,PNG8,PNG24,PNG32,WEBP,AVIF,GIF,BMP,BMP3,TIFF,TIF,ICO,ICON,JXL,JP2,J2K,TGA,XC}"/>
          <policy domain="coder" rights="read" pattern="{HEIC,HEIF,PSD,DNG,SVG}"/>
          <policy domain="path" rights="none" pattern="@*"/>
          <policy domain="path" rights="none" pattern="|*"/>
        </policymap>
        """;

    private static readonly Lazy<bool> Ready = new(Start);

    /// <summary>Memory that pictures being worked on may use together.</summary>
    internal static long Budget { get; } = Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2, 1L << 30, 12L << 30);

    /// <returns>False when the library was used before this and so runs without the strict rules.</returns>
    public static bool Ensure() => Ready.Value;

    private static bool Start()
    {
        var files = ConfigurationFiles.Default;
        files.Policy.Data = Policy;
        files.Delegates.Data = "<delegatemap></delegatemap>";

        // A private folder, not the shared temp one. The library keeps files that are already there, so old rules have to go first.
        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
            "ConvertUltimator",
            $"magick-{typeof(MagickImage).Assembly.GetName().Version}");
        try
        {
            WriteTo(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another copy of the app may be writing the same files, or the folder is locked.
            folder = Directory.CreateTempSubdirectory("ConvertUltimator-").FullName;
            WriteTo(folder);
        }

        MagickNET.Initialize(files, folder);

        // Never fall back to the disk: a picture that doesn't fit has to fail, not fill the drive.
        ResourceLimits.Memory = (ulong)(Budget + (Budget / 2));
        ResourceLimits.Area = ResourceLimits.Memory;
        ResourceLimits.Disk = 0;
        ResourceLimits.Width = PictureSource.MaxSide;
        ResourceLimits.Height = PictureSource.MaxSide;
        ResourceLimits.ListLength = 20_000;

        // Counts for each picture. A little after ImageConverter has given up on it, so that a thread left behind ends as well.
        ResourceLimits.Time = (ulong)(ImageConverter.LongestPicture + TimeSpan.FromMinutes(1)).TotalSeconds;

        // The list of outside programs is read apart from the other rules, so one format of each sort is tried.
        return IsShut(MagickFormat.Mvg) && IsShut(MagickFormat.Ps);

        static bool IsShut(MagickFormat format)
        {
            try
            {
                using var probe = new MagickImage("viewbox 0 0 1 1"u8.ToArray(), new MagickReadSettings { Format = format });
                return false;
            }
            catch (MagickPolicyErrorException)
            {
                return true;
            }
            catch (MagickException)
            {
                return false;
            }
        }

        void WriteTo(string place)
        {
            Directory.CreateDirectory(place);
            foreach (var file in files.All)
            {
                var path = Path.Combine(place, file.FileName);
                if (!File.Exists(path) || File.ReadAllText(path) != file.Data)
                {
                    File.WriteAllText(path, file.Data);
                }
            }
        }
    }
}
