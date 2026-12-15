// Decode the local ABI into upstream wire types. Upstream performs the same
// effect validation for decoration and window pipelines as for TS configs.
use shojiwm_lib::ssd::bridge::*;
use std::collections::BTreeMap;

pub enum EffectRefresh {
    Damage,
    Always,
    Manual,
}
pub enum EffectSource {
    Backdrop,
    XrayBackdrop,
    Window,
    Layer,
    Popup,
    Shader,
    Image,
    Named,
    State,
}
pub enum EffectOperation {
    Shader,
    Blur,
    Noise,
    Save,
    Blend,
    Unit,
    RenderTo,
}

pub struct WireUniform {
    pub name: String,
    pub width: i32,
    pub is_array: bool,
    pub values: Vec<f32>,
}

impl WireUniform {
    fn value(self) -> Result<WireShaderUniformValue, String> {
        let width = self.width as usize;
        if !(1..=4).contains(&width) || self.values.is_empty() || self.values.len() % width != 0 {
            return Err("invalid shader uniform dimensions".into());
        }
        if !self.is_array {
            return match width {
                _ if self.values.len() != width => Err("unexpected shader uniform array".into()),
                1 => Ok(WireShaderUniformValue::Float(self.values[0])),
                _ => Ok(WireShaderUniformValue::Vec(self.values)),
            };
        }
        Ok(WireShaderUniformValue::Array(WireShaderUniformArray {
            kind: "uniform-array".into(),
            element: ["float", "vec2", "vec3", "vec4"][width - 1].into(),
            values: self
                .values
                .chunks_exact(width)
                .map(|v| {
                    if width == 1 {
                        WireShaderUniformArrayElement::Float(v[0])
                    } else {
                        WireShaderUniformArrayElement::Vec(v.to_vec())
                    }
                })
                .collect(),
        }))
    }
}

pub struct WireTexture {
    pub name: String,
    pub input: WireEffectInput,
}

pub struct ShaderModule {
    pub path: String,
    pub uniforms: Vec<WireUniform>,
    pub textures: Vec<WireTexture>,
}

impl TryFrom<ShaderModule> for WireShaderStageFields {
    type Error = String;
    fn try_from(module: ShaderModule) -> Result<Self, String> {
        let mut uniforms = BTreeMap::new();
        for u in module.uniforms {
            if uniforms.insert(u.name.clone(), u.value()?).is_some() {
                return Err("duplicate shader uniform".into());
            }
        }
        let mut textures = BTreeMap::new();
        for t in module.textures {
            if textures.insert(t.name, t.input).is_some() {
                return Err("duplicate shader texture".into());
            }
        }
        Ok(Self {
            shader: WireShaderModule {
                kind: "shader-module".into(),
                path: module.path,
            },
            uniforms,
            textures,
        })
    }
}

pub struct EffectInput {
    pub source: EffectSource,
    pub value: Option<String>,
    pub shader: Option<WireShaderStageFields>,
    pub state: Option<WireStateTexture>,
}

impl TryFrom<EffectInput> for WireEffectInput {
    type Error = String;
    fn try_from(v: EffectInput) -> Result<Self, String> {
        Ok(match v.source {
            EffectSource::Backdrop => Self::BackdropSource,
            EffectSource::XrayBackdrop => Self::XrayBackdropSource,
            EffectSource::Window => Self::WindowSource { include: v.value },
            EffectSource::Layer => Self::LayerSource { include: v.value },
            EffectSource::Popup => Self::PopupSource { include: v.value },
            EffectSource::Shader => Self::ShaderInput(v.shader.ok_or("missing input shader")?),
            EffectSource::Image => Self::ImageSource {
                path: v.value.ok_or("missing image path")?,
            },
            EffectSource::Named => Self::NamedTexture {
                name: v.value.ok_or("missing texture name")?,
            },
            EffectSource::State => Self::StateSource {
                state: v.state.ok_or("missing state texture")?,
            },
        })
    }
}

pub struct EffectStage {
    pub operation: EffectOperation,
    pub shader: Option<WireShaderStageFields>,
    pub radius: Option<i32>,
    pub passes: Option<i32>,
    pub amount: Option<f32>,
    pub name: Option<String>,
    pub input: Option<WireEffectInput>,
    pub mode: Option<String>,
    pub effect: Option<WireCompiledEffect>,
    pub target: Option<WireStateTexture>,
    pub depends_on: Option<Vec<WireEffectInput>>,
}

impl TryFrom<EffectStage> for WireEffectStage {
    type Error = String;
    fn try_from(v: EffectStage) -> Result<Self, String> {
        Ok(match v.operation {
            EffectOperation::Shader => Self::ShaderStage(v.shader.ok_or("missing stage shader")?),
            EffectOperation::Blur => Self::DualKawaseBlur(WireDualKawaseBlurStageFields {
                radius: v.radius,
                passes: v.passes,
            }),
            EffectOperation::Noise => Self::Noise(WireNoiseStageFields {
                noise_kind: None,
                amount: v.amount,
            }),
            EffectOperation::Save => Self::Save(WireSaveStageFields {
                name: v.name.ok_or("missing save name")?,
            }),
            EffectOperation::Blend => Self::Blend(WireBlendStageFields {
                input: v.input.ok_or("missing blend input")?,
                mode: v.mode,
                alpha: v.amount,
            }),
            EffectOperation::Unit => Self::Unit(WireUnitStageFields {
                effect: v.effect.ok_or("missing unit effect")?,
            }),
            EffectOperation::RenderTo => Self::RenderTo(WireRenderToStageFields {
                target: v.target.ok_or("missing render target")?,
                effect: v.effect.ok_or("missing render effect")?,
                depends_on: v.depends_on,
            }),
        })
    }
}

pub struct CompiledEffect {
    pub input: Option<WireEffectInput>,
    pub pipeline: Vec<WireEffectStage>,
    pub capture_padding: i32,
    pub preserve_alpha: bool,
    pub refresh: EffectRefresh,
    pub damage_padding: i32,
    pub dirty_when: bool,
    pub manual_base: Option<EffectRefresh>,
}

impl TryFrom<CompiledEffect> for WireCompiledEffect {
    type Error = String;
    fn try_from(v: CompiledEffect) -> Result<Self, String> {
        use WireAutomaticEffectInvalidationPolicy as Auto;
        use WireEffectInvalidationPolicy as Policy;
        let damage_padding = v.damage_padding;
        let invalidate = match v.refresh {
            EffectRefresh::Damage => Policy::OnSourceDamageBox { damage_padding },
            EffectRefresh::Always => Policy::Always,
            EffectRefresh::Manual => Policy::Manual {
                dirty_when: v.dirty_when,
                base: match v.manual_base {
                    None => None,
                    Some(EffectRefresh::Damage) => {
                        Some(Box::new(Auto::OnSourceDamageBox { damage_padding }))
                    }
                    Some(EffectRefresh::Always) => Some(Box::new(Auto::Always)),
                    Some(EffectRefresh::Manual) => return Err("invalid manual base".into()),
                },
            },
        };
        Ok(Self {
            kind: "compiled-effect".into(),
            input: v.input,
            capture_padding: v.capture_padding,
            pipeline: v.pipeline,
            invalidate: Some(invalidate),
            alpha: v.preserve_alpha.then(|| "preserve".into()),
        })
    }
}

pub struct EffectOutsets {
    pub left: i32,
    pub right: i32,
    pub top: i32,
    pub bottom: i32,
}

impl TryFrom<EffectOutsets> for WireEffectOutsets {
    type Error = String;
    fn try_from(v: EffectOutsets) -> Result<Self, String> {
        Ok(Self::Edges {
            left: Some(v.left),
            right: Some(v.right),
            top: Some(v.top),
            bottom: Some(v.bottom),
        })
    }
}

use shojiwm_lib::ssd::window_model::LayerExclusiveZoneSnapshot;

pub enum LayerZoneMode {
    Exclusive,
    Neutral,
    DontCare,
}

pub struct LayerExclusiveZone {
    pub mode: LayerZoneMode,
    pub size: u32,
}

impl From<LayerExclusiveZoneSnapshot> for LayerExclusiveZone {
    fn from(zone: LayerExclusiveZoneSnapshot) -> Self {
        match zone {
            LayerExclusiveZoneSnapshot::Exclusive { size } => Self {
                mode: LayerZoneMode::Exclusive,
                size,
            },
            LayerExclusiveZoneSnapshot::Neutral => Self {
                mode: LayerZoneMode::Neutral,
                size: 0,
            },
            LayerExclusiveZoneSnapshot::DontCare => Self {
                mode: LayerZoneMode::DontCare,
                size: 0,
            },
        }
    }
}
impl From<LayerExclusiveZone> for LayerExclusiveZoneSnapshot {
    fn from(zone: LayerExclusiveZone) -> Self {
        match zone.mode {
            LayerZoneMode::Exclusive => Self::Exclusive { size: zone.size },
            LayerZoneMode::Neutral => Self::Neutral,
            LayerZoneMode::DontCare => Self::DontCare,
        }
    }
}
