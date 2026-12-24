using CommunityToolkit.Mvvm.ComponentModel;
using ConvertUltimator.App.Batch;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.ViewModels;

/// <summary>A line in the format list: a heading, or a format. A format of null keeps each file's own.</summary>
public sealed record PickerItem(string Label, string Name, FileFormat? Format = null, bool IsHeading = false, bool IsCurrent = false)
{
    public bool IsOption => !IsHeading;

    public string AccessibleName => IsHeading ? Label : IsCurrent ? $"{Label}, {Name}, chosen" : $"{Label}, {Name}";
}

/// <summary>The searchable format list of one lane.</summary>
public sealed partial class FormatPicker(LaneViewModel lane) : ObservableObject
{
    public BulkList<PickerItem> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial PickerItem? Highlighted { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; }

    partial void OnIsOpenChanged(bool value)
    {
        if (value)
        {
            Query = string.Empty;
            Fill();
        }
    }

    partial void OnQueryChanged(string value) => Fill();

    public void Move(int by)
    {
        var options = Items.Where(i => i.IsOption).ToList();
        if (options.Count > 0)
        {
            var at = Highlighted is null ? -1 : options.IndexOf(Highlighted);
            Highlighted = options[Math.Clamp(at + by, 0, options.Count - 1)];
        }
    }

    public void Choose(PickerItem? item)
    {
        if (item is { IsOption: true })
        {
            IsOpen = false;
            lane.ChooseTarget(item.Format);
        }
    }

    private void Fill()
    {
        var query = Query.Trim().TrimStart('.');
        PickerItem Option(FileFormat f) => new(f.Label, f.Id == "pdf" ? "Opens the same everywhere" : f.Name, f, IsCurrent: f == lane.Target);
        var items = new List<PickerItem>();
        if (query.Length > 0)
        {
            // What starts with the text comes before what merely contains it.
            items.AddRange(lane.Targets
                .Select(f => (Format: f, Rank: f.Aliases.Prepend(f.Id).Any(n => n.StartsWith(query, StringComparison.OrdinalIgnoreCase)) ? 0
                    : f.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ? 1 : 2))
                .Where(x => x.Rank < 2)
                .OrderBy(x => x.Rank)
                .Select(x => Option(x.Format)));
        }
        else
        {
            if (lane.CanKeep)
            {
                items.Add(new PickerItem("Keep", "Each file keeps its format", IsCurrent: lane.Target is null));
            }

            // The lane's own kind first: a photo more often becomes a JPG than a PDF.
            var popular = lane.Targets.Where(f => f.Popular).OrderBy(f => FileKinds.Of(f) == lane.Kind ? 0 : 1).ToList();
            if (popular.Count > 0)
            {
                items.Add(new PickerItem("Popular", string.Empty, IsHeading: true));
                items.AddRange(popular.Select(Option));
            }

            foreach (var group in lane.Targets.Where(f => !f.Popular).GroupBy(f => f.Group).OrderBy(g => FileKinds.Of(g.First()) == lane.Kind ? 0 : 1))
            {
                items.Add(new PickerItem(popular.Count > 0 ? $"More {FileKinds.Title(group.Key).ToLowerInvariant()}" : FileKinds.Title(group.Key), string.Empty, IsHeading: true));
                items.AddRange(group.Select(Option));
            }
        }

        Items.ReplaceAll(items);
        IsEmpty = items.Count == 0;
        Highlighted = query.Length == 0 ? items.FirstOrDefault(i => i.IsCurrent) : items.FirstOrDefault(i => i.IsOption);
    }
}
