using System.Runtime.CompilerServices;
using ConvertUltimator.Core.Converters.Images;

namespace ConvertUltimator.Tests;

public sealed class PictureRulesTests
{
    /// <summary>Some tests use the picture library directly, which must not happen before its rules are set.</summary>
    [ModuleInitializer]
    internal static void SetRules() => MagickSetup.Ensure();

    [Fact]
    public void Whoever_uses_the_picture_library_sets_its_rules_first()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src"));
        Assert.SkipUnless(Directory.Exists(root), "The source is not here.");
        var used = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or "Images"))
            .Select(f => (f, Text: File.ReadAllText(f)))
            .Where(f => f.Text.Contains("MagickImage(", StringComparison.Ordinal) || f.Text.Contains("MagickImageInfo(", StringComparison.Ordinal) || f.Text.Contains("MagickImageCollection(", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(used);
        Assert.All(used, f => Assert.True(f.Text.Contains("MagickSetup.Ensure()", StringComparison.Ordinal), f.f));

        static string Here([CallerFilePath] string path = "") => path;
    }
}
