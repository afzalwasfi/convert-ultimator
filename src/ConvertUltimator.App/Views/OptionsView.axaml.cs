using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ConvertUltimator.App.ViewModels;

namespace ConvertUltimator.App.Views;

public partial class OptionsView : UserControl
{
    public OptionsView() => InitializeComponent();

    private async void OnChooseFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OptionsViewModel options && TopLevel.GetTopLevel(this) is { StorageProvider: { } storage })
        {
            var start = options.OutputFolder is { } last ? await storage.TryGetFolderFromPathAsync(last) : null;
            var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Save the results in", SuggestedStartLocation = start });
            if (chosen is [{ } folder, ..] && folder.TryGetLocalPath() is { } path)
            {
                options.OutputFolder = path;
            }
        }
    }
}
