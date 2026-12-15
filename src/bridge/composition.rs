use shojiwm_lib::{
    runtime_api::CompositionPatch,
    ssd::{DecorationCachedEvaluationResult, DecorationEvaluationResult, DecorationNode},
};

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
    if old.kind != new.kind
        || old.style != new.style
        || old.interaction != new.interaction
        || old.window_border_interaction != new.window_border_interaction
        || old.children.len() != new.children.len()
    {
        let Some(node_id) = &old.stable_id else {
            return false;
        };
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
    // The compositor requires a full tree or at least one replacement unless
    // this is a managed-only update.
    cached.managed_window_only = patches.is_empty();
    cached.dirty_node_ids = patches
        .iter()
        .map(|patch| patch.node_id().to_owned())
        .collect();
    cached.node_patches = patches;
    cached
}

#[cfg(test)]
mod tests {
    use super::*;
    use shojiwm_lib::ssd::DecorationNodeKind;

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
