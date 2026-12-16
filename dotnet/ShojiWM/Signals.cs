namespace ShojiWM;

public interface IReadOnlySignal<out T>
{
    T Value { get; }
    T Peek();
    IDisposable Subscribe(Action listener);
}

public static class SignalExtensions
{
    /// Transform each read without creating an intermediate computed dependency.
    public static IReadOnlySignal<TResult> Map<T, TResult>(this IReadOnlySignal<T> source, Func<T, TResult> map)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(map);
        return new Mapped<T, TResult>(source, map);
    }

    private sealed class Mapped<T, TResult>(IReadOnlySignal<T> source, Func<T, TResult> map) : IReadOnlySignal<TResult>
    {
        public TResult Value => map(source.Value);
        public TResult Peek() => map(source.Peek());
        public IDisposable Subscribe(Action listener) => source.Subscribe(listener);
    }
}

public interface ISignal<T> : IReadOnlySignal<T>
{
    new T Value { get; set; }
    void Update(Func<T, T> update);
    event Action Changed;
}

public interface ISignals
{
    ISignal<T> Create<T>(T initial);
    IReadOnlySignal<T> Computed<T>(Func<T> compute);
    IDisposable Effect(Action run);
    ISignal<T> WindowState<T>(WaylandWindow window, string key, Func<T> initialize);
}

// Keep mutable sources private while exposing stable, read-only handles.
// The runtime removes all sources together when a window or layer disappears.
internal sealed class SnapshotFields : List<object>
{
    private sealed class EmptySubscription : IDisposable
    {
        internal static readonly EmptySubscription Instance = new();
        public void Dispose() { }
    }

    private sealed class Field<T>(T initial, ISignal<T>? source) : IReadOnlySignal<T>
    {
        public T Value => source is null ? initial : source.Value;
        public T Peek() => source is null ? initial : source.Peek();
        public IDisposable Subscribe(Action listener)
        {
            ArgumentNullException.ThrowIfNull(listener);
            return source?.Subscribe(listener) ?? EmptySubscription.Instance;
        }
        internal void Update(T value) => source!.Value = value;
    }

    internal IReadOnlySignal<T> Bind<T>(ISignals? signals, T initial)
    {
        var source = signals?.Create(initial);
        if (source is not null) Add(source);
        return new Field<T>(initial, source);
    }

    internal static void Set<T>(IReadOnlySignal<T> field, T value) => ((Field<T>)field).Update(value);
}
