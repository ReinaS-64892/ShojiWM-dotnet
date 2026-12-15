namespace ShojiWM;

public interface IReadOnlySignal<out T>
{
    T Value { get; }
    T Peek();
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
