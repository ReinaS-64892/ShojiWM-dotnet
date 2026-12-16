using ShojiWM.Wire;

namespace ShojiWM.Runtime;

internal sealed partial class RuntimeUpdates
{
    // The published tree owns concrete values. Keep the live bindings separately
    // so a failed refresh cannot mutate the old transport snapshot or its reads.
    internal sealed class UniformBindings(RuntimeUpdates owner)
    {
        private readonly Dictionary<string, CompiledEffect> templates = [];
        private readonly Dictionary<ShaderUniform, Tracked<ShaderUniform>> bindings = [];
        internal readonly ReadSet Reads = new();

        internal CompiledEffect Bind(string path, CompiledEffect effect)
        {
            // Capture nested dependencies in the normal tree scope.
            var template = EffectSnapshot.Resolve(effect, static u => u);
            if (template.Input?.Shader?.Uniforms.Exists(u => u.IsBound) != true &&
                !template.Pipeline.Exists(s => s.Shader?.Uniforms.Exists(u => u.IsBound) == true))
                return template;
            return Resolve(path, template, null, out _);
        }

        private CompiledEffect Resolve(string path, CompiledEffect template, UniformBindings? previous, out bool changed)
        {
            templates.Add(path, template);
            Reads.Visit(path);
            var different = false;
            var result = owner.Capture(Reads, () => EffectSnapshot.Resolve(template, uniform => {
                if (!uniform.IsBound) return uniform;
                var old = previous?.bindings.GetValueOrDefault(uniform);
                var binding = bindings.GetValueOrDefault(uniform) ?? old;
                if (binding is null || !binding.TryReuse(owner)) binding = owner.Track(uniform.Snapshot);
                bindings[uniform] = binding;
                if (old is null || !old.Value.Values.SequenceEqual(binding.Value.Values)) different = true;
                return binding.Value;
            }));
            changed = different;
            return result;
        }

        internal UniformBindings Refresh(ref WireDecorationNode tree)
        {
            if (bindings.Values.All(b => b.TryReuse(owner, subscribe: false))) return this;
            var next = new UniformBindings(owner);
            Dictionary<string, CompiledEffect>? replacements = null;
            foreach (var (path, template) in templates) {
                var shader = next.Resolve(path, template, this, out var changed);
                if (changed) (replacements ??= []).Add(path, shader);
            }
            if (replacements is not null) tree = Patch(tree, replacements);
            return next;
        }

        private static WireDecorationNode Patch(WireDecorationNode node, Dictionary<string, CompiledEffect> replacements)
        {
            List<WireDecorationNode>? children = null;
            for (var i = 0; i < node.Children.Count; i++) {
                var child = Patch(node.Children[i], replacements);
                if (child != node.Children[i]) (children ??= [.. node.Children])[i] = child;
            }
            var props = node.Props;
            if (node.NodeId is { } path && replacements.TryGetValue(path, out var shader))
                props = props with { Shader = shader };
            if (children is null && ReferenceEquals(props, node.Props)) return node;
            return new() { Kind = node.Kind, NodeId = node.NodeId, Props = props, Children = children ?? node.Children };
        }
    }
}
