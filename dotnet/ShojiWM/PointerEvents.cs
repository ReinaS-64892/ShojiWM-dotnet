using ShojiWM.Wire;

namespace ShojiWM
{
    public interface IPointerEvents
    {
        event Action<PointerMoveEventSnapshot> PointerMove;
        event Func<PointerMoveEventSnapshot, ValueTask> PointerMoveAsync;
        event Action<GestureSwipeEventSnapshot> GestureSwipe;
        event Func<GestureSwipeEventSnapshot, ValueTask> GestureSwipeAsync;
    }
}

namespace ShojiWM.Wire
{
    /// Both IDs are null when the pointer is over neither a window nor a layer.
    public sealed record PointerTarget
    {
        public string? WindowId { get; init; }
        public string? LayerId { get; init; }
    }
}
