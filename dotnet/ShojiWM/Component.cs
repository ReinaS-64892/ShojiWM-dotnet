namespace ShojiWM;

/// A transparent function component. Give siblings stable keys when reordering them.
public sealed class Component(Func<IComponentContext, CompositionNode> render) : CompositionNode
{
    internal Func<IComponentContext, CompositionNode> Render { get; } = render;
    protected override string Kind => "Component";
}

public sealed class ComponentRef<T>(T initial)
{
    public T Current { get; set; } = initial;
}

/// Hooks must be called in the same order during each render of an instance.
public interface IComponentContext
{
    ISignal<T> UseState<T>(T initial);
    ISignal<T> UseState<T>(Func<T> initialize);
    IReadOnlySignal<T> UseComputed<T>(Func<T> compute);
    ComponentRef<T> UseRef<T>(T initial);
    void UseLayoutEffect(Func<Action?> run, params object?[] dependencies);
    void UseEffect(Func<Action?> run, params object?[] dependencies);
    void UseLayoutEffect(Action run, params object?[] dependencies) =>
        UseLayoutEffect(() => { run(); return null; }, dependencies);
    void UseEffect(Action run, params object?[] dependencies) =>
        UseEffect(() => { run(); return null; }, dependencies);
    void OnCleanup(Action cleanup);
    T UseMemo<T>(Func<T> compute, params object?[] dependencies);
}
