using System.Diagnostics.CodeAnalysis;
using ShojiWM.Wire;

namespace ShojiWM;

// Config authors use typed properties; all style fields come from serde DTOs.
public sealed record Style : WireStyle
{
    [System.Text.Json.Serialization.JsonIgnore]
    public StyleSignals? Signals { get; init; }
}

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
        Func<string, Reactive, IReadOnlyList<CompositionNode>> resolve, Action<string>? visit = null,
        Func<string, Component, CompositionNode>? expand = null,
        Func<string, CompiledEffect, CompiledEffect>? bindShader = null)
    {
        visit?.Invoke(path);
        var content = this is ManagedWindow root ? root.Content(resolve) : this;
        return content.ToWireCore(register, path, 0, new(StringComparer.Ordinal), resolve, visit, expand, bindShader);
    }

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
        Func<string, Reactive, IReadOnlyList<CompositionNode>> resolve, Action<string>? visit, Func<string, Component, CompositionNode>? expand,
        Func<string, CompiledEffect, CompiledEffect>? bindShader)
    {
        if (depth > 30) throw new InvalidOperationException("decoration tree maximum depth exceeded");
        if (this is Component component) {
            if (expand is null) throw new InvalidOperationException("Component requires a runtime session");
            if (Id is not null || Style is not null || Children.Count != 0 || ReactiveChildren is not null ||
                OnHoverChange is not null || OnActiveChange is not null)
                throw new InvalidOperationException("Set decoration properties on the component result");
            var method = component.Render.Method;
            path = $"{path}/{method.DeclaringType?.FullName}.{method.Name}#{Key}";
            visit?.Invoke(path);
            var result = expand(path, component);
            return result.ToWireCore(register, path, depth + 1, paths, resolve, visit, expand, bindShader);
        }
        if (!paths.Add(path)) throw new InvalidOperationException($"duplicate decoration node path: {path}");
        if (depth > 0) visit?.Invoke(path);
        var props = Props(register, path);
        if (props.Shader is { } shader)
            props = props with { Shader = bindShader?.Invoke(path, shader) ?? EffectSnapshot.Resolve(shader) };
        if (props.Style is Style { Signals: { } signals })
            props = props with { Style = signals.Resolve(props.Style) };
        if (OnHoverChange is not null || OnActiveChange is not null)
            props = props with {
                OnHoverChange = StateHandler(register, path, "onHoverChange", OnHoverChange),
                OnActiveChange = StateHandler(register, path, "onActiveChange", OnActiveChange),
            };
        return new() {
            Kind = Kind, NodeId = path, Props = props,
            Children = ResolveChildren(path, resolve).Select((child, index) =>
                child.ToWireCore(register, child.ChildPath(path, index), depth + 1, paths, resolve, visit, expand, bindShader)).ToList(),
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
    private readonly IReadOnlySignal<string>? textSignal;
    public Label() { }

    [SetsRequiredMembers]
    public Label(IReadOnlySignal<string> text)
    {
        Text = "";
        textSignal = text ?? throw new ArgumentNullException(nameof(text));
    }

    public required string Text
    {
        get => textSignal?.Value ?? field;
        init {
            if (textSignal is not null) throw new InvalidOperationException("Text is already bound to a signal");
            field = value;
        }
    }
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
    private readonly IReadOnlySignal<string>? srcSignal;
    public Image() { }

    [SetsRequiredMembers]
    public Image(IReadOnlySignal<string> src)
    {
        Src = "";
        srcSignal = src ?? throw new ArgumentNullException(nameof(src));
    }

    public required string Src
    {
        get => srcSignal?.Value ?? field;
        init {
            if (srcSignal is not null) throw new InvalidOperationException("Src is already bound to a signal");
            field = value;
        }
    }
    public ImageFit Fit { get; init; } = ImageFit.Contain;
    public IReadOnlySignal<ImageFit>? FitSignal { get; init; }
    protected override string Kind => "Image";
    protected override WireProps Props(Func<string, Action, string> register, string path) => new()
    {
        Id = Id, Style = Style ?? new(), Src = Src,
        Fit = (FitSignal?.Value ?? Fit) switch {
            ImageFit.Contain => "contain",
            ImageFit.Cover => "cover",
            ImageFit.Fill => "fill",
            _ => throw new ArgumentOutOfRangeException(nameof(Fit)),
        },
    };
}
