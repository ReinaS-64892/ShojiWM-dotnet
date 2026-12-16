using ShojiWM.Wire;

namespace ShojiWM;

public sealed class WorkspaceId
{
    private WorkspaceId(string? name, double? number) => (Name, Number) = (name, number);
    public string? Name { get; }
    public double? Number { get; }
    public static implicit operator WorkspaceId(string name) => new(name, null);
    public static implicit operator WorkspaceId(double number) => new(null, number);
}

public enum OpaqueRegionPolicy { Trust, Ignore }

public sealed class ManagedWindowTransform
{
    public ManagedWindowTransformSignals? Signals { get; init; }
    // Explicit identity values override a per-window transform too.
    internal TransformOrigin? ExplicitOrigin { get; private init; }
    internal double? ExplicitX { get; private init; }
    internal double? ExplicitY { get; private init; }
    internal double? ExplicitScale { get; private init; }
    public TransformOrigin Origin { get => ExplicitOrigin ?? new() { X = .5, Y = .5 }; init => ExplicitOrigin = value; }
    public double TranslateX { get => ExplicitX ?? 0; init => ExplicitX = value; }
    public double TranslateY { get => ExplicitY ?? 0; init => ExplicitY = value; }
    public double Scale { get => ExplicitScale ?? 1; init => ExplicitScale = value; }
    public double? ScaleX { get; init; }
    public double? ScaleY { get; init; }
}

public sealed class ManagedWindowSignals
{
    public IReadOnlySignal<ManagedWindowRectSnapshot>? Rect { get; init; }
    public IReadOnlySignal<double>? RectX { get; init; }
    public IReadOnlySignal<double>? RectY { get; init; }
    public IReadOnlySignal<double>? RectWidth { get; init; }
    public IReadOnlySignal<double>? RectHeight { get; init; }
    public IReadOnlySignal<WorkspaceId>? Workspace { get; init; }
    public IReadOnlySignal<IReadOnlyList<string>?>? VisibleOutputs { get; init; }
    public IReadOnlySignal<bool>? Visible { get; init; }
    public IReadOnlySignal<bool>? Idle { get; init; }
    public IReadOnlySignal<bool>? Interactive { get; init; }
    public IReadOnlySignal<bool>? ForceRectSize { get; init; }
    public IReadOnlySignal<bool>? Tiled { get; init; }
    public IReadOnlySignal<bool>? AllowTearing { get; init; }
    public IReadOnlySignal<int>? ZIndex { get; init; }
    public IReadOnlySignal<float>? Opacity { get; init; }
    public IReadOnlySignal<ManagedWindowTransform>? Transform { get; init; }
}

public sealed class ManagedWindow : CompositionNode
{
    public ManagedWindowSignals? Signals { get; init; }
    public ManagedWindowRectSnapshot? Rect { get; init; }
    public WorkspaceId? Workspace { get; init; }
    public IReadOnlyList<string>? VisibleOutputs { get; init; }
    public bool Visible { get; init; } = true;
    public bool Idle { get; init; }
    public bool Interactive { get; init; } = true;
    public bool ForceRectSize { get; init; }
    public bool Tiled { get; init; }
    public bool? AllowTearing { get; init; }
    public int? ZIndex { get; init; }
    internal float? ExplicitOpacity { get; private init; }
    public float Opacity { get => ExplicitOpacity ?? 1; init => ExplicitOpacity = value; }
    public ManagedWindowTransform Transform { get; init; } = new();
    public OpaqueRegionPolicy? OpaqueRegion { get; init; }

    protected override string Kind => throw new InvalidOperationException("ManagedWindow must be the root");
    internal CompositionNode Content(Func<string, Reactive, IReadOnlyList<CompositionNode>> resolve)
    {
        var children = ResolveChildren("managedWindow", resolve);
        return children.Count == 1 ? children[0] : new Fragment { Children = children };
    }
}
