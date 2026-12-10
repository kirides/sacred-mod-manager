using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SacredModManager.Core.App;
using SacredModManager.Core.Index;
using SacredModManager.Core.Mods;
using SacredModManager.Features.BugReport;
using SacredModManager.Features.Dialogs;
using SacredModManager.Features.Gallery;
using SacredModManager.Features.ModList;
using SacredModManager.Features.Settings;
using SacredModManager.Features.Sources;

namespace SacredModManager.Features.Shell;

/// <summary>The window: navigation, the game folder, loading, and every action on mods.</summary>
public sealed partial class MainWindowViewModel : ObservableObject, IModActions, IDisposable
{
    private readonly AppPaths _paths;
    private readonly string? _settingsPath;
    private readonly ModManagerService _service;
    private readonly Fetcher _fetcher = new();
    private readonly Dictionary<string, ModItemViewModel> _items = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>How often a running manager asks GitHub again for a newer version (the unauthenticated API allows 60 requests an hour).</summary>
    public static readonly TimeSpan AppUpdateRecheckInterval = TimeSpan.FromMinutes(30);

    private readonly DispatcherTimer _updatePoll = new() { Interval = AppUpdateRecheckInterval };
    private int _updateChecking;
    private readonly SemaphoreSlim _thumbnailGate = new(3);
    private List<InstalledMod> _installed = [];
    private IndexCatalog? _catalog;
    private ModStore? _store;
    private Func<Task>? _undo;
    private List<string> _loadOrder = [];
    private bool _busy;
    private CancellationTokenSource _catalogCts = new();

    public MainWindowViewModel(AppSettings settings, AppPaths paths, string? settingsPath)
    {
        Settings = settings;
        RefreshLaunchers();
        _paths = paths;
        _settingsPath = settingsPath;
        _service = new ModManagerService(paths, _fetcher);
        Installed = new ModsPageViewModel(this, ModsPageKind.Installed);
        Browse = new ModsPageViewModel(this, ModsPageKind.Browse);
        Sources = new SourcesPageViewModel(this);
        SettingsPage = new SettingsPageViewModel(this);
        BugReport = new BugReportViewModel(this);
        Dialog.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DialogViewModel.IsOpen)) { NotifyOverlayChanged(); } };
        _poll.Tick += (_, _) => PollGame();
        _updatePoll.Tick += (_, _) => _ = CheckForAppUpdateAsync();
    }

    public AppSettings Settings { get; }
    public ModManagerService Service => _service;
    public AppPaths Paths => _paths;
    public ModsPageViewModel Installed { get; }
    public ModsPageViewModel Browse { get; }
    public SourcesPageViewModel Sources { get; }
    public SettingsPageViewModel SettingsPage { get; }
    public DialogViewModel Dialog { get; } = new();
    public BugReportViewModel BugReport { get; }

    /// <summary>The page behind a dialog or the bug report window cannot be used while one is open.</summary>
    public bool MainEnabled => !Dialog.IsOpen && !BugReport.IsOpen;

    public void NotifyOverlayChanged() => OnPropertyChanged(nameof(MainEnabled));

    /// <summary>What the bug report is made from: the mods as last scanned and the order Gear loads them in.</summary>
    public IReadOnlyList<InstalledMod> InstalledSnapshot => _installed;

    public IReadOnlyList<string> LoadOrderSnapshot => _loadOrder;

    [RelayCommand]
    private void OpenBugReport() => BugReport.Open();
    public GalleryViewModel Gallery { get; } = new();
    public ObservableCollection<ModItemViewModel> AllItems { get; } = [];
    public IndexCatalog? Catalog => _catalog;
    public ModStore? Store => _store;

    /// <summary>Set by the window: a folder picker (title, start folder) and an archive picker.</summary>
    public Func<string, string?, Task<string?>>? PickFolder { get; set; }

    public Func<Task<string?>>? PickArchive { get; set; }

    /// <summary>Set by the window: a save dialog (title, suggested file name); null when cancelled.</summary>
    public Func<string, string, Task<string?>>? PickSaveFile { get; set; }

    /// <summary>The window title.</summary>
    public string WindowTitle => HasGame ? "Gear Mod Manager  -  " + GameFolderName : "Gear Mod Manager";

    // ---- navigation ---------------------------------------------------------------------------------------------

    [ObservableProperty]
    public partial int SectionIndex { get; set; }

    public bool ShowInstalled => SectionIndex == 0;
    public bool ShowBrowse => SectionIndex == 1;
    public bool ShowSources => SectionIndex == 2;
    public bool ShowSettings => SectionIndex == 3;

    partial void OnSectionIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowInstalled));
        OnPropertyChanged(nameof(ShowBrowse));
        OnPropertyChanged(nameof(ShowSources));
        OnPropertyChanged(nameof(ShowSettings));
    }

    [RelayCommand]
    private void Go(string index) => SectionIndex = int.Parse(index, System.Globalization.CultureInfo.InvariantCulture);

    // ---- game ---------------------------------------------------------------------------------------------------

    [ObservableProperty]
    public partial string GameFolder { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasGame { get; set; }

    [ObservableProperty]
    public partial bool GameRunning { get; set; }

    public string GameFolderName => string.IsNullOrEmpty(GameFolder) ? string.Empty : Path.GetFileName(GameFolder.TrimEnd('\\', '/'));
    public bool NoGame => !HasGame;
    public bool CanLaunch => HasGame && !GameRunning;
    public string GameStateText => !HasGame ? "No game folder" : GameRunning ? "Sacred is running" : "Sacred is not running";

    partial void OnHasGameChanged(bool value)
    {
        OnPropertyChanged(nameof(NoGame));
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(GameStateText));
        OnPropertyChanged(nameof(WindowTitle));
    }

    partial void OnGameRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(GameStateText));
    }

    partial void OnGameFolderChanged(string value)
    {
        OnPropertyChanged(nameof(GameFolderName));
        OnPropertyChanged(nameof(WindowTitle));
        RefreshLaunchers();
    }

    /// <summary>Uses the folder (when it has Sacred.exe), saves it and reloads. Returns an error text or null.</summary>
    public async Task<string?> SetGameFolderAsync(string? folder)
    {
        if (!GameLocator.IsGameFolder(folder))
        {
            return "There is no Sacred.exe in that folder.";
        }

        Settings.GameFolder = PathRules.Normalize(folder!);
        SaveSettings();
        ApplyGame();
        await ReloadInstalledAsync();
        return null;
    }

    private void ApplyGame()
    {
        string? folder = GameLocator.Find(Settings.GameFolder);
        if (folder is null)
        {
            _store = null;
            GameFolder = string.Empty;
            HasGame = false;
        }
        else
        {
            _store = new ModStore(folder, _paths.Backups, ToolsRoot);
            GameFolder = folder;
            HasGame = true;
        }

        SettingsPage.Reload();
    }

    private void PollGame()
    {
        bool running = HasGame && GameFolder is { Length: > 0 } game && GameLocator.IsGameRunning(game);
        if (running != GameRunning)
        {
            GameRunning = running;
            if (!running)
            {
                _ = ReloadInstalledAsync(); // the game may have changed gear_mods.json
            }
        }
    }

    /// <summary>The name of the plain start (no arguments), which is always the first way to start the game.</summary>
    public const string PlainStartText = "Start Sacred";

    /// <summary>One way to start the game: the plain start (<see cref="IsPlain"/>) or a launcher of the settings.</summary>
    public sealed record LauncherChoice(string Name, string Arguments, bool IsPlain, string Exe = "Sacred.exe")
    {
        public string StartText => IsPlain ? PlainStartText : "Start " + Name;

        /// <summary>The label of the main button: short, because the navigation is narrow.</summary>
        /// <summary>The text of a drop-down entry: the plain start is called "Sacred".</summary>
        public string MenuText => IsPlain ? "Sacred" : Name;

        public string ButtonText => IsPlain ? PlainStartText : Name;
    }

    /// <summary>The launcher the main part of the Start button starts: the last one that was started.</summary>
    [ObservableProperty]
    public partial LauncherChoice CurrentLauncher { get; set; } = new(string.Empty, string.Empty, true);

    /// <summary>The other launchers, listed in the drop-down of the Start button.</summary>
    public ObservableCollection<LauncherChoice> OtherLaunchers { get; } = [];

    /// <summary>Rounded on the left only while the drop-down arrow sits beside the button.</summary>
    public Avalonia.CornerRadius MainButtonCorners => HasOtherLaunchers ? new(6, 0, 0, 6) : new(6);

    public bool HasOtherLaunchers => OtherLaunchers.Count > 0;

    /// <summary>Rebuilds the launcher choices from the settings (the plain start first, then the player's launchers).</summary>
    public void RefreshLaunchers()
    {
        var all = new List<LauncherChoice> { new(string.Empty, string.Empty, true) };
        all.AddRange(GameLocator.FindBuiltInLaunchers(GameFolder).Select(l => new LauncherChoice(l.Name, string.Empty, false, l.Exe)));
        all.AddRange(Settings.Launchers.Where(l => !GameLocator.BuiltInLaunchers.Any(b => string.Equals(b.Name, l.Name.Trim(), StringComparison.OrdinalIgnoreCase))).Where(l => !string.IsNullOrWhiteSpace(l.Name)).Select(l => new LauncherChoice(l.Name.Trim(), l.Arguments.Trim(), false)));
        LauncherChoice current = all.FirstOrDefault(l => !l.IsPlain && string.Equals(l.Name, Settings.LastLauncher, StringComparison.OrdinalIgnoreCase)) ?? all[0];
        CurrentLauncher = current;
        OtherLaunchers.Clear();
        foreach (LauncherChoice l in all.Where(l => l != current))
        {
            OtherLaunchers.Add(l);
        }

        OnPropertyChanged(nameof(HasOtherLaunchers));
        OnPropertyChanged(nameof(MainButtonCorners));
    }

    /// <summary>Raised after the game was started; the window minimizes itself so it does not cover the game's own windows.</summary>
    public event Action? GameStarted;

    [RelayCommand]
    private void LaunchGame() => StartLauncher(CurrentLauncher);

    [RelayCommand]
    private void StartLauncher(LauncherChoice? launcher)
    {
        if (!HasGame || launcher is null)
        {
            return;
        }

        if (GameLocator.Launch(GameFolder, out string? error, launcher.Arguments, launcher.Exe))
        {
            SetStatus(launcher.IsPlain ? "Started Sacred." : "Started Sacred (" + launcher.Name + ").");
            Settings.LastLauncher = launcher.IsPlain ? string.Empty : launcher.Name;
            SaveSettings();
            RefreshLaunchers();
            PollGame();
            GameStarted?.Invoke();
        }
        else
        {
            SetStatus("Sacred could not be started: " + error, error: true);
        }
    }

    // ---- a new version of the manager ---------------------------------------------------------------------------

    [ObservableProperty]
    public partial bool AppUpdateAvailable { get; set; }

    [ObservableProperty]
    public partial string AppUpdateText { get; set; } = string.Empty;

    private UpdateInfo? _appUpdate;

    /// <summary>Asks GitHub for a newer version of the manager (nightly builds follow the nightlies, release builds the releases); only tells, never downloads.</summary>
    public async Task CheckForAppUpdateAsync()
    {
        if (!Settings.CheckForUpdates || _settingsPath is null || AppBuild.Info.Kind == BuildKind.Development)
        {
            ClearAppUpdate(); // switched off in the meantime: a banner from an earlier check must not stay
            return;
        }

        if (Interlocked.Exchange(ref _updateChecking, 1) == 1)
        {
            return; // a check is under way
        }

        try
        {
            UpdateInfo? update = await new UpdateChecker(_fetcher).CheckAsync(AppBuild.Info, UpdateChecker.Repository, CancellationToken.None);
            if (update is null || string.Equals(update.Tag, Settings.DismissedUpdate, StringComparison.Ordinal))
            {
                ClearAppUpdate();
                return;
            }

            _appUpdate = update;
            AppUpdateText = "A new version of Gear Mod Manager is available: " + update.Title;
            AppUpdateAvailable = true;
        }
        catch (FetchException)
        {
            // no internet, or GitHub says no: the banner is a convenience; an earlier answer stays until a check succeeds
        }
        finally
        {
            Volatile.Write(ref _updateChecking, 0);
        }
    }

    // ---- the manager's own changelog ----------------------------------------------------------------------------

    private async Task<IReadOnlyList<AppChangelogEntry>?> FetchAppChangelogAsync()
    {
        try
        {
            byte[] bytes = await _fetcher.GetBytesAsync(new Uri(AppChangelog.Url(UpdateChecker.Repository)), 1024 * 1024, CancellationToken.None);
            IReadOnlyList<AppChangelogEntry> entries = AppChangelog.Parse(System.Text.Encoding.UTF8.GetString(bytes));
            return entries.Count > 0 ? entries : null;
        }
        catch (FetchException)
        {
            return null; // offline, or the file is not there: the changelog is a convenience
        }
    }

    /// <summary>After the manager was updated to a newer build, shows what is new since the build that was run before (once; a first run only records the build).</summary>
    public async Task ShowWhatsNewAfterUpdateAsync()
    {
        BuildInfo build = AppBuild.Info;
        if (build.Kind != BuildKind.Nightly || build.Sha is null || build.Sha.Length < 7 || _settingsPath is null)
        {
            return;
        }

        string current = build.Sha[..7].ToLowerInvariant();
        string seen = Settings.LastSeenBuild;
        if (string.Equals(seen, current, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (seen.Length == 0)
        {
            Settings.LastSeenBuild = current; // a first run: nothing to compare with
            SaveSettings();
            return;
        }

        IReadOnlyList<AppChangelogEntry>? entries = await FetchAppChangelogAsync();
        IReadOnlyList<AppChangelogEntry>? news = entries is null ? null : AppChangelog.Since(entries, current, seen);
        if (news is null)
        {
            return; // offline or not in the changelog (yet): ask again at the next start
        }

        Settings.LastSeenBuild = current;
        SaveSettings();
        if (news.Count > 0)
        {
            await Dialog.ShowAsync("What's new in Gear Mod Manager", string.Empty, "OK", markdown: string.Join("\n\n", news.Select(e => e.Markdown)), wide: true);
        }
    }

    /// <summary>The full changelog of the manager in a dialog (Settings > About).</summary>
    public async Task ShowAppChangelogAsync()
    {
        IReadOnlyList<AppChangelogEntry>? entries = await FetchAppChangelogAsync();
        if (entries is null)
        {
            await Dialog.ShowAsync("Changelog", "The changelog could not be loaded. Check your internet connection and try again.", "OK");
            return;
        }

        await Dialog.ShowAsync("Gear Mod Manager – changelog", string.Empty, "Close", markdown: string.Join("\n\n", entries.Select(e => e.Markdown)), wide: true);
    }

    public void ClearAppUpdate()
    {
        _appUpdate = null;
        AppUpdateAvailable = false;
    }

    [RelayCommand]
    private void OpenAppUpdate()
    {
        if (_appUpdate is not null)
        {
            OpenPath(_appUpdate.Url.AbsoluteUri);
        }
    }

    [RelayCommand]
    private void DismissAppUpdate()
    {
        if (_appUpdate is not null)
        {
            Settings.DismissedUpdate = _appUpdate.Tag;
            SaveSettings();
        }

        ClearAppUpdate();
    }

    // ---- status -------------------------------------------------------------------------------------------------

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Ready";

    [ObservableProperty]
    public partial bool StatusIsError { get; set; }

    [ObservableProperty]
    public partial bool IsWorking { get; set; }

    [ObservableProperty]
    public partial double ProgressValue { get; set; }

    [ObservableProperty]
    public partial bool ProgressIndeterminate { get; set; } = true;

    [ObservableProperty]
    public partial string UndoText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoadingCatalog { get; set; }

    [ObservableProperty]
    public partial string CatalogProblemText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int InstalledCount { get; set; }

    [ObservableProperty]
    public partial int UpdateCount { get; set; }

    [ObservableProperty]
    public partial int AvailableCount { get; set; }

    public bool CanUndo => UndoText.Length > 0;
    public bool HasCatalogProblem => CatalogProblemText.Length > 0;
    public bool HasUpdates => UpdateCount > 0;
    public string UpdateAllText => UpdateCount == 1 ? "1 update" : UpdateCount + " updates";
    public string InstalledBadge => InstalledCount > 0 ? InstalledCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
    public string BrowseBadge => UpdateCount > 0 ? UpdateCount.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
    public bool HasBrowseBadge => UpdateCount > 0;

    partial void OnUndoTextChanged(string value) => OnPropertyChanged(nameof(CanUndo));

    partial void OnCatalogProblemTextChanged(string value) => OnPropertyChanged(nameof(HasCatalogProblem));

    partial void OnInstalledCountChanged(int value) => OnPropertyChanged(nameof(InstalledBadge));

    partial void OnUpdateCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasUpdates));
        OnPropertyChanged(nameof(UpdateAllText));
        OnPropertyChanged(nameof(BrowseBadge));
        OnPropertyChanged(nameof(HasBrowseBadge));
    }

    public void SetStatus(string text, bool error = false)
    {
        StatusText = text;
        StatusIsError = error;
    }

    private void SetUndo(string text, Func<Task>? undo)
    {
        _undo = undo;
        UndoText = undo is null ? string.Empty : text;
    }

    [RelayCommand]
    private async Task Undo()
    {
        Func<Task>? undo = _undo;
        SetUndo(string.Empty, null);
        if (undo is not null)
        {
            await undo();
        }
    }

    private IProgress<(long Done, long Total)> Progress() => new Progress<(long Done, long Total)>(p =>
    {
        if (p.Total > 0)
        {
            ProgressIndeterminate = false;
            ProgressValue = 100.0 * p.Done / p.Total;
        }
        else
        {
            ProgressIndeterminate = true;
        }
    });

    /// <summary>Runs one action at a time; a second request while one runs is ignored with a note.</summary>
    private async Task<bool> RunExclusiveAsync(Func<Task> action)
    {
        if (_busy)
        {
            SetStatus("Please wait until the current action is done.");
            return false;
        }

        _busy = true;
        IsWorking = true;
        ProgressIndeterminate = true;
        try
        {
            await action();
            return true;
        }
        finally
        {
            IsWorking = false;
            _busy = false;
        }
    }

    // ---- start and reload ---------------------------------------------------------------------------------------

    public async Task StartAsync()
    {
        ApplyTheme();
        ApplyGame();
        PollGame();
        _poll.Start();
        _updatePoll.Start();
        EnsureLinkRegistration();
        SettingsPage.Reload();
        _ = CheckForAppUpdateAsync();
        _ = ShowWhatsNewAfterUpdateAsync();
        await ReloadInstalledAsync();
        await ReloadCatalogAsync();
    }

    [RelayCommand]
    private async Task Refresh()
    {
        _ = CheckForAppUpdateAsync();
        await ReloadInstalledAsync();
        await ReloadCatalogAsync();
    }

    public async Task ReloadInstalledAsync()
    {
        if (_store is null)
        {
            _installed = [];
        }
        else
        {
            try
            {
                _installed = await _store.ScanAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SetStatus("The mods folder cannot be read: " + ex.Message, error: true);
                _installed = [];
            }
        }

        Rebuild();
    }

    public async Task ReloadCatalogAsync()
    {
        await _catalogCts.CancelAsync();
        _catalogCts = new CancellationTokenSource();
        CancellationToken ct = _catalogCts.Token;
        IsLoadingCatalog = true;
        Browse.Refresh();
        try
        {
            _catalog = await _service.LoadCatalogAsync(Settings.Sources, ct);
            CatalogProblemText = _catalog.Warnings.Count == 0 ? string.Empty
                : _catalog.Warnings.Count == 1 ? "A mod source reported a problem: " + _catalog.Warnings[0]
                : _catalog.Warnings.Count + " notes from the mod sources (see Sources).";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            IsLoadingCatalog = false;
        }

        Rebuild();
        Sources.Reload();
        _ = LoadThumbnailsAsync(ct);
        _ = LoadChangelogsAsync(ct);
        SetStatus(_catalog.Mods.Count == 0 ? "No mods found in the sources." : $"{_catalog.Mods.Count} mods available from {_catalog.Indexes.Count(i => i.Error is null)} source(s).");
    }

    /// <summary>Merges what is installed with what the sources offer into one item per mod id.</summary>
    private void Rebuild()
    {
        Dictionary<string, InstalledMod> installed = [];
        foreach (InstalledMod m in _installed)
        {
            installed.TryAdd(m.Id, m);
        }

        Dictionary<string, CatalogMod> catalog = _catalog?.Mods.ToDictionary(m => m.Id, StringComparer.Ordinal) ?? [];
        var ids = new HashSet<string>(installed.Keys, StringComparer.Ordinal);
        ids.UnionWith(catalog.Keys);
        var installedIds = installed.Where(p => p.Value.Manifest is not null || p.Value.Kind != ItemKind.Mod).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

        Dictionary<string, string> installedVersions = InstalledVersions();
        var availableNames = catalog.ToDictionary(p => p.Key, p => p.Value.DisplayName, StringComparer.Ordinal);
        foreach (string stale in _items.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            _items.Remove(stale);
            AllItems.Remove(AllItems.First(i => i.Id == stale));
        }

        foreach (string id in ids)
        {
            if (!_items.TryGetValue(id, out ModItemViewModel? item))
            {
                item = new ModItemViewModel(id, this);
                _items[id] = item;
                AllItems.Add(item);
            }

            item.Update(installed.GetValueOrDefault(id), catalog.GetValueOrDefault(id), installedIds, availableNames, installedVersions, catalog);
            item.BackupCount = _store?.Backups(id).Count ?? 0;
        }

        UpdateLoadOrder();
        UpdateConflicts();
        InstalledCount = AllItems.Count(i => i.IsInstalled);
        UpdateCount = AllItems.Count(i => i.UpdateAvailable);
        AvailableCount = AllItems.Count(i => i.IsAvailable);
        Installed.Refresh();
        Browse.Refresh();
    }

    // ---- load order ---------------------------------------------------------------------------------------------

    /// <summary>The mods Sacred Gear can load, as the load order sees them.</summary>
    private List<LoadOrderEntry> OrderEntries()
        => _installed.Where(m => m.Kind == ItemKind.Mod && m.Manifest is not null)
            .Select(m => new LoadOrderEntry(m.Manifest!.Id, m.Manifest.Priority, m.Manifest.Requires))
            .ToList();

    private List<string> SavedOrder()
    {
        try
        {
            return _store?.State.ReadOrder() ?? [];
        }
        catch (GearStateException)
        {
            return [];
        }
    }

    private void UpdateLoadOrder()
    {
        List<LoadOrderEntry> entries = OrderEntries();
        HashSet<string> known = entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        _loadOrder = LoadOrder.Compute(entries, SavedOrder());
        foreach (ModItemViewModel item in AllItems)
        {
            int at = _loadOrder.IndexOf(item.Id);
            item.LoadPosition = item.IsInstalled && at >= 0 ? at + 1 : 0;
            item.WontLoad = item.IsInstalled && item.IsMod && item.LoadPosition == 0 && known.Contains(item.Id);
            if (item.WontLoad)
            {
                item.NotifyWontLoadText();
            }
        }
    }

    /// <summary>The ids of the mods that conflict with <paramref name="item"/> (its own <c>incompatible</c> list, and the mods that list it), whether installed or not.</summary>
    private List<string> IncompatibleWith(ModItemViewModel item)
    {
        List<string> found = Incompatibility.With(item.Id, item.IncompatibleIds, AllItems.Select(i => (i.Id, (IEnumerable<string>)i.IncompatibleIds)));
        foreach (string id in item.IncompatibleIds.Where(id => !found.Contains(id)))
        {
            found.Add(id); // listed by this mod, even if no source offers it
        }

        return found;
    }

    /// <summary>The installed mods that are on and conflict with <paramref name="item"/>.</summary>
    private List<ModItemViewModel> ActiveConflicts(ModItemViewModel item)
        => IncompatibleWith(item).Select(id => _items.GetValueOrDefault(id)).OfType<ModItemViewModel>().Where(o => o.IsInstalled && o.IsMod && o.IsEnabled && !o.HasError).ToList();

    private void UpdateConflicts()
    {
        foreach (ModItemViewModel item in AllItems)
        {
            item.Incompatibles.Clear();
            foreach (string id in IncompatibleWith(item))
            {
                ModItemViewModel? other = _items.GetValueOrDefault(id);
                bool on = other is { IsInstalled: true, IsMod: true, IsEnabled: true, HasError: false };
                string state = other is not { IsInstalled: true } ? "not installed" : on ? "installed and on" : "installed, off";
                item.Incompatibles.Add(new RequirementViewModel(id, other?.Name ?? id, state, !on));
            }

            List<ModItemViewModel> active = item.IsInstalled && item.IsMod && item.IsEnabled && !item.HasError ? ActiveConflicts(item) : [];
            item.HasConflict = active.Count > 0;
            item.ConflictText = active.Count > 0 ? "Incompatible with " + string.Join(", ", active.Select(o => o.Name)) + ", which " + (active.Count == 1 ? "is" : "are") + " on" : string.Empty;
            item.NotifyIncompatibles();
        }
    }

    public Task MoveAsync(ModItemViewModel item, int delta)
        => item.LoadPosition == 0 ? Task.CompletedTask : MoveToAsync(item, item.LoadPosition - 1 + delta);

    /// <summary>Moves a mod to a place (0 based) in the load order: arrows, Alt+Up/Down and drag and drop all end here.</summary>
    public async Task MoveToAsync(ModItemViewModel item, int index)
    {
        if (_store is null || item.LoadPosition == 0 || !await EnsureGameClosedAsync())
        {
            return;
        }

        List<string> before = _loadOrder.ToList();
        List<string>? moved = LoadOrder.MoveTo(before, item.Id, index);
        if (moved is null || moved.SequenceEqual(before))
        {
            return;
        }

        List<string> after = LoadOrder.Compute(OrderEntries(), moved);
        if (after.SequenceEqual(before))
        {
            SetStatus(item.Name + " cannot go there: a mod always loads after the mods it needs.", error: true);
            return;
        }

        List<string> previous = SavedOrder();
        try
        {
            _store.State.SetOrder(after);
        }
        catch (Exception ex) when (ex is GearStateException or IOException or UnauthorizedAccessException)
        {
            await Dialog.ShowAsync("The load order could not be saved", ex.Message, "OK");
            return;
        }

        await ReloadInstalledAsync();
        SetStatus(item.Name + " now loads " + OrdinalText(after.IndexOf(item.Id) + 1, after.Count) + ".");
        SetUndo("Undo", async () =>
        {
            if (await EnsureGameClosedAsync())
            {
                _store.State.SetOrder(previous);
                await ReloadInstalledAsync();
                SetStatus("The load order is back as it was.");
            }
        });
    }

    private static string OrdinalText(int place, int count) => place == 1 ? "first" : place == count ? "last" : "at place " + place + " of " + count;

    /// <summary>What changed after <paramref name="installedVersion"/>, from the changelog that LoadChangelogsAsync has loaded (empty when there is none).</summary>
    private string ChangesText(string id, string? installedVersion)
    {
        if (!_items.TryGetValue(id, out ModItemViewModel? item) || item.ChangelogEntries.Count == 0)
        {
            return string.Empty;
        }

        return Changelog.ToMarkdown(Changelog.Between(item.ChangelogEntries, installedVersion, item.AvailableVersion), withDate: false);
    }

    private async Task LoadChangelogsAsync(CancellationToken ct)
    {
        var tasks = new List<Task>();
        foreach (ModItemViewModel item in AllItems.Where(i => i.Catalog is { Changelog: not null } && i.ChangelogEntries.Count == 0).ToList())
        {
            CatalogMod mod = item.Catalog!;
            tasks.Add(Task.Run(async () =>
            {
                await _thumbnailGate.WaitAsync(ct);
                try
                {
                    IReadOnlyList<ChangelogEntry> entries = await _service.GetChangelogAsync(mod, allowDownload: true, ct);
                    if (entries.Count > 0)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => item.SetChangelog(entries));
                    }
                }
                catch (OperationCanceledException)
                {
                    // the list was reloaded meanwhile
                }
                finally
                {
                    _thumbnailGate.Release();
                }
            }, ct));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer load
        }
    }

    private async Task LoadThumbnailsAsync(CancellationToken ct)
    {
        var tasks = new List<Task>();
        foreach (ModItemViewModel item in AllItems.Where(i => i.Catalog is { } c && (c.ThumbnailUrl is not null || c.ThumbnailPath is not null) && i.Thumbnail is null).ToList())
        {
            CatalogMod mod = item.Catalog!;
            tasks.Add(Task.Run(async () =>
            {
                await _thumbnailGate.WaitAsync(ct);
                try
                {
                    byte[]? bytes = await _service.GetThumbnailAsync(mod, allowDownload: true, ct);
                    if (bytes is not null && DecodeBitmap(bytes, 400) is { } bitmap)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() => item.Thumbnail = bitmap);
                    }
                }
                catch (OperationCanceledException)
                {
                    // the list was reloaded meanwhile
                }
                finally
                {
                    _thumbnailGate.Release();
                }
            }, ct));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer load
        }
    }

    /// <summary>Decodes a picture; <paramref name="width"/> above 0 decodes it at that width (thumbnails), 0 at full size.</summary>
    internal static Bitmap? DecodeBitmap(byte[] bytes, int width)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            return width > 0 ? Bitmap.DecodeToWidth(ms, width) : new Bitmap(ms);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    // ---- actions on mods ----------------------------------------------------------------------------------------

    private async Task<bool> EnsureGameClosedAsync()
    {
        if (!HasGame || _store is null)
        {
            await Dialog.ShowAsync("No game folder", "Choose the folder with Sacred.exe in Settings first.", "OK");
            SectionIndex = 3;
            return false;
        }

        PollGame();
        if (GameRunning)
        {
            await Dialog.ShowAsync("Sacred is running", "Close the game first. It keeps its mod files open and would overwrite the On/Off choices you make here.", "OK");
            return false;
        }

        return true;
    }

    /// <summary>The version of every installed item that counts as installed (a mod needs a readable mod.lua).</summary>
    private Dictionary<string, string> InstalledVersions()
    {
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (InstalledMod m in _installed.Where(m => m.Manifest is not null || m.Kind != ItemKind.Mod))
        {
            versions.TryAdd(m.Id, m.Version);
        }

        return versions;
    }

    public async Task ToggleAsync(ModItemViewModel item)
    {
        if (_store is null || item.Installed?.Manifest is not { } manifest)
        {
            item.ResyncEnabled();
            return;
        }

        bool desired = !item.Installed.Enabled;
        if (!await EnsureGameClosedAsync())
        {
            item.ResyncEnabled();
            return;
        }

        try
        {
            if (desired)
            {
                Dictionary<string, string> versions = InstalledVersions();
                List<string> tooOld = (item.Catalog?.MinVersions ?? new Dictionary<string, string>())
                    .Where(r => manifest.Requires.Contains(r.Key) && versions.TryGetValue(r.Key, out string? have) && !ModRequirement.IsMet(r.Value, have))
                    .Select(r => $"{item.Name} needs {r.Key} {r.Value} or newer, you have {versions[r.Key]}").ToList();
                if (tooOld.Count > 0)
                {
                    await Dialog.ShowAsync(item.Name + " stays off", "A mod it needs is too old. Update it first, then switch this one on.", "OK", lines: tooOld);
                    item.ResyncEnabled();
                    return;
                }

                List<ModItemViewModel> clashes = ActiveConflicts(item);
                if (clashes.Count > 0)
                {
                    DialogResult answer = await Dialog.ShowAsync(item.Name + " does not work with " + string.Join(", ", clashes.Select(c => c.Name)),
                        "The mods listed below are marked incompatible with " + item.Name + ". Turn them off and switch " + item.Name + " on, or leave everything as it is.",
                        "Turn them off and switch on", "Keep as is", lines: clashes.Select(c => c.Name));
                    if (!answer.Primary)
                    {
                        item.ResyncEnabled();
                        return;
                    }

                    foreach (ModItemViewModel clash in clashes.Where(c => c.Installed?.Manifest is not null))
                    {
                        _store.State.SetEnabled(clash.Id, false);
                    }
                }

                foreach (string req in manifest.Requires)
                {
                    ModItemViewModel? dep = _items.GetValueOrDefault(req);
                    if (dep?.Installed is { Manifest: not null } && !dep.Installed.Enabled)
                    {
                        _store.State.SetEnabled(req, true);
                    }
                }
            }

            _store.State.SetEnabled(manifest.Id, desired);
        }
        catch (Exception ex) when (ex is GearStateException or IOException or UnauthorizedAccessException)
        {
            await Dialog.ShowAsync("The choice could not be saved", ex.Message, "OK");
            item.ResyncEnabled();
            return;
        }

        await ReloadInstalledAsync();
        List<string> dependents = _items.Values.Where(i => i.IsInstalled && i.Requirements.Any(r => r.Id == manifest.Id)).Select(i => i.Name).ToList();
        SetStatus(desired ? item.Name + " is on." : item.Name + " is off." + (dependents.Count > 0 ? " In the game, " + string.Join(", ", dependents) + " stay off while it is off." : string.Empty));
        SetUndo("Undo", async () =>
        {
            if (await EnsureGameClosedAsync())
            {
                _store.State.SetEnabled(manifest.Id, !desired);
                await ReloadInstalledAsync();
                SetStatus(item.Name + (desired ? " is off again." : " is on again."));
            }
        });
    }

    public async Task InstallAsync(ModItemViewModel item)
    {
        if (item.Catalog is not { } mod || !await EnsureGameClosedAsync())
        {
            return;
        }

        await InstallManyAsync([mod], item.UpdateAvailable ? "Update " + item.Name : "Install " + item.Name);
    }

    [RelayCommand]
    private async Task UpdateAll()
    {
        List<CatalogMod> updates = AllItems.Where(i => i.CanUpdate && i.Catalog is not null).Select(i => i.Catalog!).ToList();
        if (updates.Count == 0 || !await EnsureGameClosedAsync())
        {
            return;
        }

        await InstallManyAsync(updates, "Update all");
    }

    private async Task InstallManyAsync(List<CatalogMod> wanted, string title)
    {
        ModStore store = _store!;
        InstallPlan plan = ModManagerService.Plan(wanted, _catalog?.Mods ?? [], InstalledVersions());
        if (plan.Unmet.Count > 0)
        {
            await Dialog.ShowAsync("A required version is missing", "Nothing was installed. Update what is listed (or add a source that offers it) and try again.", "OK", lines: plan.Unmet.Select(u => u.Message));
            return;
        }

        List<Recommendation> recommended = ModManagerService.Recommend(plan, _catalog?.Mods ?? [], InstalledVersions());
        List<string> extra = plan.Install.Where(m => !plan.Wanted.Contains(m.Id)).Select(m => m.DisplayName).ToList();
        bool hasPlugin = plan.Install.Any(m => m.Kind == ItemKind.Plugin);
        bool hasTool = plan.Install.Any(m => m.Kind == ItemKind.Tool);
        if (extra.Count > 0 || plan.Missing.Count > 0 || wanted.Count > 1 || hasPlugin || hasTool || recommended.Count > 0)
        {
            Dictionary<string, string> have = InstalledVersions();
            var entries = new List<DialogEntry>();
            foreach (CatalogMod m in plan.Install)
            {
                bool isNeeded = !plan.Wanted.Contains(m.Id);
                bool installed = have.TryGetValue(m.Id, out string? old);
                string newVersion = m.Version.Length > 0 ? m.Version : "?";
                entries.Add(new DialogEntry(
                    m.DisplayName,
                    installed ? "Update" : "New",
                    installed ? (old!.Length > 0 ? old : "?") + "  →  " + newVersion : newVersion,
                    InstallPreview.Describe(m, ToolsRoot),
                    (m.Kind == ItemKind.Mod ? string.Empty : m.KindLabel() + (isNeeded ? ", " : string.Empty)) + (isNeeded ? "needed by the others" : string.Empty),
                    installed ? ChangesText(m.Id, old) : string.Empty));
            }

            var lines = new List<string>();
            lines.AddRange(plan.Missing.Select(m => "not offered by any source: " + m));
            string message = extra.Count > 0 ? "These will be installed. " + extra.Count + " of them are needed by the others." : "These will be installed or updated.";
            if (hasPlugin)
            {
                message += " A plugin copies files into your Sacred folder; a file that is already there is saved and comes back when the plugin is removed.";
            }

            if (hasTool)
            {
                message += " A tool is a program: it is unpacked into " + ToolsRoot + " and starts on its own.";
            }

            if (plan.Missing.Count > 0)
            {
                message += " Some required items are not offered by your sources; the game will switch the mods that need them off.";
            }

            string check = string.Empty;
            if (recommended.Count > 0)
            {
                message += " Recommended, not required: " + string.Join(", ", recommended.Select(r => r.Mod.DisplayName)) + ". Tick the box to install " + (recommended.Count == 1 ? "it" : "them") + " too.";
                check = "Also install the recommended: " + string.Join(", ", recommended.Select(r => r.Mod.DisplayName));
            }

            DialogResult answer = await Dialog.ShowAsync(title, message, "Install", "Cancel", check: check, checkValue: false, lines: lines, entries: entries);
            if (!answer.Primary)
            {
                return;
            }

            if (recommended.Count > 0 && answer.Checked)
            {
                // opt-in: the recommended ones become wanted mods of their own, with whatever they require
                InstallPlan withRecommended = ModManagerService.Plan(wanted.Concat(recommended.Select(r => r.Mod)), _catalog?.Mods ?? [], InstalledVersions());
                if (withRecommended.Unmet.Count > 0)
                {
                    await Dialog.ShowAsync("A required version is missing", "Nothing was installed. Update what is listed (or add a source that offers it) and try again.", "OK", lines: withRecommended.Unmet.Select(u => u.Message));
                    return;
                }

                plan = withRecommended;
            }
        }

        List<BatchItem> results = [];
        await RunExclusiveAsync(async () =>
        {
            var status = new Progress<string>(s => SetStatus(s + "..."));
            results = await _service.InstallPlanAsync(store, plan, status, Progress(), CancellationToken.None, AskPluginConflictAsync);
        });
        await ReloadInstalledAsync();

        List<BatchItem> failed = results.Where(r => r.Error is not null).ToList();
        List<BatchItem> ok = results.Where(r => r.Outcome is not null).ToList();
        failed = failed.Where(f => !f.Aborted).ToList();
        if (failed.Count > 0)
        {
            await Dialog.ShowAsync("Some mods could not be installed", "The others were installed.", "OK", lines: failed.Select(f => f.Id + ": " + f.Error));
        }

        if (ok.Count > 0)
        {
            string names = ok.Count == 1 ? _items.GetValueOrDefault(ok[0].Id)?.Name ?? ok[0].Id : ok.Count + " mods";
            string modified = ok.Sum(o => o.Outcome!.ReplacedModified) is > 0 and var n ? $" ({n} changed file(s) were replaced; the old copy is in the backup)" : string.Empty;
            SetStatus((ok.Any(o => o.Outcome!.PreviousVersion is not null) ? "Updated " : "Installed ") + names + "." + modified, error: failed.Count > 0);
            var undoList = ok.Select(o => o.Outcome!).ToList();
            bool canUndo = undoList.All(o => o.Backup is not null || o.PreviousVersion is null); // an updated plugin or tool has no copy to go back to
            List<BatchItem> warned = ok.Where(o => o.Warning is not null).ToList();
            if (warned.Count > 0)
            {
                SetStatus("Installed, but " + warned[0].Id + ": " + warned[0].Warning, error: true);
                await Dialog.ShowAsync("Installed, but not the version the index lists", "The files were installed as they are in the package.", "OK", lines: warned.Select(w => w.Id + ": " + w.Warning));
            }

            SetUndo("Undo", !canUndo ? null : async () =>
            {
                if (!await EnsureGameClosedAsync())
                {
                    return;
                }

                foreach (InstallOutcome o in undoList)
                {
                    if (o.Backup is not null)
                    {
                        store.Restore(o.Backup);
                    }
                    else
                    {
                        InstalledMod? current = (await store.ScanAsync()).FirstOrDefault(m => m.Id == o.Id);
                        if (current is not null)
                        {
                            store.Uninstall(current, removeData: false, forgetSettings: false);
                        }
                    }
                }

                await ReloadInstalledAsync();
                SetStatus("Undone.");
            });
        }
        else if (failed.Count > 0)
        {
            SetStatus("Nothing was installed.", error: true);
        }

    }

    /// <summary>The plugin to install needs files another installed plugin owns: names it and offers exactly two ways; nothing has been changed yet.</summary>
    private async Task<bool> AskPluginConflictAsync(PluginConflictException conflict)
    {
        string other = _items.GetValueOrDefault(conflict.ConflictingId)?.Name ?? conflict.ConflictingId;
        string mine = _items.GetValueOrDefault(conflict.PluginId)?.Name ?? conflict.PluginId;
        DialogResult answer = await Dialog.ShowAsync("Another plugin uses the same files",
            "\"" + mine + "\" and \"" + other + "\" cannot be installed together: they use the same files. "
            + "Remove \"" + other + "\" and install \"" + mine + "\"? Files you had before are put back first and saved again for the new plugin. Nothing has been changed yet.",
            "Remove " + other + " and install", "Cancel install", lines: conflict.Files);
        return answer.Primary;
    }

    public async Task RemoveAsync(ModItemViewModel item)
    {
        if (item.Installed is not { } mod || _store is null || !await EnsureGameClosedAsync())
        {
            return;
        }

        bool manual = mod.Tracked is null && mod.Kind == ItemKind.Mod;
        List<string> dependents = _items.Values.Where(i => i.IsInstalled && i.Id != item.Id && i.Requirements.Any(r => r.Id == item.Id)).Select(i => i.Name).ToList();
        string message = mod.Kind switch
        {
            ItemKind.Plugin => "The files of the plugin are removed from your Sacred folder; files it replaced come back as they were.",
            ItemKind.Tool => "The files of the tool are removed.",
            _ => manual
                ? "This mod was not installed by the manager, so its whole folder is removed. A backup copy is kept and you can restore it."
                : "The files of the mod are removed. A backup copy is kept and you can restore it.",
        };
        if (dependents.Count > 0)
        {
            message += " These mods need it and will stop working: " + string.Join(", ", dependents) + ".";
        }

        bool removeData = manual;
        if (Settings.AskBeforeRemove || dependents.Count > 0 || mod.Kind != ItemKind.Mod)
        {
            DialogResult answer = await Dialog.ShowAsync("Remove " + item.Name + "?", message, "Remove", "Keep it", mod.Kind switch { ItemKind.Plugin => string.Empty, ItemKind.Tool => "Also delete everything else in the tool's folder", _ => manual ? string.Empty : "Also delete the data and settings the mod saved" }, false, true);
            if (!answer.Primary)
            {
                return;
            }

            removeData = manual || (mod.Kind != ItemKind.Plugin && answer.Checked);
        }

        BackupInfo? backup = null;
        try
        {
            await RunExclusiveAsync(() =>
            {
                backup = _store.Uninstall(mod, removeData, forgetSettings: removeData);
                return Task.CompletedTask;
            });
        }
        catch (Exception ex) when (ex is StoreException or GearStateException)
        {
            await Dialog.ShowAsync("The mod could not be removed", ex.Message, "OK");
            return;
        }

        await ReloadInstalledAsync();
        SetStatus(item.Name + " was removed.");
        if (backup is not null)
        {
            SetUndo("Undo", async () =>
            {
                if (await EnsureGameClosedAsync())
                {
                    _store.Restore(backup);
                    await ReloadInstalledAsync();
                    SetStatus(item.Name + " is back.");
                }
            });
        }
    }

    public async Task RestoreAsync(ModItemViewModel item)
    {
        if (_store is null || !await EnsureGameClosedAsync())
        {
            return;
        }

        List<BackupInfo> backups = _store.Backups(item.Id);
        if (backups.Count == 0)
        {
            await Dialog.ShowAsync("No backup", "There is no earlier copy of this mod.", "OK");
            return;
        }

        BackupInfo latest = backups[0];
        string when = latest.When.ToString("g", System.Globalization.CultureInfo.CurrentCulture);
        DialogResult answer = await Dialog.ShowAsync("Restore the previous copy?",
            $"Version {(latest.Version.Length > 0 ? latest.Version : "unknown")} from {when} ({latest.Reason}) replaces the mod as it is now. The current copy is backed up first, so you can go back again.",
            "Restore", "Cancel");
        if (!answer.Primary)
        {
            return;
        }

        try
        {
            _store.Restore(latest);
        }
        catch (StoreException ex)
        {
            await Dialog.ShowAsync("Restoring failed", ex.Message, "OK");
            return;
        }

        await ReloadInstalledAsync();
        SetStatus(item.Name + " was restored to version " + latest.Version + ".");
    }

    /// <summary>The folder tools are unpacked into: the player's choice, else the manager's own tools folder.</summary>
    public string ToolsRoot => string.IsNullOrWhiteSpace(Settings.ToolsFolder) ? _paths.Tools : Settings.ToolsFolder;

    /// <summary>Starts an installed tool from its own folder.</summary>
    public void LaunchTool(ModItemViewModel item)
    {
        if (_store is null || item.Installed?.Tracked is not { Launch: { Length: > 0 } launch })
        {
            return;
        }

        string? exe = _store.ResolveToolLaunch(item.Id, launch);
        if (exe is null)
        {
            SetStatus(item.Name + ": the program " + launch + " is not there any more. Reinstall it.", error: true);
            return;
        }

        try
        {
            using Process? p = Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = true });
            SetStatus("Started " + item.Name + ".");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            SetStatus(item.Name + " could not be started: " + ex.Message, error: true);
        }
    }

    /// <summary>Uses another folder for tools (empty: the manager's own). Tools that are already installed stay where they are listed.</summary>
    public void SetToolsFolder(string? folder)
    {
        Settings.ToolsFolder = folder?.Trim().Trim('"') ?? string.Empty;
        SaveSettings();
        ApplyGame();
    }

    public void OpenFolder(ModItemViewModel item)
    {
        if (item.Installed is { } m)
        {
            OpenPath(m.Directory);
        }
    }

    public bool IsHeld(string id, string installedVersion) => Settings.HeldVersions.GetValueOrDefault(id) == installedVersion;

    public void ResumeUpdates(ModItemViewModel item)
    {
        Settings.HeldVersions.Remove(item.Id);
        SaveSettings();
        _ = ReloadInstalledAsync();
    }

    /// <summary>Installs an earlier release of an item and keeps it there: no update is offered for it until the player resumes updates.</summary>
    public async Task InstallVersionAsync(ModItemViewModel item, CatalogRelease release)
    {
        if (item.Catalog is not { } mod || !await EnsureGameClosedAsync())
        {
            return;
        }

        // what is installed and needs a newer version of this one than the player is about to get
        List<string> needNewer = AllItems.Where(i => i.IsInstalled && i.Catalog?.MinVersions.GetValueOrDefault(item.Id) is { } min && !ModRequirement.IsMet(min, release.Version))
            .Select(i => i.Name + " needs " + item.Catalog!.DisplayName + " " + i.Catalog!.MinVersions[item.Id] + " or newer").ToList();
        DialogResult answer = await Dialog.ShowAsync("Install " + item.Name + " " + release.Version + "?",
            "This replaces the current version, and updates are not offered for it until you resume them." + (needNewer.Count > 0 ? " Some installed items may stop working:" : string.Empty),
            "Install", "Cancel", lines: needNewer);
        if (!answer.Primary)
        {
            return;
        }

        // held before the install, so the list is right when it reloads; it only counts while this version is the installed one
        Settings.HeldVersions[item.Id] = release.Version;
        SaveSettings();
        await InstallManyAsync([mod.At(release)], "Install " + item.Name + " " + release.Version);
    }

    public Task ShowHistoryAsync(ModItemViewModel item)
        => item.HasHistory ? Dialog.ShowAsync(item.Name + " – version history", string.Empty, "Close", markdown: item.HistoryText, wide: true) : Task.CompletedTask;

    public void OpenGallery(ModItemViewModel item)
    {
        if (item.Catalog is not { } mod || mod.Images.Count == 0)
        {
            return;
        }

        IReadOnlyList<CatalogImage> images = mod.Images;
        Gallery.Open(item.Name, images.Count, async (i, ct) =>
        {
            byte[]? bytes = await _service.GetImageAsync(mod, images[i], allowDownload: true, ct);
            return bytes is null ? null : await Task.Run(() => DecodeBitmap(bytes, 0), ct);
        });
    }

    [RelayCommand]
    private void OpenModsFolder()
    {
        if (_store is not null)
        {
            Directory.CreateDirectory(_store.ModsDir);
            OpenPath(_store.ModsDir);
        }
    }

    public void OpenPath(string path)
    {
        try
        {
            using Process? p = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            SetStatus("Cannot open " + path + ": " + ex.Message, error: true);
        }
    }

    // ---- archive files ----------------------------------------------------------------------------------------------

    [RelayCommand]
    private async Task InstallArchive()
    {
        string? path = PickArchive is null ? null : await PickArchive();
        if (path is not null)
        {
            await InstallArchiveAsync(path);
        }
    }

    /// <summary>Installs the mods found in an archive file (any supported format) (from the picker or dropped onto the window).</summary>
    public async Task InstallArchiveAsync(string path)
    {
        if (!await EnsureGameClosedAsync())
        {
            return;
        }

        List<ModManagerService.LocalMod> found;
        try
        {
            found = ModManagerService.InspectArchive(path);
        }
        catch (PackageException ex)
        {
            await Dialog.ShowAsync("This file cannot be used", ex.Message, "OK");
            return;
        }

        if (found.Count == 0)
        {
            List<string> plugins = ModManagerService.FindPluginFiles(path);
            if (plugins.Count > 0)
            {
                // a Sacred-Bild or Sacred Gear package: not a mod, but the manager installs it from the source (and then finds its updates)
                DialogResult pluginAnswer = await Dialog.ShowAsync("This is a plugin, not a mod",
                    string.Join(" and ", plugins) + " belongs to Sacred-Bild / Sacred Gear. Those are plugins, and the manager installs them from a source, which also finds their updates. "
                    + "Add the Sacred-Bild source, then install Sacred-Bild and Sacred Gear from Browse (tab Plugins).", "Add the Sacred-Bild source", "Cancel");
                if (pluginAnswer.Primary)
                {
                    await AddSourceDirectlyAsync(AppSettings.SacredBildSource);
                    SectionIndex = 1;
                    Browse.CategoryIndex = 2;
                }

                return;
            }

            await Dialog.ShowAsync("No mod in this archive", "A Sacred Gear mod is a folder with a mod.lua file. This archive has none.", "OK");
            return;
        }

        DialogResult answer = await Dialog.ShowAsync("Install from " + Path.GetFileName(path) + "?", found.Count == 1 ? "This mod will be installed." : found.Count + " mods will be installed.", "Install", "Cancel",
            lines: found.Select(f => f.Manifest.DisplayName + (f.Manifest.Version.Length > 0 ? "  " + f.Manifest.Version : string.Empty)));
        if (!answer.Primary)
        {
            return;
        }

        var errors = new List<string>();
        int done = 0;
        await RunExclusiveAsync(() =>
        {
            foreach (ModManagerService.LocalMod f in found)
            {
                try
                {
                    _service.InstallLocal(_store!, path, f.PathInArchive);
                    done++;
                }
                catch (Exception ex) when (ex is StoreException or PackageException)
                {
                    errors.Add(f.Manifest.Id + ": " + ex.Message);
                }
            }

            return Task.CompletedTask;
        });
        await ReloadInstalledAsync();
        if (errors.Count > 0)
        {
            await Dialog.ShowAsync("Some mods could not be installed", string.Empty, "OK", lines: errors);
        }

        SetStatus(done == 0 ? "Nothing was installed." : done == 1 ? "Installed 1 mod from the archive." : $"Installed {done} mods from the archive.", error: done == 0);
    }

    // ---- sources and settings -----------------------------------------------------------------------------------

    public void SaveSettings()
    {
        if (_settingsPath is not null)
        {
            SettingsFile.Save(_settingsPath, Settings);
        }
    }

    public void ApplyTheme()
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = Settings.Theme switch
            {
                "light" => ThemeVariant.Light,
                "dark" => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
    }

    public void Shutdown()
    {
        _poll.Stop();
        _updatePoll.Stop();
        _catalogCts.Cancel();
        SaveSettings();
    }

    public void Dispose()
    {
        _catalogCts.Dispose();
        _thumbnailGate.Dispose();
        _fetcher.Dispose();
    }

    /// <summary>Called when the window gets the focus again: what the game or the player changed outside is picked up.</summary>
    public void OnWindowActivated()
    {
        if (HasGame && !_busy)
        {
            PollGame();
            _ = ReloadInstalledAsync();
        }
    }
}
