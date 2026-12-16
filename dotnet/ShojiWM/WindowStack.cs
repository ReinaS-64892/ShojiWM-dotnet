namespace ShojiWM;

public enum WindowStackPlacement { Front, Back }

/// Stacking order runs from back to front. Bind ZIndex to ManagedWindow.Signals.
public interface IWindowStack
{
    void Add(WaylandWindow window, WindowStackPlacement at = WindowStackPlacement.Front);
    void Remove(WaylandWindow window);
    bool Has(WaylandWindow window);
    void Raise(WaylandWindow window);
    void Lower(WaylandWindow window);
    void MoveBefore(WaylandWindow window, WaylandWindow target);
    void MoveAfter(WaylandWindow window, WaylandWindow target);
    IReadOnlySignal<int> ZIndex(WaylandWindow window);
    int ZIndexValue(WaylandWindow window);
    IReadOnlyList<WaylandWindow> Windows { get; }
    IReadOnlyList<string> Ids { get; }
    WaylandWindow? Front { get; }
    WaylandWindow? Back { get; }
    void Clear();
}
