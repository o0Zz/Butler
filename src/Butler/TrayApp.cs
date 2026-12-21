using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Butler;

// Tray icon. Polls the triggers (schedule, mail, ado, file) and shows the dashboard. Runs themselves are separate Butler processes.
sealed class TrayApp
{
    readonly TrayIcon icon = new() { Icon = AppIcon.Tray, ToolTipText = "Butler", IsVisible = true };
    readonly FileSystemWatcher settingsWatcher;
    FileSystemWatcher? triggersWatcher; // follows the triggers file of the settings
    readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(2) }; // also refreshes the dashboard (live activity)
    readonly DispatcherTimer reloadDelay = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly ConcurrentDictionary<string, SourceStatus> sources = new(); // by trigger kind: last poll and its error
    Settings settings = new();
    List<Trigger> triggers = [];
    DashboardWindow? dashboard;

    public TrayApp(Application app, Platform platform)
    {
        Platform = platform;
        icon.Menu = Menu();
        icon.Clicked += (_, _) => ShowDashboard();
        TrayIcon.SetIcons(app, [icon]);

        Directory.CreateDirectory(Program.Home);
        settingsWatcher = Watch(Program.SettingsFile);
        reloadDelay.Tick += (_, _) => { reloadDelay.Stop(); Reload(); };
        statusTimer.Tick += (_, _) => UpdateStatus();

        ShowSignal.Listen(() => Dispatcher.UIThread.Post(ShowDashboard));

        Reload();
        var poller = new Thread(PollLoop) { IsBackground = true, Name = "Butler poll" };
        poller.Start(); // its first poll catches up what came while Butler was not running
        statusTimer.Start();
        UpdateStatus();
        _ = CheckForNewVersion();
    }

    // At start, then once a day. Offline or rate-limited: no news, tried again tomorrow.
    async Task CheckForNewVersion()
    {
        while (true)
        {
            try { await CheckNow(); }
            catch (Exception e) when (Unreachable(e)) { }
            await Task.Delay(TimeSpan.FromDays(1));
        }
    }

    // Asks GitHub now (also the Settings page's button).
    public async Task<Release?> CheckNow() => NewVersion = await Release.Newer(Program.Version, Platform.Shell.ReleaseSuffix);

    public static bool Unreachable(Exception e) => e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or KeyNotFoundException;

    // Puts the new version in place of this exe, starts it and exits; it waits for this tray to be gone (Program "updated").
    public async Task Update()
    {
        await NewVersion!.Install(Program.Exe);
        Program.Start("updated");
        Exit();
    }

    public Platform Platform { get; }
    public IReadOnlyList<Trigger> Triggers => triggers;
    public Settings Settings => settings;
    public IReadOnlyDictionary<string, SourceStatus> Sources => sources;
    public Runner Runner => Program.NewRunner(settings);
    public string? LastError { get; private set; }
    public Release? NewVersion { get; private set; } // a newer release on GitHub
    public BackupFile? LastBackup { get; private set; } // in the backup folder of the settings
    public string? BackupError { get; private set; }
    readonly object backupLock = new();

    // Re-reads the settings and the triggers file.
    public void Reload()
    {
        try
        {
            settings = Settings.Load(Program.SettingsFile);
            Lang.Use(settings.Language);
            WriteSkill();
            try { LastBackup = Backup.Last(settings); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { LastBackup = null; }
            icon.Menu = Menu();
            if (triggersWatcher == null || Path.Combine(triggersWatcher.Path, triggersWatcher.Filter) != settings.TriggersFile)
            {
                triggersWatcher?.Dispose();
                triggersWatcher = Watch(settings.TriggersFile);
            }
        }
        catch (Exception ex) { Fail("settings.json", ex); return; }
        try
        {
            triggers = Trigger.Load(settings.TriggersFile);
            LastError = null;
        }
        catch (Exception ex) { Fail(Path.GetFileName(settings.TriggersFile), ex); return; }
        Platform.Hotkeys.Listen([.. triggers.Where(t => t.Kind is HotkeyTrigger).Select(t => Hotkey.Parse(t.Field("keys"))!)], key => _ = OnHotkey(key));
        CloseUnusedAgents();
        dashboard?.RefreshAll();
    }

    // The "butler" skill in the skills folder, so that any agent session can configure Butler. Not in a missing folder
    // (the Settings page says so); a write that fails is tried again at the next reload.
    void WriteSkill()
    {
        if (!Directory.Exists(settings.SkillsFolder)) return;
        try { ButlerSkill.Write(settings.SkillsFolder, settings, Program.Exe); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Fail(string file, Exception ex)
    {
        LastError = $"{file}: {ex.Message}";
        Platform.Notifications.Error(T("Butler: {0} not applied", file), ex.Message);
        dashboard?.RefreshAll();
    }

    FileSystemWatcher Watch(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!); // the triggers file is created by its first load
        var w = new FileSystemWatcher(Path.GetDirectoryName(file)!, Path.GetFileName(file)) { EnableRaisingEvents = true };
        // Editors write in bursts, and many save by renaming a temp file over it (Created/Renamed, not Changed).
        FileSystemEventHandler later = (_, _) => Dispatcher.UIThread.Post(() => { reloadDelay.Stop(); reloadDelay.Start(); });
        w.Changed += later;
        w.Created += later;
        w.Renamed += (s, e) => later(s, e);
        return w;
    }

    // Polls each kind when it is due, on its own thread: a slow source (az, Outlook) never freezes the tray.
    void PollLoop()
    {
        var due = new Dictionary<string, DateTime>();
        while (true)
        {
            foreach (var kind in TriggerKind.All)
            {
                if (due.GetValueOrDefault(kind.Name) > DateTime.Now) continue;
                due[kind.Name] = DateTime.Now + kind.Interval;
                Poll(kind);
            }
            if (due.GetValueOrDefault("backup") <= DateTime.Now)
            {
                due["backup"] = DateTime.Now.AddHours(1);
                BackUp(force: false);
            }
            Thread.Sleep(5_000);
        }
    }

    // A zip of the configuration (Backup): when due, from the poll thread, or now (force) from the Settings page.
    // Its error is shown on the Settings page, notified once.
    public void BackUp(bool force)
    {
        lock (backupLock)
        {
            var s = settings;
            try
            {
                if (!force && !Backup.Due(s, Program.SettingsFile, DateTime.Now)) return;
                LastBackup = Backup.Write(s, Program.SettingsFile, DateTime.Now) ?? LastBackup;
                BackupError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (BackupError == null) Platform.Notifications.Error(T("Butler: backup failed"), e.Message);
                BackupError = e.Message;
            }
        }
    }

    void Poll(TriggerKind kind)
    {
        var mine = triggers.Where(t => t.On == kind.Name).ToList();
        if (mine.Count == 0)
        {
            sources.TryRemove(kind.Name, out _);
            return;
        }
        string? error = null;
        try
        {
            foreach (var (t, values) in kind.Poll(mine, settings, Path.Combine(Program.Home, "state"), Platform))
                Program.Start(["run", t.Name, .. values.Select(v => $"{v.Key}={v.Value}")]);
        }
        catch (Exception ex) { error = ex.Message; }
        var before = sources.GetValueOrDefault(kind.Name);
        sources[kind.Name] = new SourceStatus(DateTime.Now, error);
        if (error != null && before?.Error == null) // once, not every poll
            Platform.Notifications.Error(T("Butler: {0} triggers failed", kind.Label), error);
    }

    // A hotkey trigger: its run gets the selected text, then its answer replaces the selection, or goes to the clipboard.
    // The run is a Butler process like any other; the tray keeps the selection, as only it knows the window.
    async Task OnHotkey(Hotkey key)
    {
        var t = triggers.FirstOrDefault(x => x.Kind is HotkeyTrigger && Hotkey.Parse(x.Field("keys")) == key);
        if (t == null) return;
        try
        {
            if (Platform.Hotkeys.Copy() is not { } selection)
            {
                Platform.Notifications.Error(t.Name, T("Select a text first: nothing was copied"));
                return;
            }
            if (selection.Text.Length > 20_000) // passed on the run's command line
            {
                Platform.Notifications.Error(t.Name, T("The selection is too long ({0} characters, at most 20000)", selection.Text.Length));
                return;
            }
            WorkingLabel? label = null;
            Dispatcher.UIThread.Post(() => (label = new WorkingLabel(T("{0}: working", t.Name), selection.X, selection.Y)).Show());
            var runner = Runner;
            RunRecord? run;
            try
            {
                if (runner.Cli.CanStayRunning) // the CLI kept running: about a second
                {
                    var prompt = t.PromptWith(new Dictionary<string, string> { ["text"] = selection.Text });
                    run = await runner.Quick(t.Name, prompt, AgentFor(runner.Cli, settings.ModelFor(t.Model), HotkeyTrigger.MyConfig(t)));
                    if (run.Status != RunStatus.Done) Platform.Notifications.Show(run);
                }
                else // a Butler run process, which notifies when it fails
                {
                    using var process = Program.Start("run", t.Name, "text=" + selection.Text);
                    await process.WaitForExitAsync();
                    run = runner.Recent(20).FirstOrDefault(r => r.Pid == process.Id);
                }
            }
            finally { Dispatcher.UIThread.Post(() => label?.Close()); } // posted after the Show: closes it
            if (run is not { Status: RunStatus.Done, Result: { } answer }) return;
            if (HotkeyTrigger.Pastes(t) && Platform.Hotkeys.Paste(selection, answer)) return;
            Platform.Hotkeys.ToClipboard(answer);
            run.Summary = T("In the clipboard: {0}", run.Summary);
            Platform.Notifications.Show(run);
        }
        catch (Exception ex) { Platform.Notifications.Error(t.Name, ex.Message); }
    }

    // The CLIs kept running for hotkey runs, by CLI, model and config: started at the first use.
    readonly Dictionary<(string Cli, string? Model, bool Mine), QuickAgent> agents = [];

    QuickAgent AgentFor(Cli cli, string? model, bool mine)
    {
        lock (agents)
        {
            if (!agents.TryGetValue((cli.Name, model, mine), out var agent))
                agents[(cli.Name, model, mine)] = agent = new QuickAgent(cli, model, mine, Program.Home);
            return agent;
        }
    }

    // After a reload, those no hotkey trigger uses any more (another CLI, model or config); all of them when Butler exits.
    void CloseUnusedAgents(bool all = false)
    {
        var cli = Runner.Cli.Name;
        var used = all ? [] : triggers.Where(t => t.Kind is HotkeyTrigger).Select(t => (cli, settings.ModelFor(t.Model), HotkeyTrigger.MyConfig(t))).ToHashSet();
        lock (agents)
            foreach (var key in agents.Keys.Where(k => !used.Contains(k)).ToList())
            {
                agents[key].Dispose();
                agents.Remove(key);
            }
    }

    void UpdateStatus()
    {
        var runner = Runner;
        var recent = runner.Recent(50);
        var waiting = recent.Count(r => r.Status == RunStatus.Waiting);
        var failed = runner.UnseenFailures(recent); // until the Runs page is looked at
        var problem = LastError ?? sources.Where(s => s.Value.Error != null).Select(s => T("{0} triggers: {1}", s.Key, s.Value.Error)).FirstOrDefault()
            ?? (failed > 1 ? T("Butler: {0} runs failed", failed) : failed == 1 ? T("Butler: a run failed") : null);
        icon.Icon = problem != null ? AppIcon.TrayError : waiting > 0 ? AppIcon.TrayWaiting(waiting) : AppIcon.Tray;
        var text = problem ?? (waiting > 0 ? T("Butler: {0} waiting for you", waiting) : "Butler");
        icon.ToolTipText = text.Length > 63 ? text[..63] : text; // Windows' tray tooltip limit
        Badge(problem != null ? "" : waiting > 0 ? AppIcon.Count(waiting) : null);
        dashboard?.RefreshRuns();
    }

    // The tray's dot or count on the dashboard's taskbar button, set again for a new window (its button is new).
    (DashboardWindow?, string?) badge;

    void Badge(string? label)
    {
        if (dashboard?.TryGetPlatformHandle()?.Handle is not { } window || badge == (dashboard, label)) return;
        badge = (dashboard, label);
        Platform.Shell.Badge(window, label);
    }

    void ShowDashboard()
    {
        if (dashboard != null)
        {
            if (dashboard.WindowState == WindowState.Minimized) dashboard.WindowState = WindowState.Normal;
            dashboard.Activate();
            return;
        }
        dashboard = new DashboardWindow(this);
        dashboard.Closed += (_, _) => dashboard = null;
        dashboard.Show();
    }

    NativeMenu Menu() =>
        [Item(T("Open dashboard"), ShowDashboard), Item(T("Open folder"), () => Platform.Shell.OpenFolder(Program.Home)), Item(T("Exit"), Exit)];

    static NativeMenuItem Item(string header, Action click)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => click();
        return item;
    }

    void Exit()
    {
        icon.IsVisible = false;
        CloseUnusedAgents(all: true);
        ((IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!).Shutdown();
    }
}

// The last poll of an event source (a trigger kind) and its error, if any.
public sealed record SourceStatus(DateTime Checked, string? Error);
