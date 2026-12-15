namespace ShojiWM;

public sealed record Workspace(string Id, string Name)
{
    public IReadOnlyList<uint> Coordinates { get; init; } = [];
    public bool Active { get; init; }
    public bool Urgent { get; init; }
    public bool Hidden { get; init; }
}

public sealed record WorkspaceGroup(string Id, IReadOnlyList<string> Outputs, IReadOnlyList<Workspace> Workspaces);
public sealed record WorkspaceActivation(string WorkspaceId, string? GroupId);

public interface IWorkspaces
{
    /// Register the function that supplies the current groups and their workspaces.
    void Configure(Func<IReadOnlyList<WorkspaceGroup>> factory);
    /// Evaluate the registered factory again and publish the resulting snapshot.
    void Reconfigure();
    event Action<WorkspaceActivation> Activated;
}
