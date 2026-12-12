//! Window identity and geometry are verified in the agent's own Windows session.
use crate::{desktop, proc, proto, secret, wgc_capture, wts};
use proto::Frame;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::path::Path;
use std::time::{Duration, Instant};

const MAX_FRAME_PIXELS: i64 = 3840 * 2160;
const CAPABILITY: &str = "window_capture_v1";

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(C)]
struct Rect { left: i32, top: i32, right: i32, bottom: i32 }

#[derive(Default)]
#[repr(C)]
struct Point { x: i32, y: i32 }

#[derive(Clone, Debug, PartialEq, Eq)]
struct Window {
    hwnd: isize,
    pid: u32,
    tid: u32,
    started_at: u64,
    session: u32,
    client: Rect,
    frame: Rect,
}

#[link(name = "user32")]
unsafe extern "system" {
    fn EnumWindows(callback: extern "system" fn(isize, isize) -> i32, arg: isize) -> i32;
    fn GetForegroundWindow() -> isize;
    fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
    fn GetClientRect(hwnd: isize, rect: *mut Rect) -> i32;
    fn ClientToScreen(hwnd: isize, point: *mut Point) -> i32;
    fn IsWindowVisible(hwnd: isize) -> i32;
    fn WindowFromPoint(point: Point) -> isize;
    fn GetAncestor(hwnd: isize, flags: u32) -> isize;
    fn IsIconic(hwnd: isize) -> i32;
    fn SetThreadDpiAwarenessContext(context: isize) -> isize;
}

#[link(name = "dwmapi")]
unsafe extern "system" {
    fn DwmGetWindowAttribute(hwnd: isize, attr: u32, data: *mut std::ffi::c_void, len: u32) -> i32;
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn OpenProcess(access: u32, inherit: i32, pid: u32) -> isize;
    fn GetProcessTimes(handle: isize, created: *mut u64, exited: *mut u64, kernel: *mut u64, user: *mut u64) -> i32;
    fn QueryFullProcessImageNameW(handle: isize, flags: u32, path: *mut u16, len: *mut u32) -> i32;
    fn WaitForSingleObject(handle: isize, milliseconds: u32) -> u32;
}

struct PhysicalPixels(isize);
impl PhysicalPixels {
    fn enter() -> Result<Self, String> {
        let previous = unsafe { SetThreadDpiAwarenessContext(-4) }; // per-monitor V2
        if previous == 0 { return Err("无法切换到物理像素坐标".to_string()); }
        Ok(Self(previous))
    }
}
impl Drop for PhysicalPixels {
    fn drop(&mut self) { unsafe { SetThreadDpiAwarenessContext(self.0) }; }
}

extern "system" fn collect_visible(hwnd: isize, arg: isize) -> i32 {
    unsafe {
        if IsWindowVisible(hwnd) != 0 && IsIconic(hwnd) == 0 {
            let mut pid = 0;
            let tid = GetWindowThreadProcessId(hwnd, &mut pid);
            if tid != 0 && pid != 0 {
                (&mut *(arg as *mut Vec<(isize, u32, u32)>)).push((hwnd, pid, tid));
            }
        }
    }
    1
}

fn dwm_attr<T: Default>(hwnd: isize, attr: u32) -> Result<T, String> {
    let mut value = T::default();
    let hr = unsafe { DwmGetWindowAttribute(hwnd, attr, (&mut value as *mut T).cast(), std::mem::size_of::<T>() as u32) };
    if hr < 0 { return Err(format!("无法核验窗口显示属性：0x{:08X}", hr as u32)); }
    Ok(value)
}

fn select_unique(mut candidates: impl Iterator<Item = (isize, u32, u32)>, foreground: isize) -> Result<(isize, u32, u32), String> {
    let candidate = candidates.next().ok_or("本会话未找到匹配的可见窗口")?;
    if candidates.next().is_some() || candidate.0 != foreground {
        return Err("匹配窗口不唯一，或目标不是前台窗口".to_string());
    }
    Ok(candidate)
}

fn identify(expected: &str) -> Result<Window, String> {
    let session = wts::current_session_id().ok_or("无法识别代理的 Windows 会话")?;
    let foreground = unsafe { GetForegroundWindow() };
    if foreground == 0 { return Err("本会话没有前台窗口".to_string()); }
    let snapshot = proc::snapshot_processes();
    let mut windows = Vec::new();
    if unsafe { EnumWindows(collect_visible, (&mut windows as *mut Vec<_>) as isize) } == 0 {
        return Err("枚举会话窗口失败".to_string());
    }
    let mut matches = Vec::new();
    for (hwnd, pid, tid) in windows {
        if snapshot.iter().any(|item| item.pid == pid && item.name.eq_ignore_ascii_case(expected))
            && dwm_attr::<u32>(hwnd, 14)? == 0 // DWMWA_CLOAKED
        {
            matches.push((hwnd, pid, tid));
        }
    }
    let (hwnd, pid, tid) = select_unique(matches.into_iter(), foreground)?;
    let started_at = process_start(pid, expected, session)?;
    let mut local = Rect::default();
    if unsafe { GetClientRect(hwnd, &mut local) } == 0 { return Err("无法读取窗口客户区".to_string()); }
    let mut top_left = Point { x: local.left, y: local.top };
    let mut bottom_right = Point { x: local.right, y: local.bottom };
    if unsafe { ClientToScreen(hwnd, &mut top_left) } == 0 || unsafe { ClientToScreen(hwnd, &mut bottom_right) } == 0 {
        return Err("无法读取客户区的物理像素坐标".to_string());
    }
    let client = Rect { left: top_left.x, top: top_left.y, right: bottom_right.x, bottom: bottom_right.y };
    let mut observed_pid = 0;
    let frame = dwm_attr::<Rect>(hwnd, 9)?; // DWMWA_EXTENDED_FRAME_BOUNDS (physical pixels)
    if unsafe { GetWindowThreadProcessId(hwnd, &mut observed_pid) } != tid || observed_pid != pid
        || unsafe { GetForegroundWindow() } != hwnd || unsafe { IsWindowVisible(hwnd) } == 0
        || unsafe { IsIconic(hwnd) } != 0 || dwm_attr::<u32>(hwnd, 14)? != 0
        || process_start(pid, expected, session)? != started_at
    {
        return Err("核验期间前台窗口或进程已变化".to_string());
    }
    let window = Window { hwnd, pid, tid, started_at, session, client, frame };
    window.geometry()?;
    Ok(window)
}

fn process_start(pid: u32, expected: &str, session: u32) -> Result<u64, String> {
    let handle = unsafe { OpenProcess(0x0010_1000, 0, pid) }; // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
    if handle == 0 { return Err("无法核验窗口所属进程".to_string()); }
    let owned = unsafe { OwnedHandle::from_raw_handle(handle as _) };
    let raw = owned.as_raw_handle() as isize;
    let mut path = vec![0u16; 32768];
    let mut len = path.len() as u32;
    let (mut created, mut exited, mut kernel, mut user) = (0, 0, 0, 0);
    if wts::process_session_id(pid) != Some(session)
        || unsafe { GetProcessTimes(raw, &mut created, &mut exited, &mut kernel, &mut user) } == 0
        || created == 0
        || unsafe { WaitForSingleObject(raw, 0) } != 258 // WAIT_TIMEOUT: process remains live
        || unsafe { QueryFullProcessImageNameW(raw, 0, path.as_mut_ptr(), &mut len) } == 0
    {
        return Err("目标进程已退出或不在代理所在会话".to_string());
    }
    let image = String::from_utf16_lossy(&path[..len as usize]);
    if !Path::new(&image).file_name().and_then(|name| name.to_str()).is_some_and(|name| name.eq_ignore_ascii_case(expected)) {
        return Err("窗口所属进程与指定可执行文件不符".to_string());
    }
    Ok(created)
}

impl Window {
    fn geometry(&self) -> Result<(i32, i32, [usize; 4]), String> {
        let (frame, client) = (self.frame, self.client);
        let (fw, fh) = (i64::from(frame.right) - i64::from(frame.left), i64::from(frame.bottom) - i64::from(frame.top));
        let (w, h) = (i64::from(client.right) - i64::from(client.left), i64::from(client.bottom) - i64::from(client.top));
        if w <= 0 || h <= 0 || fw <= 0 || fh <= 0 || fw > 8192 || fh > 8192 || fw * fh > MAX_FRAME_PIXELS
            || client.left < frame.left || client.top < frame.top || client.right > frame.right || client.bottom > frame.bottom
        {
            return Err("客户区不在可核验的 WGC 窗口边界内，或窗口尺寸超限".to_string());
        }
        Ok((fw as i32, fh as i32, [(client.left - frame.left) as usize, (client.top - frame.top) as usize, w as usize, h as usize]))
    }
}


#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct BoundWindow { window: Window, exe: String }

impl BoundWindow {
    pub(crate) fn verify(&self) -> Result<(), String> {
        let _dpi = PhysicalPixels::enter()?;
        if same_window(&self.window, &identify(&self.exe)?) { Ok(()) }
        else { Err("目标窗口、进程或客户区已变化".to_string()) }
    }

    pub(crate) fn pointer(&self, x: i32, y: i32, action: desktop::WindowPointer) -> Result<(), String> {
        let _dpi = PhysicalPixels::enter()?;
        let (px, py) = self.check_point(x, y)?;
        desktop::window_pointer(px, py, action)

    }

    fn check_point(&self, x: i32, y: i32) -> Result<(i32, i32), String> {
        let rect = self.window.client;
        let px = rect.left.checked_add(x).filter(|v| x >= 0 && *v < rect.right).ok_or("横坐标超出客户区")?;
        let py = rect.top.checked_add(y).filter(|v| y >= 0 && *v < rect.bottom).ok_or("纵坐标超出客户区")?;
        let hit = unsafe { WindowFromPoint(Point { x: px, y: py }) };
        if hit == 0 || unsafe { GetAncestor(hit, 2) } != self.window.hwnd
            || unsafe { GetForegroundWindow() } != self.window.hwnd {
            return Err("目标坐标已被遮挡或窗口不在前台".to_string());
        }
        Ok((px, py))
    }

    #[cfg(test)]
    pub(crate) fn fixture() -> Self {
        Self { window: tests::window(), exe: "game.exe".into() }
    }
}
fn validate_exe(exe: &str) -> bool {
    (5..=255).contains(&exe.encode_utf16().count()) && exe == exe.trim()
        && exe.get(exe.len().saturating_sub(4)..).is_some_and(|suffix| suffix.eq_ignore_ascii_case(".exe"))
        && !exe.chars().any(|c| c < ' ' || r#"<>:"/\|?*"#.contains(c))
}

#[path = "window_gpu.rs"]
mod gpu;

#[derive(Default)]
pub(crate) struct WindowFrames {
    last: Option<(Window, String)>,
    sequence: i64,
    latest_input: Option<(BoundWindow, Instant)>,
    gpu: Option<gpu::GpuWindow>,
    input_source: String,
}

impl WindowFrames {
    pub(crate) fn capability(id: String) -> Frame {
        Frame::McpReply { id, ok: true, error: String::new(), width: 0, height: 0,
            source_width: 0, source_height: 0, frame_seq: 0, captured_at_ms: desktop::now_ms(),
            data: CAPABILITY.to_string(), window_binding: None }
    }

    pub(crate) fn observe(&mut self, id: String, exe: Option<&str>) -> Frame {
        let began = Instant::now();
        let result = (|| {
            let exe = exe.filter(|exe| validate_exe(exe)).ok_or_else(|| "需提供确切 .exe 文件名，不接受文件路径".to_string())?;
            Self::capture(exe).map(|(window, width, height, time, png)| (BoundWindow { window, exe: exe.to_ascii_lowercase() }, width, height, time, png))
        })();
        match result {
            Ok((target, width, height, time, png)) => {
                let (binding, frame_seq) = self.record(target.window.clone());
                self.latest_input = Some((target, began));
                self.input_source.clear();
                Frame::McpReply { id, ok: true, error: String::new(), width, height,
                    source_width: width, source_height: height, frame_seq, captured_at_ms: time,
                    data: secret::base64_encode(&png), window_binding: Some(binding) }
            }
            Err(error) => {
                self.last = None;
                self.latest_input = None;
                desktop::fail_reply(&id, error)
            }
        }
    }

    pub(crate) fn for_input(&self, binding: Option<&str>, sequence: Option<i64>) -> Result<&BoundWindow, String> {
        let (_, current_binding) = self.last.as_ref().ok_or("没有可用窗口帧")?;
        let (target, began) = self.latest_input.as_ref().ok_or("没有可用窗口帧")?;
        if binding != Some(current_binding.as_str()) || sequence != Some(self.sequence) || began.elapsed() >= Duration::from_secs(5) {
            return Err("窗口绑定不匹配、不是最新帧或帧已过期".to_string());
        }
        Ok(target)
}

    fn capture(exe: &str) -> Result<(Window, i32, i32, i64, Vec<u8>), String> {
        let _dpi = PhysicalPixels::enter()?;
        let before = identify(exe)?;
        let (fw, fh, crop) = before.geometry()?;
        let verify = || {
            if same_window(&before, &identify(exe)?) { Ok(()) }
            else { Err("采集期间窗口身份或客户区位置/尺寸已变化".to_string()) }
        };
        let (mut pixels, time) = wgc_capture::capture_window_bgra(before.hwnd, fw, fh, crop, &verify)?;
        let width = crop[2] as i32;
        let height = crop[3] as i32;
        let png = desktop::encode_bgrx_to_png(width, height, &mut pixels)?;
        if png.len() > (proto::MAX_SHOT_LINE_BYTES - 1024) / 4 * 3 {
            return Err("原生窗口 PNG 超出协议大小上限".to_string());
        }
        verify()?;
        Ok((before, width, height, time, png))
    }

    fn record(&mut self, window: Window) -> (String, i64) {
        let binding = match &self.last {
            Some((old, binding)) if same_window(old, &window) => binding.clone(),
            _ => secret::base64_encode(&secret::random_bytes(24)),
        };
        self.last = Some((window, binding.clone()));
        self.sequence += 1;
        (binding, self.sequence)
    }
}

fn same_window(before: &Window, after: &Window) -> bool { before == after }

#[cfg(test)]
mod tests {
    use super::*;

    pub(super) fn window() -> Window {
        Window { hwnd: 1, pid: 2, tid: 3, started_at: 4, session: 5,
            client: Rect { left: -199, top: 20, right: -99, bottom: 80 },
            frame: Rect { left: -200, top: 10, right: -98, bottom: 81 } }
    }

    #[test]
    fn exports_only_to_controller_slots() {
        use crate::wgc_capture::export::valid_slot;
        let id = "0123456789abcdef0123456789abcdef";
        assert!(valid_slot(&format!(r"Global\YomoriFrame_{id}")));
        assert!(!valid_slot(&format!(r"Local\YomoriRead_{id}")));
        assert!(!valid_slot(&format!(r"Global\YomoriFrame_{id}0")));
        assert!(!valid_slot(r"Global\YomoriFrame_../../other"));
    }

    #[test]
    fn rejects_wrong_foreground_and_ambiguous_targets() {
        assert!(select_unique([(1, 2, 3)].into_iter(), 9).is_err());
        assert!(select_unique([(1, 2, 3), (9, 2, 3)].into_iter(), 1).is_err());
        assert!(select_unique(std::iter::empty(), 1).is_err());
        assert_eq!(select_unique([(1, 2, 3)].into_iter(), 1).unwrap(), (1, 2, 3));
    }

    #[test]
    fn rejects_process_reuse_and_client_geometry_changes() {
        let before = window();
        assert_eq!(before.geometry().unwrap(), (102, 71, [1, 10, 100, 60]));
        assert!(!same_window(&before, &Window { started_at: 42, ..before.clone() }));
        assert!(!same_window(&before, &Window { hwnd: 42, ..before.clone() }));
        let moved = Window { client: Rect { left: -198, right: -98, ..before.client }, ..before.clone() };
        let resized = Window { client: Rect { bottom: 75, ..before.client }, ..before.clone() };
        assert!(!same_window(&before, &moved));
        assert!(!same_window(&before, &resized));
        assert!(Window { client: Rect { bottom: 82, ..before.client }, ..before }.geometry().is_err());
    }

    #[test]
    fn binding_does_not_survive_reconnect_or_failed_capture() {
        let mut frames = WindowFrames::default();
        let (binding, seq) = frames.record(window());
        assert_eq!(seq, 1);
        assert_eq!(frames.record(window()), (binding.clone(), 2));
        assert!(matches!(frames.observe("bad".into(), Some("C:\\app.exe")), Frame::McpReply { ok: false, window_binding: None, .. }));
        assert_ne!(frames.record(window()).0, binding);
        let (new_binding, new_seq) = WindowFrames::default().record(window());
        assert_ne!(new_binding, binding);
        assert_eq!(new_seq, 1);
    }

    #[test]
    fn input_requires_latest_unexpired_frame_on_this_connection() {
        let mut frames = WindowFrames::default();
        let (binding, seq) = frames.record(window());
        frames.latest_input = Some((BoundWindow::fixture(), Instant::now()));
        assert!(frames.for_input(Some(&binding), Some(seq)).is_ok());
        assert!(frames.for_input(Some("wrong"), Some(seq)).is_err());
        assert!(frames.for_input(Some(&binding), Some(seq - 1)).is_err());
        assert!(WindowFrames::default().for_input(Some(&binding), Some(seq)).is_err());
        frames.latest_input.as_mut().unwrap().1 = Instant::now() - Duration::from_secs(6);
        assert!(frames.for_input(Some(&binding), Some(seq)).is_err());
    }
}
