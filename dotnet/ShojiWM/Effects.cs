using ShojiWM.Wire;

namespace ShojiWM;

public sealed class ShaderEffect : CompositionNode
{
    public required CompiledEffect Shader { get; init; }
    public LayoutDirection Direction { get; init; } = LayoutDirection.Column;
    protected override string Kind => "ShaderEffect";
    protected override WireProps Props(Func<string, Action, string> register, string path) => new() {
        Id = Id, Style = Style ?? new(), Shader = Shader,
        Direction = Direction == LayoutDirection.Row ? "row" : "column",
    };
}

public enum EffectRefresh { Damage, Always, Manual }
public enum EffectSource { Backdrop, XrayBackdrop, Window, Layer, Popup, Shader, Image, Named, State }
public enum EffectOperation { Shader, Blur, Noise, Save, Blend, Unit, RenderTo }

public sealed class CompiledEffect
{
    public EffectInput? Input { get; init; }
    public List<EffectStage> Pipeline { get; init; } = [];
    public int CapturePadding { get; init; }
    public bool PreserveAlpha { get; init; }
    public EffectRefresh Refresh { get; init; }
    public int DamagePadding { get; init; }
    public bool DirtyWhen { get; init; }
    public EffectRefresh? ManualBase { get; init; }
    public IReadOnlySignal<int>? CapturePaddingSignal { get; init; }
    public IReadOnlySignal<int>? DamagePaddingSignal { get; init; }
    public IReadOnlySignal<bool>? DirtyWhenSignal { get; init; }

    public void Validate()
    {
        if (ManualBase == EffectRefresh.Manual)
            throw new ArgumentException("ManualBase must be Damage or Always");
        if (Pipeline.Count == 0 && Input?.Source != EffectSource.Shader)
            throw new ArgumentException("an empty pipeline requires a shader input");
    }
}

public sealed class ShaderModule
{
    public required string Path { get; init; }
    public List<ShaderUniform> Uniforms { get; init; } = [];
    public List<ShaderTexture> Textures { get; init; } = [];

    public void Validate()
    {
        ArgumentException.ThrowIfNullOrEmpty(Path);
        if (Textures.Count > 7) throw new ArgumentException("at most seven shader textures are supported");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in Uniforms.Select(u => u.Name).Concat(Textures.Select(t => t.Name)))
            if (!names.Add(name)) throw new ArgumentException($"duplicate shader binding {name}");
    }
}

/// One component of a shader vector or flattened uniform array.
public readonly struct ShaderUniformScalar
{
    private readonly float constant;
    private readonly IReadOnlySignal<float>? signal;

    public ShaderUniformScalar(float value) => constant = value;
    public ShaderUniformScalar(IReadOnlySignal<float> value) =>
        signal = value ?? throw new ArgumentNullException(nameof(value));
    public static implicit operator ShaderUniformScalar(float value) => new(value);
    internal float Read() => signal?.Value ?? constant;
}

public sealed class ShaderUniform
{
    public required string Name { get; init; }
    public int Width { get; init; } = 1;
    public bool IsArray { get; init; }
    private Func<List<float>>? Read { get; init; }
    internal bool IsBound => Read is not null;
    public required List<float> Values { get => Read is null ? field : Read(); init; }

    internal ShaderUniform Snapshot()
    {
        if (!IsBound) return this;
        var snapshot = new ShaderUniform { Name = Name, Width = Width, IsArray = IsArray, Values = Values };
        snapshot.Validate();
        return snapshot;
    }

    private static List<float> ReadComponents(IReadOnlyList<ShaderUniformScalar> components)
    {
        var values = new List<float>(components.Count);
        for (var i = 0; i < components.Count; i++) values.Add(components[i].Read());
        return values;
    }

    public static ShaderUniform Vector(string name, params ShaderUniformScalar[] components) =>
        BindComponents(name, components.Length, false, components);

    public static ShaderUniform ComponentArray(string name, int width, params ShaderUniformScalar[] components) =>
        BindComponents(name, width, true, components);

    public static ShaderUniform ComponentArray(string name, int width, IReadOnlySignal<IReadOnlyList<ShaderUniformScalar>> components) =>
        new() { Name = name, Width = width, IsArray = true, Values = [], Read = () => ReadComponents(components.Value) };

    private static ShaderUniform BindComponents(string name, int width, bool array, ShaderUniformScalar[] components)
    {
        // The caller can reuse its array. Keep the original signal identities for future refreshes.
        var copy = components.ToArray();
        return new() { Name = name, Width = width, IsArray = array, Values = [], Read = () => ReadComponents(copy) };
    }

    public static ShaderUniform Value(string name, IReadOnlySignal<float> value) =>
        new() { Name = name, Values = [], Read = () => [value.Value] };
    public static ShaderUniform Vector(string name, int width, IReadOnlySignal<IReadOnlyList<float>> values) =>
        new() { Name = name, Width = width, Values = [], Read = () => [.. values.Value] };
    public static ShaderUniform Array(string name, int width, IReadOnlySignal<IReadOnlyList<float>> values) =>
        new() { Name = name, Width = width, IsArray = true, Values = [], Read = () => [.. values.Value] };

    public void Validate()
    {
        var values = Values;
        if (Width is < 1 or > 4 || values.Count == 0 || values.Count % Width != 0 || (!IsArray && values.Count != Width))
            throw new ArgumentException($"invalid shader uniform dimensions for {Name}");
        if (values.Exists(static value => !float.IsFinite(value)))
            throw new ArgumentException($"non-finite shader uniform value for {Name}");
    }

    public static ShaderUniform Value(string name, params float[] values) =>
        new() { Name = name, Width = values.Length, Values = [.. values] };
    public static ShaderUniform Array(string name, int width, params float[] values) =>
        new() { Name = name, Width = width, IsArray = true, Values = [.. values] };
}

public sealed class ShaderTexture
{
    public required string Name { get; init; }
    public required EffectInput Input { get; init; }
}

public sealed class StateTexture
{
    public string Kind { get; init; } = "state-texture";
    public required string Name { get; init; }
    public float Scale { get; init; } = 1;
    public string Format { get; init; } = "rgba8";
    public string Resize { get; init; } = "clear";
}

public sealed class EffectInput
{
    public required EffectSource Source { get; init; }
    public string? Value { get; init; }
    public ShaderModule? Shader { get; init; }
    public StateTexture? State { get; init; }

    public void Validate()
    {
        if (Source == EffectSource.Shader && Shader is null ||
            Source == EffectSource.State && State is null ||
            Source is EffectSource.Image or EffectSource.Named && string.IsNullOrEmpty(Value))
            throw new ArgumentException($"missing input for {Source}");
    }

    public static EffectInput Backdrop() => new() { Source = EffectSource.Backdrop };
    public static EffectInput XrayBackdrop() => new() { Source = EffectSource.XrayBackdrop };
    public static EffectInput Window(string? include = null) => new() { Source = EffectSource.Window, Value = include };
    public static EffectInput Layer(string? include = null) => new() { Source = EffectSource.Layer, Value = include };
    public static EffectInput Popup(string? include = null) => new() { Source = EffectSource.Popup, Value = include };
    public static EffectInput FromShader(ShaderModule shader) => new() { Source = EffectSource.Shader, Shader = shader };
    public static EffectInput Image(string path) => new() { Source = EffectSource.Image, Value = path };
    public static EffectInput Named(string name) => new() { Source = EffectSource.Named, Value = name };
    public static EffectInput FromState(StateTexture state) => new() { Source = EffectSource.State, State = state };
}

public sealed class EffectStage
{
    public required EffectOperation Operation { get; init; }
    public ShaderModule? Shader { get; init; }
    public int? Radius { get; init; }
    public int? Passes { get; init; }
    public float? Amount { get; init; }
    public string? Name { get; init; }
    public EffectInput? Input { get; init; }
    public string? Mode { get; init; }
    public CompiledEffect? Effect { get; init; }
    public StateTexture? Target { get; init; }
    public List<EffectInput>? DependsOn { get; init; }

    public void Validate()
    {
        if (Operation == EffectOperation.Shader && Shader is null ||
            Operation == EffectOperation.Save && string.IsNullOrEmpty(Name) ||
            Operation == EffectOperation.Blend && Input is null ||
            Operation == EffectOperation.Unit && Effect is null ||
            Operation == EffectOperation.RenderTo && (Target is null || Effect is null))
            throw new ArgumentException($"missing parameters for {Operation}");
    }

    public static EffectStage FromShader(ShaderModule shader) => new() { Operation = EffectOperation.Shader, Shader = shader };
    public static EffectStage DualKawaseBlur(int? radius = null, int? passes = null) =>
        new() { Operation = EffectOperation.Blur, Radius = radius, Passes = passes };
    public static EffectStage Noise(float? amount = null) => new() { Operation = EffectOperation.Noise, Amount = amount };
    public static EffectStage Save(string name) => new() { Operation = EffectOperation.Save, Name = name };
    public static EffectStage Blend(EffectInput input, string? mode = null, float? alpha = null) =>
        new() { Operation = EffectOperation.Blend, Input = input, Mode = mode, Amount = alpha };
    public static EffectStage Unit(CompiledEffect effect) => new() { Operation = EffectOperation.Unit, Effect = effect };
    public static EffectStage RenderTo(StateTexture target, CompiledEffect effect, List<EffectInput>? dependsOn = null) =>
        new() { Operation = EffectOperation.RenderTo, Target = target, Effect = effect, DependsOn = dependsOn };
}

public sealed class EffectOutsets
{
    public int Left { get; init; }
    public int Right { get; init; }
    public int Top { get; init; }
    public int Bottom { get; init; }
    public static implicit operator EffectOutsets(int size) =>
        new() { Left = size, Right = size, Top = size, Bottom = size };
}

public sealed class WindowEffect
{
    public string Kind { get; init; } = "window-effect";
    public required CompiledEffect Effect { get; init; }
    public EffectOutsets? Outsets { get; init; }
    public string? Region { get; init; }
}

public sealed class WindowEffects
{
    public WindowEffect? Behind { get; init; }
    public WindowEffect? BehindRootSurface { get; init; }
    public WindowEffect? InFront { get; init; }
    public WindowEffect? Replace { get; init; }
    public WindowEffect? ReplaceSubsurfaces { get; init; }
    public WindowEffect? BehindSubsurfaces { get; init; }
}

public enum LayerZoneMode { Exclusive, Neutral, DontCare }

public sealed record LayerExclusiveZone
{
    public required LayerZoneMode Mode { get; init; }
    public uint Size { get; init; }
}
