//! Development-only polling. Compare paths as well as timestamps so atomic
//! saves, additions and deletions all invalidate the configuration.
use std::{
    collections::BTreeMap,
    fs, io,
    os::unix::fs::MetadataExt,
    path::{Path, PathBuf},
    time::SystemTime,
};

type Files = BTreeMap<PathBuf, (SystemTime, u64, u64)>;

pub(crate) struct Watch {
    path: PathBuf,
    project: bool,
    files: Files,
    dirty: bool,
}

impl Watch {
    pub(crate) fn new(config: &Path, project: Option<&Path>) -> io::Result<Self> {
        let path = std::path::absolute(project.unwrap_or(config))?;
        let mut watch = Self {
            path,
            project: project.is_some(),
            files: Files::new(),
            dirty: false,
        };
        watch.files = watch.scan()?;
        Ok(watch)
    }

    fn scan(&self) -> io::Result<Files> {
        let mut files = Files::new();
        if self.project {
            collect(self.path.parent().unwrap_or(Path::new(".")), &mut files)?;
        } else {
            record(&self.path, &mut files)?;
        }
        Ok(files)
    }

    // Wait for one unchanged interval. A manual request also consumes the
    // currently observed changes; edits during the build remain detectable.
    pub(crate) fn poll(&mut self, manual: bool) -> io::Result<bool> {
        let files = self.scan()?;
        let changed = files != self.files;
        self.files = files;
        let ready = manual || (self.dirty && !changed);
        self.dirty = changed && !manual;
        Ok(ready)
    }
}

fn record(path: &Path, files: &mut Files) -> io::Result<()> {
    match fs::metadata(path) {
        Ok(meta) => {
            files.insert(path.to_owned(), (meta.modified()?, meta.len(), meta.ino()));
            Ok(())
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(e),
    }
}

fn collect(dir: &Path, files: &mut Files) -> io::Result<()> {
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let path = entry.path();
        let kind = entry.file_type()?;
        if kind.is_dir() {
            if !matches!(
                entry.file_name().to_str(),
                Some("bin" | "obj" | ".git" | ".vs" | "node_modules" | "target")
            ) {
                collect(&path, files)?;
            }
        } else if kind.is_file()
            && matches!(
                path.extension().and_then(|s| s.to_str()),
                Some("cs" | "csproj" | "props" | "targets" | "resx")
            )
        {
            record(&path, files)?;
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::bridge::assembly::GenerationDirectory;

    #[test]
    fn project_debounces_edits_ignores_outputs_and_detects_removal() {
        let dir = GenerationDirectory::create().unwrap();
        let path = dir.path();
        let mut watch = Watch::new(Path::new("unused"), Some(&path.join("Config.csproj"))).unwrap();
        for name in ["bin", "obj", "src"] {
            fs::create_dir(path.join(name)).unwrap();
        }
        fs::write(path.join("obj/generated.cs"), "ignored").unwrap();
        assert!(!watch.poll(false).unwrap());
        assert!(!watch.poll(false).unwrap());
        let source = path.join("src/Test.cs");
        fs::write(&source, "one").unwrap();
        assert!(!watch.poll(false).unwrap());
        fs::write(&source, "second").unwrap();
        assert!(!watch.poll(false).unwrap());
        assert!(watch.poll(false).unwrap());
        assert!(!watch.poll(false).unwrap());
        fs::remove_file(source).unwrap();
        assert!(!watch.poll(false).unwrap());
        assert!(watch.poll(false).unwrap());
    }

    #[test]
    fn dll_watch_coalesces_manual_requests_and_detects_replacement() {
        let dir = GenerationDirectory::create().unwrap();
        let dll = dir.path().join("Config.dll");
        let mut watch = Watch::new(&dll, None).unwrap();
        fs::write(&dll, "old").unwrap();
        assert!(watch.poll(true).unwrap());
        assert!(!watch.poll(false).unwrap());
        let next = dir.path().join("new.dll");
        fs::write(&next, "new").unwrap();
        fs::rename(next, dll).unwrap();
        assert!(!watch.poll(false).unwrap());
        assert!(watch.poll(false).unwrap());
    }
}
