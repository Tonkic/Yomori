// Opt-in, shareable texture evidence. Do not copy normal Agent diagnostics into this file.
use crate::secret::{executable_sha256, lower_hex, sha256};
use std::fmt;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Seek, Write};
use std::os::windows::ffi::OsStrExt;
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

#[link(name = "kernel32")]
unsafe extern "system" {
    fn MoveFileW(existing: *const u16, destination: *const u16) -> i32;
}

fn move_without_replacing(existing: &Path, destination: &Path) -> io::Result<()> {
    let wide = |path: &Path| -> Vec<u16> {
        path.as_os_str().encode_wide().chain(std::iter::once(0)).collect()
    };
    let from = wide(existing);
    let to = wide(destination);
    // Both names are in the same directory. MoveFileW does not overwrite an old PID's log.
    if unsafe { MoveFileW(from.as_ptr(), to.as_ptr()) } == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

fn persist(file: &mut File, bytes: &[u8]) -> io::Result<()> {
    file.write_all(bytes)?;
    // File::flush alone would not report a Windows FlushFileBuffers failure.
    file.sync_data()
}

fn append_row(file: &mut File, bytes: &[u8]) -> io::Result<()> {
    let before = file.stream_position()?;
    if let Err(error) = persist(file, bytes) {
        // A short write can leave a partial row. Keep the prior copy useful if possible.
        let _ = file.set_len(before);
        return Err(error);
    }
    Ok(())
}

fn initialize_log(
    root: &Path,
    initial: &[u8],
    write_initial: impl FnOnce(&mut File, &[u8]) -> io::Result<()>,
) -> io::Result<File> {
    let dir = root.join("Yomori").join("logs");
    fs::create_dir_all(&dir)?;
    let pid = std::process::id();
    let nonce = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |time| time.as_nanos());
    let pending = dir.join(format!(".direct-gpu-agent-{pid}-{nonce}.pending"));
    let mut file = OpenOptions::new().write(true).create_new(true).open(&pending)?;

    // No .log file is visible until its complete header (and any replay) is durable.
    // Keep this handle and cursor: Rust's default Windows share mode includes FILE_SHARE_DELETE.
    let initialized = write_initial(&mut file, initial).and_then(|()| {
        match move_without_replacing(&pending, &dir.join(format!("direct-gpu-agent-{pid}.log"))) {
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => move_without_replacing(
                &pending, &dir.join(format!("direct-gpu-agent-{pid}-{nonce}.log")),
            ),
            other => other,
        }
    });
    if let Err(error) = initialized {
        drop(file);
        let _ = fs::remove_file(&pending);
        return Err(error);
    }
    Ok(file)
}

fn write_with_fallback<W>(
    rows: impl IntoIterator<Item = String>,
    header: &[u8],
    mut initialize: impl FnMut(bool, &[u8]) -> io::Result<W>,
    mut append: impl FnMut(&mut W, &[u8]) -> io::Result<()>,
) {
    if header.is_empty() || header.len() > MAX_LOG_BYTES { return; }
    // Hold only the capped, already-sanitized log so the fallback is usable on its own.
    let mut retained = header.to_vec();
    let (mut active, mut using_fallback) = match initialize(false, &retained) {
        Ok(primary) => (primary, false),
        Err(_) => match initialize(true, &retained) {
            Ok(fallback) => (fallback, true),
            Err(_) => return,
        },
    };

    for row in rows {
        if row.len() > MAX_LOG_BYTES - retained.len() { return; }
        retained.extend_from_slice(row.as_bytes());
        if append(&mut active, row.as_bytes()).is_err() {
            drop(active);
            if using_fallback { return; }
            let Ok(fallback) = initialize(true, &retained) else { return; };
            active = fallback;
            using_fallback = true;
        }
    }
}

fn write_log(receive: Receiver<String>) {
    let root = std::env::var_os("ProgramData").map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(r"C:\ProgramData"));
    let fallback = std::env::var_os("LOCALAPPDATA").map(PathBuf::from);
    let identity = executable_sha256().unwrap_or("unknown");
    let version = env!("CARGO_PKG_VERSION");
    let session = crate::wts::current_session_id().map_or_else(|| "unknown".to_owned(), |id| id.to_string());
    let header = format!(
        "direct-gpu.texture-diag v=1 role=agent stage=build utc_ms={} pid={} session={session} agent_version={version} agent_sha256={identity}\n",
        utc_ms(), std::process::id()
    );
    write_with_fallback(receive, header.as_bytes(), |use_fallback, initial| {
        let path = if use_fallback {
            fallback.as_deref().ok_or_else(|| io::Error::from(io::ErrorKind::NotFound))?
        } else {
            root.as_path()
        };
        initialize_log(path, initial, persist)
    }, append_row);
}

#[cfg(test)]
mod tests {
    use super::*;

    const HEADER: &[u8] = b"direct-gpu.texture-diag v=1 role=agent stage=build\n";

    struct TestRoot(PathBuf);
    impl TestRoot {
        fn new() -> Self {
            let root = std::env::temp_dir().join(format!("yomori-texture-sink-{}", crate::gui_replay::run_id()));
            fs::create_dir(&root).unwrap();
            Self(root)
        }
    }
    impl Drop for TestRoot {
        fn drop(&mut self) { let _ = fs::remove_dir_all(&self.0); }
    }

    fn records(root: &Path) -> Vec<Vec<u8>> {
        fs::read_dir(root.join("Yomori").join("logs")).into_iter().flatten()
            .map(|entry| fs::read(entry.unwrap().path()).unwrap()).collect()
    }

    #[test]
    fn blocked_primary_path_preserves_header_and_rows_in_fallback() {
        let root = TestRoot::new();
        let primary = root.0.join("not-a-directory");
        fs::write(&primary, b"untouched").unwrap();
        let fallback = root.0.join("fallback");
        write_with_fallback(["open-start\n".into(), "open-end\n".into()], HEADER,
            |use_fallback, initial| initialize_log(
                if use_fallback { &fallback } else { &primary }, initial, persist,
            ), append_row);
        assert_eq!(fs::read(&primary).unwrap(), b"untouched");
        assert_eq!(records(&fallback), vec![[HEADER, b"open-start\nopen-end\n"].concat()]);
    }

    #[test]
    fn partial_header_is_never_published_and_fallback_gets_complete_header() {
        let root = TestRoot::new();
        let primary = root.0.join("primary");
        let fallback = root.0.join("fallback");
        write_with_fallback(["open-end\n".into()], HEADER, |use_fallback, initial| {
            if use_fallback {
                initialize_log(&fallback, initial, persist)
            } else {
                initialize_log(&primary, initial, |file, header| {
                    file.write_all(&header[..2])?;
                    Err(io::Error::other("synthetic header write failure"))
                })
            }
        }, append_row);
        assert!(records(&primary).is_empty());
        assert_eq!(records(&fallback), vec![[HEADER, b"open-end\n"].concat()]);
    }

    #[test]
    fn later_write_failure_replays_prior_rows_and_retries_failed_row_once() {
        let root = TestRoot::new();
        let primary = root.0.join("primary");
        let fallback = root.0.join("fallback");
        let mut calls = 0;
        write_with_fallback(["open-start\n".into(), "open-end\n".into(), "release\n".into()], HEADER,
            |use_fallback, initial| initialize_log(
                if use_fallback { &fallback } else { &primary }, initial, persist,
            ), |file, row| {
                calls += 1;
                if calls == 2 { return Err(io::Error::other("synthetic row write failure")); }
                append_row(file, row)
            });
        assert_eq!(calls, 3);
        assert_eq!(records(&primary), vec![[HEADER, b"open-start\n"].concat()]);
        assert_eq!(records(&fallback), vec![[HEADER, b"open-start\nopen-end\nrelease\n"].concat()]);
    }

    #[test]
    fn collision_keeps_the_existing_log_and_never_publishes_empty_file() {
        let root = TestRoot::new();
        drop(initialize_log(&root.0, HEADER, persist).unwrap());
        drop(initialize_log(&root.0, b"second build\n", persist).unwrap());
        let mut logs = records(&root.0);
        logs.sort();
        assert_eq!(logs, vec![HEADER.to_vec(), b"second build\n".to_vec()]);
    }

    #[test]
    fn full_log_has_no_fallback_and_preserves_the_last_complete_row() {
        let mut initialized = 0;
        let mut persisted = 0;
        let limit = MAX_LOG_BYTES - HEADER.len();
        write_with_fallback(["X".repeat(limit), "overflow".into()], HEADER, |fallback, header| {
            assert!(!fallback);
            assert_eq!(header, HEADER);
            initialized += 1;
            Ok(())
        }, |_, row| {
            persisted += row.len();
            Ok(())
        });
        assert_eq!((initialized, persisted), (1, limit));
    }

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
