using System.Security;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>
/// A LibreOffice profile of our own, so the user's settings, extensions and open windows are never touched.
/// Its first start is slow, so it is kept and used again; a lock file stops two copies of the app from sharing it.
/// </summary>
internal sealed class OfficeProfile : IDisposable
{
    private readonly FileStream _lock;

    private OfficeProfile(string folder, FileStream @lock) => (Folder, _lock) = (folder, @lock);

    public string Folder { get; }

    private string Profile => Path.Combine(Folder, "profile");

    /// <summary>An address, because LibreOffice wants one: file:///C:/...</summary>
    public string Address => new Uri(Profile + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/');

    public static OfficeProfile Take(string root)
    {
        for (var n = 1; ; n++)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, n.ToString(System.Globalization.CultureInfo.InvariantCulture))).FullName;
            try
            {
                var taken = new OfficeProfile(folder, new FileStream(Path.Combine(folder, "in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                taken.Prepare();
                return taken;
            }
            catch (IOException) when (n < 32)
            {
                // Another copy of the app is using this one.
            }
        }
    }

    private void Prepare()
    {
        // Left over from a crash.
        foreach (var old in Directory.GetDirectories(Folder, "job-*"))
        {
            Remove(old);
        }

        var settings = Path.Combine(Profile, "user", "registrymodifications.xcu");
        if (!File.Exists(settings))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            File.WriteAllText(settings, Settings(), new UTF8Encoding(false));
        }
    }

    /// <summary>After a crash the profile may be damaged.</summary>
    public void Reset()
    {
        Remove(Profile);
        Prepare();
    }

    public string NewJob() => Directory.CreateDirectory(Path.Combine(Folder, "job-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public static void Remove(string folder)
    {
        // A program that was just stopped can hold its files for a moment.
        for (var attempt = 0; attempt < 10 && Directory.Exists(folder); attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    public void Dispose() => _lock.Dispose();

    /// <summary>Documents are untrusted: no macros, no active content, nothing loaded from links, and a proxy that doesn't exist as a second wall.</summary>
    private static string Settings()
    {
        const string scripting = "Office.Common/Security/Scripting";
        const string inet = "Inet/Settings";
        (string Path, string Name, string Value)[] items =
        [
            (scripting, "DisableMacrosExecution", "true"),
            (scripting, "MacroSecurityLevel", "3"),
            (scripting, "BlockUntrustedRefererLinks", "true"),
            (scripting, "DisableActiveContent", "true"),
            (scripting, "DisableOLEAutomation", "true"),
            ("Office.Writer/Content/Update", "Link", "2"),
            ("Office.Calc/Content/Update", "Link", "2"),
            ("Office.Common/Misc", "FirstRun", "false"),
            ("Office.Common/Misc", "CrashReport", "false"),
            (inet, "ooInetProxyType", "2"),
            (inet, "ooInetHTTPProxyName", "127.0.0.1"),
            (inet, "ooInetHTTPProxyPort", "9"),
            (inet, "ooInetHTTPSProxyName", "127.0.0.1"),
            (inet, "ooInetHTTPSProxyPort", "9"),
            (inet, "ooInetNoProxy", string.Empty),
        ];
        var lines = items.Select(i => $"""<item oor:path="/org.openoffice.{i.Path}"><prop oor:name="{i.Name}" oor:op="fuse"><value>{SecurityElement.Escape(i.Value)}</value></prop></item>""");
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <oor:items xmlns:oor="http://openoffice.org/2001/registry" xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
            {string.Join('\n', lines)}
            </oor:items>
            """;
    }
}
