// Opt-in, shareable texture evidence. Do not copy normal Agent diagnostics into this file.
use crate::secret::{executable_sha256, lower_hex, sha256};
use std::fmt;
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::OnceLock;
use std::time::{SystemTime, UNIX_EPOCH};

const MAX_LOG_BYTES: usize = 1024 * 1024;
static SINK: OnceLock<Option<SyncSender<String>>> = OnceLock::new();

pub(super) struct SlotLog {
    resource: String,
    slot: usize,
    session: Option<u32>,
}

impl SlotLog {
    pub(super) fn new(resource_name: &str, slot: usize) -> Self {
        Self {
            resource: lower_hex(&sha256(resource_name.as_bytes())[..8]),
            slot,
            session: crate::wts::current_session_id(),
        }
    }

    pub(super) fn record(&self, stage: &'static str, details: fmt::Arguments<'_>) {
        let sink = SINK.get_or_init(|| {
            let (send, receive) = mpsc::sync_channel(128);
            std::thread::Builder::new().name("gpu-texture-log".into())
                .spawn(move || write_log(receive)).ok()?;
            Some(send)
        });
        if let Some(sink) = sink {
            // Never wait on file I/O or let diagnostic failures abort a GPU operation.
            let _ = sink.try_send(self.row(stage, details));
        }
    }

    fn row(&self, stage: &str, details: fmt::Arguments<'_>) -> String {
        let session = self.session.map_or_else(|| "unknown".to_owned(), |id| id.to_string());
        format!("direct-gpu.texture-diag v=1 role=agent stage={stage} utc_ms={} pid={} session={session} slot={} resource={} {details}\n",
            utc_ms(), std::process::id(), self.slot, self.resource)
    }
}

fn utc_ms() -> u128 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |time| time.as_millis())
}

fn new_log(root: &Path) -> std::io::Result<File> {
    let dir = root.join("Yomori").join("logs");
    fs::create_dir_all(&dir)?;
    let pid = std::process::id();
    let open = |path: PathBuf| OpenOptions::new().write(true).create_new(true).open(path);
    match open(dir.join(format!("direct-gpu-agent-{pid}.log"))) {
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists =>
            open(dir.join(format!("direct-gpu-agent-{pid}-{}.log", utc_ms()))),
        other => other,
    }
}

fn write_log(receive: Receiver<String>) {
    let root = std::env::var_os("ProgramData").map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(r"C:\ProgramData"));
    let file = new_log(&root).ok().or_else(|| {
        new_log(&PathBuf::from(std::env::var_os("LOCALAPPDATA")?)).ok()
    });
    let Some(mut file) = file else { return; };
    let identity = executable_sha256().unwrap_or("unknown");
    let version = env!("CARGO_PKG_VERSION");
    let session = crate::wts::current_session_id().map_or_else(|| "unknown".to_owned(), |id| id.to_string());
    let header = format!(
        "direct-gpu.texture-diag v=1 role=agent stage=build utc_ms={} pid={} session={session} agent_version={version} agent_sha256={identity}\n",
        utc_ms(), std::process::id()
    );
    if file.write_all(header.as_bytes()).is_err() { return; }
    let mut bytes = header.len();
    for row in receive {
        if row.len() > MAX_LOG_BYTES - bytes || file.write_all(row.as_bytes()).is_err() { return; }
        bytes += row.len();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn slot_rows_use_sha_prefix_and_never_contain_the_input() {
        let log = SlotLog::new("abc", 0);
        let row = log.row("open-end", format_args!("result=failed hresult=0x80070057"));
        assert!(row.contains("slot=0 resource=ba7816bf8f01cfea "));
        assert!(row.contains("utc_ms="));
        let private = "Global\\sensitive-user_S-1-9\r\ncredential";
        let log = SlotLog::new(private, 1);
        let row = log.row("open-start", format_args!("access=0x80000001"));
        assert_eq!(row.lines().count(), 1);
        assert!(!row.contains("sensitive-user") && !row.contains("credential"));
        assert!(row.contains("slot=1 resource="));
    }
}
