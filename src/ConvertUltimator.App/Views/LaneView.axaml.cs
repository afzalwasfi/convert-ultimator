using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ConvertUltimator.App.ViewModels;
using ConvertUltimator.Core.Engine;

namespace ConvertUltimator.App.Views;

public partial class LaneView : UserControl
{
    public LaneView()
    {
        InitializeComponent();

        // Before the search box and the list see the keys.
        PickerBox.AddHandler(KeyDownEvent, OnPickerKeyDown, RoutingStrategies.Tunnel);
    }

    private MainViewModel? Main => TopLevel.GetTopLevel(this)?.DataContext as MainViewModel;

    private LaneViewModel? Lane => DataContext as LaneViewModel;

    private IReadOnlyList<FileRow> Chosen => [.. Files.SelectedItems?.OfType<FileRow>() ?? []];

    // ---- Formats ----

    private void OnPickerOpened(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        PickerSearch.Focus();
        if (Lane?.Picker.Highlighted is { } item)
        {
            PickerList.ScrollIntoView(item);
        }
    });

    private void OnPickerClosed(object? sender, EventArgs e) => PickButton.Focus();

    private void OnPickerKeyDown(object? sender, KeyEventArgs e)
    {
        if (Lane?.Picker is not { } picker)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down or Key.Up:
                picker.Move(e.Key == Key.Down ? 1 : -1);
                if (picker.Highlighted is { } item)
                {
                    PickerList.ScrollIntoView(item);
                }

                break;
            case Key.PageDown or Key.PageUp:
                picker.Move(e.Key == Key.PageDown ? 8 : -8);
                break;
            case Key.Enter:
                picker.Choose(picker.Highlighted);
                break;
            case Key.Escape:
                picker.IsOpen = false;
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OnPickerTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: PickerItem item })
        {
            Lane?.Picker.Choose(item);
        }
    }

    // ---- Files ----

    private void OnFilesKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Delete or Key.Back)
        {
            RemoveChosen();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Chosen is [{ } row, ..])
        {
            Open(row);
            e.Handled = true;
        }
    }

    private void RemoveChosen()
    {
        // Focus stays where it was in the list, not at the top of the window.
        var at = Files.SelectedIndex;
        Main?.Remove(Chosen);
        if (Files.ItemCount > 0)
        {
            Files.SelectedIndex = Math.Clamp(at, 0, Files.ItemCount - 1);
            Dispatcher.UIThread.Post(() => Files.ContainerFromIndex(Files.SelectedIndex)?.Focus(NavigationMethod.Directional));
        }
    }

    private void OnRemoveRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: FileRow row })
        {
            Main?.Remove([row]);
        }
    }

    private void OnFileDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: FileRow row } source && !source.GetSelfAndVisualAncestors().Any(v => v is Button))
        {
            Open(row);
        }
    }

    private void OnMenuOpening(object? sender, CancelEventArgs e)
    {
        e.Cancel = Chosen.Count == 0;
        OpenItem.IsEnabled = ShowItem.IsEnabled = Chosen.Count == 1;
        OpenItem.Header = Chosen is [{ Stage: JobStage.Done }] ? "Open the result" : "Open";
        RemoveItem.IsEnabled = Main?.IsEditable == true;
    }

    private void OnOpenFile(object? sender, RoutedEventArgs e)
    {
        if (Chosen is [{ } row])
        {
            Open(row);
        }
    }

    private void OnShowFile(object? sender, RoutedEventArgs e)
    {
        if (Chosen is [{ } row])
        {
            Main?.ShowFile(row.Output ?? row.File.Path);
        }
    }

    private void OnRemoveFiles(object? sender, RoutedEventArgs e) => RemoveChosen();

    private void Open(FileRow row) => Main?.OpenPath(row.Output ?? row.File.Path);
}
