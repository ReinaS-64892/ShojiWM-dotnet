using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed class WorkspaceRegistry(RuntimeUpdates updates) : IWorkspaces
{
    private Func<IReadOnlyList<WorkspaceGroup>>? factory;
    private bool registering = true;
    public event Action<WorkspaceActivation>? Activated;

    public void Configure(Func<IReadOnlyList<WorkspaceGroup>> factory)
    {
        if (!registering) throw new InvalidOperationException("Configure workspaces during Configure");
        this.factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    internal void Finish() => registering = false;

    public void Reconfigure()
    {
        if (factory is null) return;
        updates.SetWorkspace(new() {
            Groups = factory().Select(group => new RuntimeWorkspaceGroupConfig {
                Id = group.Id,
                Outputs = [.. group.Outputs],
                Workspaces = group.Workspaces.Select(workspace => new RuntimeWorkspaceEntry {
                    Id = workspace.Id, Name = workspace.Name, Coordinates = [.. workspace.Coordinates],
                    Active = workspace.Active, Urgent = workspace.Urgent, Hidden = workspace.Hidden,
                }).ToList(),
            }).ToList(),
        });
    }

    internal bool Activate(RuntimeWorkspaceActivateRequestSnapshot request)
    {
        var listeners = Activated;
        if (listeners is null) return false;
        listeners(new(request.WorkspaceId, request.GroupId));
        return true;
    }

    internal void Clear()
    {
        Activated = null;
        factory = null;
    }
}
