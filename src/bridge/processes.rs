//! Decode the explicit process ABI into upstream's tagged launch types.
use super::{AbiWireProcessLaunch, Reader, Slice, decode_WireProcessLaunch};
use shojiwm_lib::runtime_process::{
    RuntimeProcessAction, RuntimeProcessEntry, RuntimeProcessLaunch, RuntimeProcessReloadPolicy,
    RuntimeProcessRestartPolicy, RuntimeProcessRunPolicy,
};

pub struct WireProcessEnv {
    pub key: String,
    pub value: String,
}
pub struct WireProcessLaunch {
    pub shell: Option<String>,
    pub arguments: Vec<String>,
    pub cwd: Option<String>,
    pub env: Vec<WireProcessEnv>,
}
pub struct WireProcessEntry {
    pub id: String,
    pub launch: WireProcessLaunch,
    pub service: bool,
    pub run: RuntimeProcessRunPolicy,
    pub restart: RuntimeProcessRestartPolicy,
    pub reload: RuntimeProcessReloadPolicy,
}

impl WireProcessLaunch {
    fn action(self) -> Result<RuntimeProcessAction, String> {
        let launch = match (self.shell, self.arguments.is_empty()) {
            (Some(command), true) => RuntimeProcessLaunch::Shell { command },
            (None, false) => RuntimeProcessLaunch::Command {
                command: self.arguments,
            },
            _ => return Err("expected either a shell command or an argument vector".into()),
        };
        if !launch.is_valid() {
            return Err("empty process launch".into());
        }
        Ok(RuntimeProcessAction {
            launch,
            cwd: self.cwd,
            env: self
                .env
                .into_iter()
                .map(|pair| (pair.key, pair.value))
                .collect(),
        })
    }
}

impl WireProcessEntry {
    pub fn entry(self) -> Result<RuntimeProcessEntry, String> {
        let RuntimeProcessAction { launch, cwd, env } = self.launch.action()?;
        Ok(if self.service {
            RuntimeProcessEntry::Service {
                id: self.id,
                launch,
                cwd,
                env,
                restart: self.restart,
                reload: self.reload,
            }
        } else {
            RuntimeProcessEntry::Once {
                id: self.id,
                launch,
                cwd,
                env,
                run_policy: self.run,
            }
        })
    }
}

pub fn actions(
    reader: &mut Reader,
    slice: Slice<AbiWireProcessLaunch>,
) -> Result<Vec<RuntimeProcessAction>, String> {
    reader.array(
        slice,
        |value, r, depth| decode_WireProcessLaunch(value, r, depth)?.action(),
        0,
    )
}
