namespace ShojiWM;

// Only the shader input and direct shader stages can be patched independently.
// Nested effects and textures are ordinary dependencies of the containing node.
internal static class EffectSnapshot
{
    private static List<T> ResolveList<T>(List<T> list, Func<T, T> resolve) where T : class
    {
        List<T>? copy = null;
        for (var i = 0; i < list.Count; i++) {
            var item = resolve(list[i]);
            if (!ReferenceEquals(item, list[i])) (copy ??= [.. list])[i] = item;
        }
        return copy ?? list;
    }

    internal static WindowEffects? Resolve(WindowEffects? effects)
    {
        if (effects is null) return null;
        WindowEffect? Slot(WindowEffect? slot) => slot is null ? null : new() {
            Kind = slot.Kind, Region = slot.Region, Outsets = slot.Outsets,
            Effect = Resolve(slot.Effect),
        };
        return new() {
            Behind = Slot(effects.Behind), BehindRootSurface = Slot(effects.BehindRootSurface),
            InFront = Slot(effects.InFront), Replace = Slot(effects.Replace),
            BehindSubsurfaces = Slot(effects.BehindSubsurfaces), ReplaceSubsurfaces = Slot(effects.ReplaceSubsurfaces),
        };
    }

    internal static CompiledEffect Resolve(CompiledEffect effect, Func<ShaderUniform, ShaderUniform>? uniform = null, int depth = 0)
    {
        CheckDepth(depth);
        var input = Input(effect.Input, uniform, depth + 1);
        var pipeline = ResolveList(effect.Pipeline, stage => {
            var shader = Module(stage.Shader, uniform, depth + 1);
            var blend = Input(stage.Input, null, depth + 1);
            var nested = stage.Effect is null ? null : Resolve(stage.Effect, null, depth + 1);
            var dependencies = stage.DependsOn is null ? null :
                ResolveList(stage.DependsOn, item => Input(item, null, depth + 1)!);
            if (shader == stage.Shader && blend == stage.Input && nested == stage.Effect && dependencies == stage.DependsOn)
                return stage;
            return new EffectStage {
                Operation = stage.Operation, Shader = shader, Input = blend, Effect = nested, DependsOn = dependencies,
                Radius = stage.Radius, Passes = stage.Passes, Amount = stage.Amount, Name = stage.Name,
                Mode = stage.Mode, Target = stage.Target,
            };
        });
        if (input == effect.Input && pipeline == effect.Pipeline && effect.CapturePaddingSignal is null &&
            effect.DamagePaddingSignal is null && effect.DirtyWhenSignal is null) return effect;

        // Read only the policy fields that reach the compositor. These reads belong
        // to the containing node, even when its uniforms are patched separately.
        var manual = effect.Refresh == EffectRefresh.Manual;
        var damage = (manual ? effect.ManualBase : effect.Refresh) == EffectRefresh.Damage;
        return new() {
            Input = input, Pipeline = pipeline, PreserveAlpha = effect.PreserveAlpha,
            Refresh = effect.Refresh, ManualBase = effect.ManualBase,
            CapturePadding = effect.CapturePaddingSignal?.Value ?? effect.CapturePadding,
            DamagePadding = damage && effect.DamagePaddingSignal is { } padding ? padding.Value : effect.DamagePadding,
            DirtyWhen = manual && effect.DirtyWhenSignal is { } dirty ? dirty.Value : effect.DirtyWhen,
        };
    }

    private static EffectInput? Input(EffectInput? input, Func<ShaderUniform, ShaderUniform>? uniform, int depth)
    {
        if (input?.Shader is null) return input;
        var shader = Module(input.Shader, uniform, depth);
        return shader == input.Shader ? input : new() {
            Source = input.Source, Shader = shader, State = input.State, Value = input.Value,
        };
    }

    private static ShaderModule? Module(ShaderModule? module, Func<ShaderUniform, ShaderUniform>? uniform, int depth)
    {
        if (module is null) return null;
        CheckDepth(depth);
        var uniforms = ResolveList(module.Uniforms, uniform ?? (static u => u.Snapshot()));
        var textures = ResolveList(module.Textures, texture => {
            var input = Input(texture.Input, null, depth + 1)!;
            return input == texture.Input ? texture : new ShaderTexture { Name = texture.Name, Input = input };
        });
        return uniforms == module.Uniforms && textures == module.Textures ? module :
            new() { Path = module.Path, Uniforms = uniforms, Textures = textures };
    }

    private static void CheckDepth(int depth)
    {
        if (depth > 64) throw new InvalidOperationException("effect graph maximum depth exceeded");
    }
}
