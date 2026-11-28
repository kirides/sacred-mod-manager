using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SacredModManager.Core.App;
using SacredModManager.Features.Shell;

namespace SacredModManager.Features.BugReport;

/// <summary>The "Report a bug" window: the player picks the program and the play mode, says what went wrong, and gets a markdown file (or the text) to post.</summary>
public sealed partial class BugReportViewModel(MainWindowViewModel app) : ObservableObject
{
    private int _building;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    public ObservableCollection<string> Executables { get; } = [];

    /// <summary>The program the player starts Sacred with; nothing is chosen for them.</summary>
    [ObservableProperty]
    public partial string? SelectedExecutable { get; set; }

    public IReadOnlyList<string> Modes { get; } = [.. PlayModes.All.Select(PlayModes.Describe)];

    [ObservableProperty]
    public partial int ModeIndex { get; set; } = -1;

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Preview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool CanCreate => SelectedExecutable is not null && ModeIndex >= 0 && !IsBusy;
    public bool HasPreview => Preview.Length > 0;
    public bool HasMessage => Message.Length > 0;
    public string Hint => SelectedExecutable is null || ModeIndex < 0 ? "Choose the program you start Sacred with and how you play, then you can save the report." : string.Empty;

    partial void OnSelectedExecutableChanged(string? value) => Refresh();

    partial void OnModeIndexChanged(int value) => Refresh();

    partial void OnIsBusyChanged(bool value) => Refresh();

    partial void OnPreviewChanged(string value) => OnPropertyChanged(nameof(HasPreview));

    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(HasMessage));

    partial void OnIsOpenChanged(bool value) => app.NotifyOverlayChanged();

    private void Refresh()
    {
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(Hint));
        SaveCommand.NotifyCanExecuteChanged();
        CopyCommand.NotifyCanExecuteChanged();
        PreviewCommand.NotifyCanExecuteChanged();
    }

    public void Open()
    {
        if (!app.HasGame)
        {
            return;
        }

        string? keep = SelectedExecutable;
        Executables.Clear();
        foreach (string exe in Core.App.BugReport.ListExecutables(app.GameFolder))
        {
            Executables.Add(exe);
        }

        SelectedExecutable = keep is not null && Executables.Contains(keep) ? keep : null;
        Preview = string.Empty;
        Message = Executables.Count == 0 ? "No program (.exe) was found in the game folder." : string.Empty;
        IsOpen = true;
    }

    [RelayCommand]
    private void Close() => IsOpen = false;

    /// <summary>The report as markdown (built off the UI thread: it hashes files).</summary>
    private async Task<string?> BuildAsync()
    {
        if (!CanCreate || SelectedExecutable is null || Interlocked.Exchange(ref _building, 1) == 1)
        {
            return null;
        }

        IsBusy = true;
        try
        {
            var input = new BugReportInput
            {
                GameFolder = app.GameFolder,
                Executable = SelectedExecutable,
                Mode = PlayModes.All[ModeIndex],
                Description = Description,
                ManagerVersion = AppBuild.Stamp == "dev" ? "(development build)" : AppBuild.Stamp,
                Items = app.InstalledSnapshot,
                LoadOrder = app.LoadOrderSnapshot,
            };
            return await Task.Run(() => Core.App.BugReport.Build(input));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "The report could not be made: " + ex.Message;
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _building, 0);
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task PreviewAsync()
    {
        if (await BuildAsync() is { } text)
        {
            Preview = text;
            Message = "This is exactly what the report contains. Read it before you post it.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task SaveAsync()
    {
        if (app.PickSaveFile is null || await BuildAsync() is not { } text)
        {
            return;
        }

        Preview = text;
        string? path = await app.PickSaveFile("Save the bug report", "sacred-bug-report-" + DateTime.Now.ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture) + ".md");
        if (path is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(false));
            Message = "Saved " + path + ". Attach the file on GitHub or Discord, or paste its text.";
            app.SetStatus("Bug report saved.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "The file could not be saved: " + ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CopyAsync()
    {
        if (await BuildAsync() is not { } text)
        {
            return;
        }

        Preview = text;
        await app.CopyTextAsync(text, "Bug report copied. Paste it into GitHub or Discord.");
        Message = "Copied to the clipboard. Discord shortens long messages: attach the saved file there instead.";
    }
}
