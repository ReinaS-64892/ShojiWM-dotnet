// Resolve against the original project or DLL, never the staged generation.
// Walk only incoming nodes, before upstream conversion and subtree merging.
use shojiwm_lib::ssd::{DecorationEvaluationError, bridge::*};
use std::path::{Component, Path, PathBuf};

pub(super) struct Assets<'a>(pub &'a Path);
type Result = std::result::Result<(), DecorationEvaluationError>;

impl Assets<'_> {
    pub(super) fn resolve(&self, value: &mut String) -> Result {
        // Leave missing paths for upstream validation.
        if value.is_empty() || Path::new(value).is_absolute() {
            return Ok(());
        }
        let mut path = PathBuf::new();
        for component in self.0.join(&*value).components() {
            match component {
                Component::CurDir => (),
                Component::ParentDir if path.file_name().is_some() => {
                    path.pop();
                }
                Component::ParentDir if path.has_root() => (),
                _ => path.push(component),
            }
        }
        *value = path.into_os_string().into_string().map_err(|_| {
            DecorationEvaluationError::RuntimeProtocol("config-relative path must be UTF-8".into())
        })?;
        Ok(())
    }

    pub fn node(&self, node: &mut WireDecorationNode) -> Result {
        if let Some(src) = &mut node.props.src {
            self.resolve(src)?;
        }
        if let Some(shader) = &mut node.props.shader {
            self.effect(shader)?;
        }
        for child in &mut node.children {
            if let WireDecorationChild::Node(child) = child {
                self.node(child)?;
            }
        }
        Ok(())
    }

    pub fn slots(&self, config: &mut Option<WireWindowEffectConfig>) -> Result {
        if let Some(c) = config {
            for slot in [
                &mut c.behind,
                &mut c.behind_root_surface,
                &mut c.in_front,
                &mut c.replace,
                &mut c.replace_subsurfaces,
                &mut c.behind_subsurfaces,
            ]
            .into_iter()
            .flatten()
            {
                self.effect(&mut slot.effect)?;
            }
        }
        Ok(())
    }

    fn shader(&self, shader: &mut WireShaderStageFields) -> Result {
        self.resolve(&mut shader.shader.path)?;
        for texture in shader.textures.values_mut() {
            self.input(texture)?;
        }
        Ok(())
    }

    fn input(&self, input: &mut WireEffectInput) -> Result {
        match input {
            WireEffectInput::ShaderInput(shader) => self.shader(shader),
            WireEffectInput::ImageSource { path } => self.resolve(path),
            _ => Ok(()),
        }
    }

    pub fn effect(&self, effect: &mut WireCompiledEffect) -> Result {
        if let Some(input) = &mut effect.input {
            self.input(input)?;
        }
        for stage in &mut effect.pipeline {
            use WireEffectStage::*;
            match stage {
                ShaderStage(shader) => self.shader(shader)?,
                Blend(blend) => self.input(&mut blend.input)?,
                Unit(unit) => self.effect(&mut unit.effect)?,
                RenderTo(render) => {
                    self.effect(&mut render.effect)?;
                    for dep in render.depends_on.iter_mut().flatten() {
                        self.input(dep)?;
                    }
                }
                Noise(_) | DualKawaseBlur(_) | Save(_) => (),
            }
        }
        Ok(())
    }
}
