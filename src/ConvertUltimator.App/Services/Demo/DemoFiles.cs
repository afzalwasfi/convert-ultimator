using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ConvertUltimator.App.Services.Demo;

/// <summary>
/// A made-up folder for --demo: small drawn landscapes as photos and empty files with believable names and sizes.
/// It lives in the temporary folder and is deleted when the app closes.
/// </summary>
internal sealed class DemoFiles : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ConvertUltimator-demo-{Environment.ProcessId}");

    /// <summary>What gets "dropped": folders, and a few loose files.</summary>
    public IReadOnlyList<string> Paths { get; private set; } = [];

    public string OutputFolder => Path.Combine(_root, "Converted");

    /// <summary>Must run on the UI thread, because it draws.</summary>
    public void Create()
    {
        var scenes = Enumerable.Range(0, 12).Select(Scene).ToList();
        string[] places = ["harbour", "ridge trail", "old town", "ferry", "lookout", "market", "camp", "tide pools"];
        for (var i = 0; i < 46; i++)
        {
            var day = i < 20 ? "Day 1" : i < 36 ? "Day 2" : "Day 3";
            var extension = i % 5 == 3 ? "png" : i % 3 == 0 ? "jpg" : "heic";
            Write($"Norway trip/{day}/{places[i % places.Length]} {i + 1:00}.{extension}", 1.4 + (i * 37 % 41 / 10.0), scenes[i % scenes.Count]);
        }

        Write("Norway trip/panorama damaged.tiff", 7.9);
        Write("Norway trip/ferry crossing.mov", 58);
        Write("Norway trip/drone over the fjord.mp4", 74);
        Write("Interview/interview room.mkv", 41);
        foreach (var (name, mb) in new[] { ("intro", 11.2), ("part one", 26.4), ("part two", 23.8), ("closing", 9.1) })
        {
            Write($"Interview/{name}.wav", mb);
        }

        Write("Paperwork/rental agreement.docx", 0.21);
        Write("Paperwork/budget 2026.xlsx", 0.08);
        Write("Paperwork/slides for monday.pptx", 6.3);
        Write("Paperwork/packing list.txt", 0.004);
        Write("Paperwork/route notes.md", 0.011);
        Paths = [Path.Combine(_root, "Norway trip"), Path.Combine(_root, "Interview"), Path.Combine(_root, "Paperwork")];
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In the temporary folder, so the system clears it.
        }
    }

    private void Write(string relative, double megabytes, byte[]? start = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        file.Write(start ?? []);
        file.SetLength(Math.Max(file.Length, (long)(megabytes * 1024 * 1024)));
    }

    /// <summary>Sky, sun, two ridges and water, in one of six lights.</summary>
    private static byte[] Scene(int seed)
    {
        string[][] lights =
        [
            ["#F6B26B", "#F9DDB1", "#7A5C7E", "#3E3A5C", "#C98A6B"],
            ["#6FA8DC", "#D6E8F5", "#5E8C6A", "#2F5D50", "#4F87A8"],
            ["#2B3A67", "#8E7CA6", "#33415C", "#1B2438", "#4A5D85"],
            ["#9CC9C4", "#EAF3E6", "#7C9A6D", "#40634A", "#79A9A8"],
            ["#D98880", "#F7D9C4", "#6B5B73", "#40384F", "#A8737A"],
            ["#AEBFCB", "#E9EEF1", "#8A99A3", "#56656F", "#9CB0BC"],
        ];
        var light = lights[seed % lights.Length].Select(Color.Parse).ToArray();
        var random = new Random(seed);
        const int Width = 160, Height = 120;
        using var bitmap = new RenderTargetBitmap(new PixelSize(Width, Height), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var sky = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(light[0], 0), new GradientStop(light[1], 0.7) },
            };
            context.FillRectangle(sky, new Rect(0, 0, Width, Height));
            context.DrawEllipse(new SolidColorBrush(Colors.White, 0.8), null, new Point(random.Next(30, 130), random.Next(20, 45)), 8, 8);
            for (var ridge = 0; ridge < 2; ridge++)
            {
                var line = new StreamGeometry();
                using (var g = line.Open())
                {
                    var level = 52 + (ridge * 20);
                    g.BeginFigure(new Point(0, Height), true);
                    g.LineTo(new Point(0, level + random.Next(-8, 12)));
                    for (var x = 20; x <= Width; x += random.Next(16, 34))
                    {
                        g.LineTo(new Point(x, level + random.Next(-20 + (ridge * 8), 14)));
                    }

                    g.LineTo(new Point(Width, level));
                    g.LineTo(new Point(Width, Height));
                    g.EndFigure(true);
                }

                context.DrawGeometry(new SolidColorBrush(light[2 + ridge]), null, line);
            }

            context.FillRectangle(new SolidColorBrush(light[4]), new Rect(0, 94, Width, Height - 94));
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }
}
