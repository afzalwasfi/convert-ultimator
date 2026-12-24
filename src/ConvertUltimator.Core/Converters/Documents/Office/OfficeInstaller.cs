using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>Gets LibreOffice with winget, Windows' own package manager.</summary>
internal static partial class OfficeInstaller
{
    public static readonly string[] Arguments =
    [
        "install", "--id", "TheDocumentFoundation.LibreOffice", "-e", "--source", "winget", "--silent",
        "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity",
    ];

    /// <summary>winget is an app alias in the user's WindowsApps folder, which may be missing from PATH.</summary>
    public static string? FindWinget()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        return OfficeLocator.OnPath("winget.exe") ?? (File.Exists(alias) ? alias : null);
    }

    public static async Task InstallAsync(IProcessRunner runner, string? winget, IProgress<double> progress, CancellationToken ct)
    {
        if (winget is null)
        {
            throw new ConversionException("Windows' app installer (winget) is missing, so please download LibreOffice from its website.");
        }

        ProcessResult result;
        try
        {
            result = await runner.RunAsync(winget, Arguments, TimeSpan.FromHours(1), ct, outputEncoding: Encoding.UTF8, onOutput: text =>
            {
                if (Downloaded().Matches(text) is { Count: > 0 } found && Share(found[^1]) is { } share)
                {
                    progress.Report(share * 0.8);
                }
            }).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new ConversionException("Installing LibreOffice took too long and was stopped.", ex);
        }

        if (Explain(result.ExitCode) is { } problem)
        {
            throw new ConversionException(problem);
        }

        progress.Report(1);
    }

    /// <summary>Null when it is installed. Codes: https://github.com/microsoft/winget-cli/blob/master/doc/windows/package-manager/winget/returnCodes.md</summary>
    internal static string? Explain(int exitCode) => unchecked((uint)exitCode) switch
    {
        // Installed, needs a restart to finish, or was there already.
        0 or 0x8A150109 or 0x8A15010B or 0x8A150061 or 0x8A15010E or 0x8A15004F or 0x8A15002B => null,

        // 1223 and 1602 are Windows' own codes for "the user said no".
        0x8A15010C or 0x800704C7 or 1223 or 1602 or 0x80070642 => "LibreOffice was not installed because the Windows permission prompt was declined.",
        0x8A150102 => "Another installation is in progress, so wait for it to finish and try again.",
        0x8A150105 => "There isn't enough disk space to install LibreOffice.",
        0x8A150107 or 0x8A150008 or 0x8A15002E or 0x8A150086 => "LibreOffice could not be downloaded, so check your internet connection and try again.",
        0x8A150011 => "The LibreOffice download was damaged, so nothing was installed.",
        0x8A15010F or 0x8A15003A or 0x8A15001B or 0x8A15001C => "Your organization's policy blocks installing LibreOffice.",
        0x8A150019 => "Installing LibreOffice needs administrator rights.",
        var code => string.Create(CultureInfo.InvariantCulture, $"LibreOffice could not be installed (code 0x{code:X8}). The Windows permission prompt may have been declined."),
    };

    private static double? Share(Match m)
    {
        static double Bytes(string number, string unit) => double.Parse(number, CultureInfo.InvariantCulture) * unit switch { "GB" => 1e9, "MB" => 1e6, "KB" => 1e3, _ => 1 };
        var total = Bytes(m.Groups[3].Value, m.Groups[4].Value);
        return total > 0 ? Math.Clamp(Bytes(m.Groups[1].Value, m.Groups[2].Value) / total, 0, 1) : null;
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?) ?(B|KB|MB|GB) ?/ ?(\d+(?:\.\d+)?) ?(B|KB|MB|GB)")]
    private static partial Regex Downloaded();
}
