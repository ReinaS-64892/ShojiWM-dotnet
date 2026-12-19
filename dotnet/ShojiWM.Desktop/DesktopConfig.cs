namespace ShojiWM.Desktop;

public sealed class DesktopConfig : IWindowConfig
{
    private const string WorkspaceGroupId = "desk";
    private const string ActiveWorkspaceState = "desktop.active-workspace";
    private const string WindowWorkspacesState = "desktop.window-workspaces";
    private static readonly string[] WorkspaceIds = ["1", "2", "3", "4"];

    private readonly List<WaylandWindow> windows = [];
    private readonly Dictionary<string, string> restoredWorkspaces = new(StringComparer.Ordinal);
    private ISignal<string> activeWorkspace = null!;
    private WindowStateKey<string> windowWorkspace = null!;
    private WaylandWindow? focusedWindow;

    public void Configure(IConfigBuilder config)
    {
        activeWorkspace = config.Signals.Create(WorkspaceIds[0]);
        windowWorkspace = new("workspace", window =>
            restoredWorkspaces.TryGetValue(window.Id, out var workspace) ? workspace : activeWorkspace.Peek());
        config.Events.Open += OnOpen;
        config.Events.Focus += OnFocus;
        config.Events.FirstCommit += OnFirstCommit;
        config.Events.Close += OnClose;

        var workspaces = config.Workspace;
        workspaces.Configure(() => [new WorkspaceGroup(WorkspaceGroupId, [],
            WorkspaceIds.Select((id, index) => new Workspace(id, id) {
                Active = id == activeWorkspace.Peek(), Coordinates = [(uint)index, 0],
            }).ToArray())]);
        workspaces.Activated += activation => {
            if ((activation.GroupId is null or WorkspaceGroupId) && IsWorkspace(activation.WorkspaceId))
                SelectWorkspace(workspaces, activation.WorkspaceId);
        };
        foreach (var id in WorkspaceIds) {
            config.Key.Bind($"workspace-select-{id}", $"Super+{id}", () => SelectWorkspace(workspaces, id));
            config.Key.Bind($"workspace-move-{id}", $"Super+Shift+{id}", () => MoveFocusedWindow(id));
        }

        config.Key.Bind("launch-terminal", "Super+Return", () => {
            var terminal = config.Env.Get("TERMINAL");
            config.Process.Spawn(ProcessSpec.Exec(string.IsNullOrWhiteSpace(terminal) ? "foot" : terminal));
        });
        config.Key.Bind("close-window", "Super+w", () => GetFocusedWindow()?.Close());
        config.Key.Bind("toggle-fullscreen", "Super+f", () => {
            if (GetFocusedWindow() is not { } window) return;
            if (window.IsFullscreen) window.Unfullscreen();
            else window.Fullscreen();
        });
        config.Key.Bind("toggle-maximize", "Super+m", () => {
            if (GetFocusedWindow() is not { } window) return;
            if (window.IsMaximized) window.Unmaximize();
            else window.Maximize();
        });
        config.Key.Bind("focus-next-window", "Super+Tab", FocusNextWindow);
        config.Pointer.BindWindowMoveModifier("Super");
        config.Pointer.BindWindowResizeModifier("Super");
    }

    public object WindowRenderInputs(WaylandWindow window, RenderContext context) => true;

    public CompositionNode RenderWindow(WaylandWindow window, RenderContext context)
    {
        var workspace = window.State(windowWorkspace);
        var visible = workspace.Map(id => id == activeWorkspace.Value);
        return new ManagedWindow {
            Signals = new() {
                Workspace = workspace.Map(static id => (WorkspaceId)id),
                Visible = visible,
                Interactive = visible,
            },
            Children = [window.IsFullscreen ? new ClientWindow() : DefaultWindowComposition.Render(window)],
        };
    }

    public void OnPersist(RuntimePersistEvent state)
    {
        state.Persist(ActiveWorkspaceState, activeWorkspace.Peek());
        var assignments = new Dictionary<string, string>(restoredWorkspaces, StringComparer.Ordinal);
        foreach (var window in windows) assignments[window.Id] = window.State(windowWorkspace).Peek();
        state.Persist(WindowWorkspacesState, assignments);
    }

    public void OnEnable(RuntimeEnableEvent state)
    {
        if (!state.IsReloading) return;
        if (state.Restore<string>(ActiveWorkspaceState) is { } active && IsWorkspace(active))
            activeWorkspace.Value = active;
        if (state.Restore<Dictionary<string, string>>(WindowWorkspacesState) is { } assignments)
            foreach (var (window, workspace) in assignments)
                if (IsWorkspace(workspace)) restoredWorkspaces[window] = workspace;
    }

    private static bool IsWorkspace(string id) => Array.IndexOf(WorkspaceIds, id) >= 0;

    private void OnOpen(WaylandWindow window)
    {
        _ = window.State(windowWorkspace);
        windows.Add(window);
    }

    private void OnFocus(WaylandWindow window, bool focused)
    {
        if (focused) focusedWindow = window;
        else if (focusedWindow?.Id == window.Id) focusedWindow = null;
    }

    private void OnFirstCommit(WaylandWindow window)
    {
        if (restoredWorkspaces.Remove(window.Id) || focusedWindow is not null) return;
        if (window.State(windowWorkspace).Peek() == activeWorkspace.Peek()) window.Focus();
    }

    private void OnClose(WaylandWindow window)
    {
        restoredWorkspaces.Remove(window.Id);
        windows.RemoveAll(item => item.Id == window.Id);
        if (focusedWindow?.Id == window.Id) focusedWindow = null;
    }

    private WaylandWindow? GetFocusedWindow() =>
        focusedWindow is { } window && window.State(windowWorkspace).Peek() == activeWorkspace.Peek() ? window : null;

    private void SelectWorkspace(IWorkspaces workspaces, string workspace)
    {
        if (activeWorkspace.Peek() == workspace) return;
        activeWorkspace.Value = workspace;
        workspaces.Reconfigure();
        FocusNextWindow();
    }

    private void MoveFocusedWindow(string workspace)
    {
        if (GetFocusedWindow() is not { } window || workspace == activeWorkspace.Peek()) return;
        window.State(windowWorkspace).Value = workspace;
        FocusNextWindow();
    }

    private void FocusNextWindow()
    {
        var active = activeWorkspace.Peek();
        var visible = windows.Where(window => window.State(windowWorkspace).Peek() == active).ToList();
        if (visible.Count == 0) return;
        var current = visible.FindIndex(window => window.Id == focusedWindow?.Id);
        visible[(current + 1) % visible.Count].Focus();
    }
}
