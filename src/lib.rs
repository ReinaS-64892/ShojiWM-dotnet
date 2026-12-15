//! A .NET configuration runtime injected through ShojiWM's public runtime API.
mod bridge;
mod pointer;
mod runtime;
mod watch;

pub use runtime::{DotNetLauncher, DotNetRuntime};
pub use shojiwm_lib::run;
