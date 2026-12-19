namespace ShojiWM;

/// A retained position whose coordinates and dimensions are tracked independently.
public sealed class LivePosition<T>
{
    private readonly IReadOnlySignal<T> x, y, width, height;

    internal LivePosition(IReadOnlySignal<T> x, IReadOnlySignal<T> y,
        IReadOnlySignal<T> width, IReadOnlySignal<T> height) =>
        (this.x, this.y, this.width, this.height) = (x, y, width, height);

    public T X => x.Value;
    public T Y => y.Value;
    public T Width => width.Value;
    public T Height => height.Value;
}
