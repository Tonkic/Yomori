//! One HWND producer per connection. Ordinary readers never publish an input frame.
use super::*;
use crate::gpu_direct_capture::{active_adapter, export_frame};
use crate::wgc_capture::export::{valid_slot, WindowSource};

pub(super) struct GpuWindow {
    target: BoundWindow,
    token: String,
    source: Option<WindowSource>,
    last_use: Instant,
    pending: Option<Pending>,
}

struct Pending {
    name: String,
    owner: String,
    epoch: u64,
    began: Instant,
    ticks: i64,
    time: i64,
    luid: i64,
}

impl WindowFrames {
    pub(crate) fn expire_capture(&mut self) {
        if let Some(gpu) = &mut self.gpu {
            if gpu.last_use.elapsed() >= Duration::from_secs(3) { gpu.source = None; }
        }
    }

    pub(crate) fn confirm_gpu(&mut self, call: &desktop::CallParams, epoch: u64, leased: bool) -> Frame {
        let result = (|| -> Result<Frame, String> {
            let gpu = self.gpu.as_mut().ok_or("窗口已失效")?;
            let pending = gpu.pending.as_ref().ok_or("没有待确认的窗口帧")?;
            if pending.name != call.text || pending.ticks.to_string() != call.key || pending.epoch != epoch
                || (leased && pending.owner != self.input_source) || pending.began.elapsed() >= Duration::from_secs(5)
                || active_adapter()? != pending.luid { return Err("窗口帧确认已过期或不属于当前流".into()); }
            let target = gpu.target.clone();
            let pending = gpu.pending.take().ok_or("窗口帧已确认")?;
            target.verify()?;
            let (_, _, crop) = target.window.geometry()?;
            let (width, height) = (crop[2] as i32, crop[3] as i32);
            let (token, seq) = self.record(target.window.clone());
            self.latest_input = Some((target, pending.began));
            self.input_source = pending.owner;
            Ok(Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
                source_width: width, source_height: height, frame_seq: seq, captured_at_ms: pending.time,
                data: call.key.clone(), window_binding: Some(token) })
        })();
        result.unwrap_or_else(|error| desktop::fail_reply(&call.id, error))
    }

    pub(crate) fn gpu_frame(&mut self, call: &desktop::CallParams, exe: Option<&str>, epoch: u64,
                            leased: bool, png_owner: bool, current: impl FnOnce(i64) -> bool) -> Frame {
        let owner = if call.op == "gpu_control" { call.text.as_str() } else { "" };
        let authorize = exe.is_some() && (call.op == "gpu_control" || (call.op == "gpu_png" && (!leased || png_owner)));
        if authorize && leased && self.input_source != owner {
            return desktop::fail_reply(&call.id, "此窗口输入租约属于另一个读取流");
        }
        let began = Instant::now();
        let result = (|| -> Result<Frame, String> {
            let luid = active_adapter()?;
            let _dpi = PhysicalPixels::enter()?;
            let mut binding = None;
            let (width, height) = if let Some(name) = exe {
                if !validate_exe(name) { return Err("需要确切的进程文件名".into()); }
                let window = identify(name)?;
                let (_, _, crop) = window.geometry()?;
                let target = BoundWindow { window, exe: name.to_ascii_lowercase() };
                if self.gpu.as_ref().map(|g| &g.target) != Some(&target) {
                    if call.op != "gpu_info" || leased { return Err("目标窗口变化，请重新打开订阅".into()); }
                    self.gpu = Some(GpuWindow { target, token: secret::base64_encode(&secret::random_bytes(24)),
                        source: None, last_use: began, pending: None });
                }
                binding = self.gpu.as_ref().map(|g| g.token.clone());
                (crop[2] as i32, crop[3] as i32)
            } else {
                let (_, width, height) = wgc_capture::query_primary_monitor_info().ok_or("主显示器不可用")?;
                (width as i32, height as i32)
            };
            if call.op == "gpu_info" {
                return Ok(Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
                    source_width: width, source_height: height, frame_seq: 0, captured_at_ms: desktop::now_ms(),
                    data: luid.to_string(), window_binding: binding });
            }
            if (width, height) != (call.width, call.height) || !valid_slot(&call.text)
                || binding.as_deref().unwrap_or("") != call.key { return Err("显存绑定、尺寸或目标不符".into()); }
            let stamp = if exe.is_some() {
                let gpu = self.gpu.as_mut().ok_or("未绑定窗口")?;
                let (w,h,crop) = gpu.target.window.geometry()?;
                if gpu.source.as_ref().is_some_and(|s| s.luid() != luid) { return Err("显卡已改变".into()); }
                let after = wgc_capture::export::ticks()?;
                if gpu.source.is_none() {
                    gpu.source = Some(WindowSource::new(gpu.target.window.hwnd, w, h, luid)?);
                }
                let result = gpu.source.as_ref().ok_or("采集器未就绪")?.next(after, crop, &call.text, || gpu.target.verify());
                gpu.last_use = Instant::now();
                if result.is_err() { gpu.source = None; }
                result?
            } else {
                export_frame(call.text.clone(), width as u32, height as u32)?
            };
            if active_adapter()? != luid || began.elapsed() >= Duration::from_secs(5) {
                return Err("采集时显卡变化或帧已过期".into());
            }
            let (ticks, time) = stamp.for_delivery(current)?;
            if authorize {
                let gpu = self.gpu.as_mut().ok_or("窗口已失效")?;
                gpu.pending = Some(Pending { name: call.text.clone(), owner: owner.into(), epoch, began, ticks, time, luid });
                // Withhold the input binding until the controller confirms delivery.
                binding = None;
            }
            Ok(Frame::McpReply { id: call.id.clone(), ok: true, error: String::new(), width, height,
                source_width: width, source_height: height, frame_seq: ticks, captured_at_ms: time,
                data: ticks.to_string(), window_binding: binding })
        })();
        result.unwrap_or_else(|error| {
            desktop::fail_reply(&call.id, error)
        })
    }
}
