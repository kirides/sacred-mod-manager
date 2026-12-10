using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SacredModManager.Core.Mods;
using SacredModManager.Features.ModList;

namespace SacredModManager.Features.Shell;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
        AddHandler(KeyDownEvent, OnMoveKey, RoutingStrategies.Tunnel); // before the list uses Up and Down for its selection
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        Activated += (_, _) => (DataContext as MainWindowViewModel)?.OnWindowActivated();
        Closed += (_, _) => (DataContext as MainWindowViewModel)?.Dispose();
        Closing += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.Settings.WindowWidth = Width;
                vm.Settings.WindowHeight = Height;
                vm.Shutdown();
            }
        };
    }

    /// <summary>Opens the launcher menu under the whole Start button, its left edge on the launch button's.</summary>
    internal void ShowLauncherMenu()
    {
        if (LaunchGroup.GetValue(FlyoutBase.AttachedFlyoutProperty) is Flyout { Content: Control menu })
        {
            menu.MinWidth = LaunchGroup.Bounds.Width - 9; // the menu is at least as wide as the button group and grows to the right for long names
        }

        FlyoutBase.ShowAttachedFlyout(LaunchGroup);
    }

    private void OnLauncherMenuClick(object? sender, RoutedEventArgs e) => ShowLauncherMenu();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainWindowViewModel vm)
        {
            vm.GameStarted += () => WindowState = WindowState.Minimized;
            vm.PickFolder = PickFolderAsync;
            vm.PickArchive = PickArchiveAsync;
            vm.PickSaveFile = PickSaveFileAsync;
            vm.SetClipboard = async text =>
            {
                if (Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(text);
                }
            };
        }
    }

    /// <summary>Alt+Up and Alt+Down move the selected mod in the load order (tunnelled: the list would take the keys for its selection).</summary>
    private void OnMoveKey(object? sender, KeyEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm
            && e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Up or Key.Down && vm.ShowInstalled && !vm.Dialog.IsOpen
            && vm.Installed.SortByLoadOrder && vm.Installed.Selected is { ShowOrder: true } picked)
        {
            ICommand move = e.Key == Key.Up ? picked.MoveUpCommand : picked.MoveDownCommand;
            if (move.CanExecute(null))
            {
                move.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (vm.Gallery.IsOpen && !vm.Dialog.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    vm.Gallery.Close();
                    break;
                case Key.Left or Key.Up or Key.PageUp:
                    vm.Gallery.Previous();
                    break;
                case Key.Right or Key.Down or Key.PageDown or Key.Space:
                    vm.Gallery.Next();
                    break;
                case Key.Home:
                    vm.Gallery.First();
                    break;
                case Key.End:
                    vm.Gallery.Last();
                    break;
                default:
                    return;
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && vm.Dialog.IsOpen)
        {
            vm.Dialog.Answer(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && vm.BugReport.IsOpen)
        {
            vm.BugReport.CloseCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control && !vm.Dialog.IsOpen)
        {
            ModsPageView? page = vm.ShowBrowse ? this.FindControl<ModsPageView>("BrowsePage") : vm.ShowInstalled ? this.FindControl<ModsPageView>("InstalledPage") : null;
            if (page is not null)
            {
                page.FocusSearch();
                e.Handled = true;
            }
        }
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        IEnumerable<IStorageItem> files = e.DataTransfer.TryGetFiles() ?? [];
        foreach (IStorageItem item in files)
        {
            string? path = item.TryGetLocalPath();
            if (path is not null && ArchiveFormats.IsArchiveFile(path))
            {
                await vm.InstallArchiveAsync(path);
            }
        }
    }

    private async Task<string?> PickFolderAsync(string title, string? start)
    {
        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start))
        {
            startFolder = await StorageProvider.TryGetFolderFromPathAsync(start);
        }

        IReadOnlyList<IStorageFolder> picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = startFolder,
        });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    private async Task<string?> PickSaveFileAsync(string title, string suggestedName)
    {
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("Zip archive") { Patterns = ["*.zip"] }],
        });
        return file?.TryGetLocalPath();
    }

    private async Task<string?> PickArchiveAsync()
    {
        IReadOnlyList<IStorageFile> picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a mod archive (" + ArchiveFormats.Describe() + ")",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Mod archives") { Patterns = ArchiveFormats.FilePatterns },
                new FilePickerFileType("All files") { Patterns = ["*"] },
            ],
        });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }
}
