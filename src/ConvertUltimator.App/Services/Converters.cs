using ConvertUltimator.App.Services.Demo;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Converters.Images;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Infrastructure;

namespace ConvertUltimator.App.Services;

/// <summary>The one place that lists the converters.</summary>
public static class Converters
{
    public static IReadOnlyList<IConverter> Create(bool demo, IAppLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        return demo ? DemoConverter.CreateSet() :
        [
            new ImageConverter(log),
            new PdfConverter(log),
            new TextConverter(log),
            new LibreOfficeConverter(new ProcessRunner(), log),
            new FfmpegConverter(new ProcessRunner(), log, new FfmpegFinder()),
        ];
    }
}
