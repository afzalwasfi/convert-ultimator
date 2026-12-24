using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.ViewModels;

namespace ConvertUltimator.App.Views;

public partial class MainWindow : Window
{
    /// <summary>Below this many (scaled) pixels the options take turns with the files.</summary>
    private const double NarrowBelow = 780;

    private readonly MainViewModel? _vm;
    private bool _lastInputWasKeyboard;

    public MainWindow()
    {
        InitializeComponent();
        TrySetIcon();
    }

    public MainWindow(MainViewModel viewModel)
        : this()
    {
        _vm = viewModel;
        DataContext = viewModel;
        Root.SizeChanged += (_, e) => Adapt(e.NewSize);

        // The open lane fills what the messages above it leave.
        void FitLanes() => LaneList.MinHeight = Math.Max(0, LaneScroller.Bounds.Height - Messages.Bounds.Height);
        LaneScroller.SizeChanged += (_, _) => FitLanes();
        Messages.SizeChanged += (_, _) => FitLanes();

        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropSign.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // Remember how the user last drove the app, so focus moved for them only shows a ring for keyboard use.
        AddHandler(KeyDownEvent, (_, _) => _lastInputWasKeyboard = true, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => _lastInputWasKeyboard = false, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnShortcut);

        // Closing during a run stops it first, so no half-made files are left in the temporary folder.
        Closing += async (_, e) =>
        {
            if (viewModel.IsRunning && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                viewModel.Stop();
                while (viewModel.IsRunning)
                {
                    await Task.Delay(50);
                }

                Close();
            }
        };

        // A program that was set up by hand in the meantime is found when the user comes back.
        Activated += (_, _) =>
        {
            if (viewModel.Offers.Any(o => o.CanOpenSite))
            {
                viewModel.EnginesChanged();
            }
        };

        viewModel.PropertyChanged += (_, e) =>
        {
            var method = _lastInputWasKeyboard ? NavigationMethod.Tab : NavigationMethod.Pointer;
            if (e.PropertyName == nameof(MainViewModel.IsSettingsOpen))
            {
                Dispatcher.UIThread.Post(() => (viewModel.IsSettingsOpen ? CloseSettingsButton : SettingsButton).Focus(method), DispatcherPriority.Input);
            }
            else if (e.PropertyName == nameof(MainViewModel.Phase))
            {
                // The button that was pressed is gone now; its successor takes the focus.
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        if (FocusManager?.GetFocusedElement() is null or Window)
                        {
                            (viewModel.IsRunning ? StopAction : viewModel.IsEmpty ? FirstButton : MainAction).Focus(method);
                        }
                    },
                    DispatcherPriority.Input);
            }
        };
    }

    /// <summary>Everything grows together, text and controls, as the system's text size asks for.</summary>
    public void SetTextSize(int percent) => Scaler.LayoutTransform = percent == 100 ? null : new ScaleTransform(percent / 100.0, percent / 100.0);

    private void Adapt(Size size)
    {
        var narrow = size.Width < NarrowBelow;
        _vm!.IsNarrow = narrow;
        Wordmark.IsVisible = size.Width >= 640;
        Brand.IsVisible = size.Width >= 500;
        AddFolderText.IsVisible = size.Width >= 860;
        BandGrid.ColumnDefinitions[0].Width = Brand.IsVisible ? GridLength.Star : new GridLength(0);
        ResizeTab.Content = size.Width >= 500 ? "Resize images" : "Resize";

        Work.ColumnDefinitions[1].Width = new GridLength(narrow ? 0 : 304);
        Grid.SetColumn(OptionsArea, narrow ? 0 : 1);
        OptionsArea.BorderThickness = new Thickness(narrow ? 0 : 1, 0, 0, 0);

        // With little room the buttons go under the numbers.
        var stacked = size.Width < 640;
        Grid.SetRow(DeckButtons, stacked ? 1 : 0);
        Grid.SetColumn(DeckButtons, stacked ? 0 : 1);
        Grid.SetColumnSpan(DeckButtons, stacked ? 2 : 1);
        DeckButtons.Margin = new Thickness(stacked ? 0 : 16, 0, 0, 0);

        // With little height, as with very large text, the files get what the frame can spare.
        var low = size.Height < 440;
        Band.Padding = new Thickness(16, low ? 5 : 10);
        Deck.Padding = new Thickness(16, low ? 8 : 14);
        DeckStack.Spacing = DeckRow.RowSpacing = low ? 6 : 12;
        Details.MinHeight = low ? 0 : 20;
        LaneScroller.Margin = new Thickness(16, low ? 8 : 16, 0, low ? 8 : 12);
        foreach (var button in DeckButtons.Children.OfType<Button>())
        {
            button.MinHeight = low ? 36 : 44;
        }
    }

    // ---- Adding files ----

    private static bool HasFiles(DragEventArgs e) => e.DataTransfer.Contains(DataFormat.File);

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var welcome = HasFiles(e) && _vm is { IsRunning: false };
        e.DragEffects = welcome ? DragDropEffects.Copy : DragDropEffects.None;
        DropSign.IsVisible = welcome;
        e.Handled = true;
    }

    internal void ShowDropSign() => DropSign.IsVisible = true;

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        DropSign.IsVisible = false;
        await AddAsync(e.DataTransfer.TryGetFiles());
    }

    private async Task AddAsync(IEnumerable<IStorageItem>? items)
    {
        var paths = items?.Select(i => i.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        if (paths.Count > 0 && _vm is not null)
        {
            await _vm.AddAsync(paths);
        }
    }

    private async void OnAddFiles(object? sender, RoutedEventArgs e) =>
        await AddAsync(await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add files", AllowMultiple = true }));

    private async void OnAddFolder(object? sender, RoutedEventArgs e) =>
        await AddAsync(await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add folders", AllowMultiple = true }));

    // ---- Keys ----

    private async void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (_vm is not { } vm)
        {
            return;
        }

        switch (e.KeyModifiers, e.Key)
        {
            case (KeyModifiers.Control, Key.O):
                e.Handled = true;
                OnAddFiles(sender, e);
                break;
            case (KeyModifiers.Control | KeyModifiers.Shift, Key.O):
                e.Handled = true;
                OnAddFolder(sender, e);
                break;
            case (KeyModifiers.Control, Key.V) when e.Source is not TextBox:
                e.Handled = true;
                if (Clipboard is { } clipboard)
                {
                    await AddAsync(await clipboard.TryGetFilesAsync());
                }

                break;
            case (KeyModifiers.Control, Key.Enter) when vm.PrimaryCommand.CanExecute(null):
                e.Handled = true;
                vm.PrimaryCommand.Execute(null);
                break;
            case (KeyModifiers.Control, Key.D1 or Key.D2 or Key.D3) when vm.IsEditable:
                e.Handled = true;
                vm.Options.Job = (Job)(e.Key - Key.D1);
                break;
            case (KeyModifiers.None, Key.Escape) when vm.IsSettingsOpen:
                e.Handled = true;
                vm.IsSettingsOpen = false;
                break;
        }
    }

    /// <summary>Left and Right move between the jobs, as in any group of radio buttons.</summary>
    private void OnJobKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right && Jobs.GetVisualDescendants().OfType<RadioButton>().ToList() is var tabs && tabs.FindIndex(t => t.IsFocused) is >= 0 and var at)
        {
            var next = tabs[Math.Clamp(at + (e.Key == Key.Right ? 1 : -1), 0, tabs.Count - 1)];
            next.IsChecked = true;
            next.Focus(NavigationMethod.Directional);
            e.Handled = true;
        }
    }

    private void OnToggleFailed(object? sender, RoutedEventArgs e) => _vm!.ShowOnlyFailed = !_vm.ShowOnlyFailed;

    private void OnScrimPressed(object? sender, PointerPressedEventArgs e) => _vm!.IsSettingsOpen = false;

    private void TrySetIcon()
    {
        var uri = new Uri("avares://ConvertUltimator/Assets/icon.ico");
        if (AssetLoader.Exists(uri))
        {
            using var stream = AssetLoader.Open(uri);
            Icon = new WindowIcon(stream);
        }
    }
}
