using ShojiWM.Wire;

namespace ShojiWM;

// Config authors use typed properties; all style fields come from serde DTOs.
public sealed class Style : WireStyle;

/// Rebuild these children when a signal read by Render or the explicit inputs change.
public sealed record Reactive(Func<IReadOnlyList<CompositionNode>> Render, object? Inputs = null);

public abstract class CompositionNode
{
    public string? Id { get; init; }
    public string? Key { get; init; }
    public Action<bool>? OnHoverChange { get; init; }
    public Action<bool>? OnActiveChange { get; init; }
    public Style? Style { get; init; }
    public IReadOnlyList<CompositionNode> Children { get; init; } = [];
    public Reactive? ReactiveChildren { get; init; }
    protected abstract string Kind { get; }
    protected virtual WireProps Props(Func<string, Action, string> register, string path) => new() { Id = Id, Style = Style ?? new() };

    public WireDecorationNode ToWire(Func<string, Action, string> register, string path = "root") =>
        ToWire(register, path, static (_, region) => region.Render());

    internal WireDecorationNode ToWire(Func<string, Action, string> register, string path,
        Func<string, Reactive, IReadOnlyList<CompositionNode>> resolve) =>
        (this is ManagedWindow root ? root.Content(resolve) : this).ToWireCore(register, path, 0, new(StringComparer.Ordinal), resolve);

    internal IReadOnlyList<CompositionNode> ResolveChildren(string path,
        Func<string, Reactive, IReadOnlyList<CompositionNode>> resolve)
    {
        if (ReactiveChildren is null) return Children;
        if (Children.Count != 0) throw new InvalidOperationException("specify either Children or ReactiveChildren");
        return resolve(path, ReactiveChildren) ?? throw new InvalidOperationException("Reactive returned no children");
    }

    private string ChildPath(string parent, int index) =>
        Key is null ? $"{parent}.{Kind}[{index}]" : $"{parent}.{Kind}#{Key}";

    private WireStateChangeHandler? StateHandler(Func<string, Action, string> register, string path,
        string name, Action<bool>? handler)
    {
        if (handler is null) return null;
        var key = Id is null ? $"{path}.{name}" : $"{path}#{Id}.{name}";
        return new() {
            Kind = "runtime-state-handler",
            TrueId = register(key + ".true", () => handler(true)),
            FalseId = register(key + ".false", () => handler(false)),
        };
    }

    private WireDecorationNode ToWireCore(Func<string, Action, string> register, string path, int depth, HashSet<string> paths,
        Func<string, Reactive, IReadOnlyList<CompositionNode>> resolve)
    {
        if (depth > 30) throw new InvalidOperationException("decoration tree maximum depth exceeded");
        if (!paths.Add(path)) throw new InvalidOperationException($"duplicate decoration node path: {path}");
        var props = Props(register, path);
        if (OnHoverChange is not null || OnActiveChange is not null)
            props = props with {
                OnHoverChange = StateHandler(register, path, "onHoverChange", OnHoverChange),
                OnActiveChange = StateHandler(register, path, "onActiveChange", OnActiveChange),
            };
        return new() {
            Kind = Kind, NodeId = path, Props = props,
            Children = ResolveChildren(path, resolve).Select((child, index) =>
                child.ToWireCore(register, child.ChildPath(path, index), depth + 1, paths, resolve)).ToList(),
        };
    }
}

public sealed class Fragment : CompositionNode
{
    protected override string Kind => "Fragment";
}

public sealed class WindowBorder : CompositionNode
{
    public ResizeHitArea? ResizeHitArea { get; init; }
    protected override string Kind => "WindowBorder";
    protected override WireProps Props(Func<string, Action, string> register, string path) => new()
    {
        Id = Id, Style = Style ?? new(),
        Interaction = ResizeHitArea is null ? null : new() { ResizeHitArea = ResizeHitArea },
    };
}

public enum LayoutDirection { Row, Column }

public sealed class Box : CompositionNode
{
    public LayoutDirection Direction { get; init; } = LayoutDirection.Row;
    protected override string Kind => "Box";
    protected override WireProps Props(Func<string, Action, string> register, string path) => new()
    {
        Id = Id, Style = Style ?? new(), Direction = Direction == LayoutDirection.Column ? "column" : "row",
    };
}

public sealed class Label : CompositionNode
{
    public required string Text { get; init; }
    protected override string Kind => "Label";
    protected override WireProps Props(Func<string, Action, string> register, string path) => new() { Id = Id, Style = Style ?? new(), Text = Text };
}

public sealed class Button : CompositionNode
{
    public Action? OnClick { get; init; }
    public WireWindowAction? WindowAction { get; init; }
    protected override string Kind => "Button";
    protected override WireProps Props(Func<string, Action, string> register, string path)
    {
        if (OnClick is not null && WindowAction is not null) throw new InvalidOperationException("specify either OnClick or WindowAction");
        return new()
        {
            Id = Id, Style = Style ?? new(),
            OnClick = OnClick is not null ? new(register(Id is null ? path + ".onClick" : $"{path}#{Id}", OnClick)) :
                WindowAction is WireWindowAction action ? new(action) : null,
        };
    }
}

public sealed class ClientWindow : CompositionNode
{
    // TS's ClientWindow serializes to "Window", the Rust decoder's slot kind.
    protected override string Kind => "Window";
}

/// The compositor resolves this icon from the current window and its app ID.
public sealed class AppIcon : CompositionNode
{
    protected override string Kind => "AppIcon";
}

public enum ImageFit { Contain, Cover, Fill }

public sealed class Image : CompositionNode
{
    public required string Src { get; init; }
    public ImageFit Fit { get; init; } = ImageFit.Contain;
    protected override string Kind => "Image";
    protected override WireProps Props(Func<string, Action, string> register, string path) => new()
    {
        Id = Id, Style = Style ?? new(), Src = Src,
        Fit = Fit switch {
            ImageFit.Contain => "contain",
            ImageFit.Cover => "cover",
            ImageFit.Fill => "fill",
            _ => throw new ArgumentOutOfRangeException(nameof(Fit)),
        },
    };
}
