using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates : IDebugController
{
    private bool? fpsCounter, profile;

    public bool FpsCounter
    {
        get { CheckActive(); return fpsCounter ?? Committed.Debug?.FpsCounter ?? false; }
        set { CheckActive(); fpsCounter = value; }
    }
    public bool Profile
    {
        get { CheckActive(); return profile ?? Committed.Debug?.Profile ?? false; }
        set { CheckActive(); profile = value; }
    }

    // The legacy getter can depend on OnEnable. Explicit controller writes
    // take precedence per field and the initial snapshot travels via enable.
    internal void FinishDebugSetup(RuntimeDebugConfigUpdate? defaults)
    {
        Committed = Committed with { Debug = ResolveDebug(defaults) };
        fpsCounter = profile = null;
    }

    private RuntimeDebugConfigUpdate? ResolveDebug(RuntimeDebugConfigUpdate? previous)
    {
        var fps = fpsCounter ?? previous?.FpsCounter ?? false;
        var profiling = profile ?? previous?.Profile ?? false;
        if (fps == (previous?.FpsCounter ?? false) && profiling == (previous?.Profile ?? false))
            return previous;
        return new() { FpsCounter = fps, Profile = profiling };
    }
}
