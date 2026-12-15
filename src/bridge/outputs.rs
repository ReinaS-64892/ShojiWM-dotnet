//! Convert the optional C# output preferences into upstream tagged values.
use shojiwm_lib::config::{
    RuntimeDisplayConfigUpdate, RuntimeDisplayModePreference, RuntimeOutputConfig,
    RuntimeOutputMode, RuntimeOutputPositionPreference, RuntimeOutputSubpixel,
    RuntimeOutputTransform,
};

pub struct WireOutputSetting {
    pub key: String,
    pub mode: Option<RuntimeOutputMode>,
    pub source: Option<String>,
    pub best: bool,
    pub width: Option<u32>,
    pub height: Option<u32>,
    pub refresh_rate: Option<f64>,
    pub auto: bool,
    pub x: Option<i32>,
    pub y: Option<i32>,
    pub scale: Option<f64>,
    pub transform: Option<RuntimeOutputTransform>,
    pub subpixel: Option<RuntimeOutputSubpixel>,
}

impl WireOutputSetting {
    fn into_entry(self) -> Result<(String, Option<RuntimeOutputConfig>), String> {
        let Some(mode) = self.mode else {
            return Ok((self.key, None));
        };
        let resolution = match (self.best, self.width, self.height, self.refresh_rate) {
            (false, None, None, None) => None,
            (true, None, None, None) => Some(RuntimeDisplayModePreference::Best("best".into())),
            (false, Some(width), Some(height), refresh_rate) if width > 0 && height > 0 => {
                Some(RuntimeDisplayModePreference::Exact {
                    width: width.try_into().map_err(|_| "output width out of range")?,
                    height: height
                        .try_into()
                        .map_err(|_| "output height out of range")?,
                    refresh_rate,
                })
            }
            _ => return Err("invalid output resolution".into()),
        };
        let position = match (self.auto, self.x, self.y) {
            (false, None, None) => None,
            (true, None, None) => Some(RuntimeOutputPositionPreference::Auto("auto".into())),
            (false, Some(x), Some(y)) => Some(RuntimeOutputPositionPreference::Exact { x, y }),
            _ => return Err("invalid output position".into()),
        };
        Ok((
            self.key,
            Some(RuntimeOutputConfig {
                mode: Some(mode),
                source: self.source,
                resolution,
                position,
                scale: self.scale,
                transform: self.transform,
                subpixel: self.subpixel,
            }),
        ))
    }
}

pub fn display_config(
    settings: Vec<WireOutputSetting>,
) -> Result<RuntimeDisplayConfigUpdate, String> {
    Ok(RuntimeDisplayConfigUpdate {
        outputs: settings
            .into_iter()
            .map(WireOutputSetting::into_entry)
            .collect::<Result<_, _>>()?,
    })
}
