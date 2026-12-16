//! Reused .NET hosting and managed-generation machinery; no compositor state.
mod arena;
pub(crate) mod assembly;
mod assets;
mod composition;
mod effects;
pub(crate) mod evaluator;
mod host;
mod native;
mod native_generated;
mod process;
mod scheduler;
pub(crate) mod source;
