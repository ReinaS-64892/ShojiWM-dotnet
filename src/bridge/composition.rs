use shojiwm_lib::{
    runtime_api::{CompositionPatch, SHADER_INPUT_STAGE_INDEX},
    ssd::{
        DecorationCachedEvaluationResult, DecorationEvaluationResult, DecorationNode,
        DecorationNodeKind, EffectInput, EffectStage, ShaderStage,
    },
};

// The compositor can address a shader input and top-level shader stages.
// Changes to nested effects, bindings or array lengths require a replacement.
fn stage_changes(
    node_id: &str,
    stage_index: usize,
    old: &ShaderStage,
    new: &ShaderStage,
    patches: &mut Vec<CompositionPatch>,
) -> bool {
    if old.shader != new.shader
        || old.textures != new.textures
        || old.uniforms.len() != new.uniforms.len()
    {
        return false;
    }
    for (name, value) in &new.uniforms {
        let Some(prior) = old.uniforms.get(name) else {
            return false;
        };
        if prior == value {
            continue;
        }
        if !prior.shape_matches(value) {
            return false;
        }
        patches.push(CompositionPatch::ShaderUniform {
            node_id: node_id.to_owned(),
            stage_index,
            name: name.clone(),
            value: value.clone(),
        });
    }
    true
}

fn uniform_changes(
    node_id: &str,
    old: &DecorationNodeKind,
    new: &DecorationNodeKind,
    patches: &mut Vec<CompositionPatch>,
) -> bool {
    let (DecorationNodeKind::ShaderEffect(a), DecorationNodeKind::ShaderEffect(b)) = (old, new)
    else {
        return false;
    };
    let (left, right) = (&a.shader, &b.shader);
    if a.direction != b.direction
        || left.capture_padding != right.capture_padding
        || left.invalidate != right.invalidate
        || left.alpha != right.alpha
        || left.pipeline.len() != right.pipeline.len()
    {
        return false;
    }
    match (&left.input, &right.input) {
        (EffectInput::Shader(x), EffectInput::Shader(y)) => {
            if !stage_changes(node_id, SHADER_INPUT_STAGE_INDEX, x, y, patches) {
                return false;
            }
        }
        (x, y) if x != y => return false,
        _ => {}
    }
    left.pipeline
        .iter()
        .zip(&right.pipeline)
        .enumerate()
        .all(|(index, (x, y))| match (x, y) {
            (EffectStage::Shader(x), EffectStage::Shader(y)) => {
                stage_changes(node_id, index, x, y, patches)
            }
            _ => x == y,
        })
}

// Both trees are validated. A replacement owns its whole subtree, so never
// emit a descendant patch for the same change. Missing or mismatched paths
// require a full tree to resynchronize the compositor.
fn changes(
    old: &DecorationNode,
    new: &DecorationNode,
    patches: &mut Vec<CompositionPatch>,
) -> bool {
    if old.stable_id != new.stable_id {
        return false;
    }
    let checkpoint = patches.len();
    if old.style != new.style
        || old.interaction != new.interaction
        || old.window_border_interaction != new.window_border_interaction
        || old.children.len() != new.children.len()
        || (old.kind != new.kind
            && !old
                .stable_id
                .as_deref()
                .is_some_and(|id| uniform_changes(id, &old.kind, &new.kind, patches)))
    {
        let Some(node_id) = &old.stable_id else {
            return false;
        };
        // A later incompatible stage invalidates earlier patches for this node.
        patches.truncate(checkpoint);
        patches.push(CompositionPatch::ReplaceNode {
            node_id: node_id.clone(),
            node: new.clone(),
        });
        return true;
    }
    old.children
        .iter()
        .zip(&new.children)
        .all(|(a, b)| changes(a, b, patches))
}

pub(super) fn cached_update(
    previous: Option<&DecorationNode>,
    result: DecorationEvaluationResult,
) -> DecorationCachedEvaluationResult {
    let Some(previous) = previous else {
        return result.into();
    };
    let mut patches = Vec::new();
    if !changes(previous, &result.node, &mut patches) {
        return result.into();
    }
    let mut cached: DecorationCachedEvaluationResult = result.into();
    cached.node = None;
    // The compositor requires a full tree or at least one patch unless
    // this is a managed-only update.
    cached.managed_window_only = patches.is_empty();
    cached.dirty_node_ids = patches
        .iter()
        .map(|patch| patch.node_id().to_owned())
        .collect();
    // All patches for a given node are emitted together.
    cached.dirty_node_ids.dedup();
    cached.node_patches = patches;
    cached
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn structure_replaces_the_parent_and_missing_ids_force_a_full_tree() {
        let mut root = DecorationNode::new(DecorationNodeKind::WindowBorder);
        root.stable_id = Some("root".into());
        let mut next = root.clone();
        next.children
            .push(DecorationNode::new(DecorationNodeKind::WindowSlot));
        let mut patches = Vec::new();
        assert!(changes(&root, &next, &mut patches));
        assert_eq!(patches.len(), 1);
        assert_eq!(patches[0].replacement_node(), Some(&next));
        root.stable_id = None;
        next.stable_id = None;
        assert!(!changes(&root, &next, &mut Vec::new()));
    }
}
