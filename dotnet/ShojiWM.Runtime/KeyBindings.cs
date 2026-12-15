using ShojiWM.Wire;
using System.Collections.Immutable;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates : IKeyBindings
{
    internal sealed record KeyRegistration(RuntimeKeyBindingEntry Entry, Action Handler);
    private ImmutableSortedDictionary<string, KeyRegistration>? bindings;
    private ImmutableSortedDictionary<string, KeyRegistration> Bindings => bindings ?? Committed.Bindings;

    public void Bind(string id, string shortcut, Action handler, KeyPhase on = KeyPhase.Press)
    {
        CheckActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(shortcut);
        var normalized = string.Join('+', shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        ArgumentException.ThrowIfNullOrWhiteSpace(normalized, nameof(shortcut));
        var phase = on switch {
            KeyPhase.Press => RuntimeKeyBindingPhase.Press,
            KeyPhase.Release => RuntimeKeyBindingPhase.Release,
            _ => throw new ArgumentOutOfRangeException(nameof(on)),
        };
        NativeEntryPoint.ValidateShortcut(normalized, on);
        bindings = Bindings.SetItem(id, new(new() { Id = id, Shortcut = normalized, On = phase }, handler));
    }

    public bool Unbind(string id)
    {
        CheckActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!Bindings.ContainsKey(id)) return false;
        bindings = Bindings.Remove(id);
        return true;
    }

    internal RuntimeKeyBindingConfigUpdate KeySnapshot() => new() { Entries = Bindings.Values.Select(b => b.Entry).ToList() };

    internal bool InvokeKey(string id)
    {
        CheckActive();
        if (!Bindings.TryGetValue(id, out var binding)) return false;
        binding.Handler();
        return true;
    }

    internal void ClearBindings() => Committed = Committed with { Bindings = Committed.Bindings.Clear() };
}
