# direct_gpu 默认取帧、应用共享接口与内存优化

状态：方案已确认，已完成首轮源码接入，待 GitHub Actions 构建及实机验收。以下现状和测量基于 `41fe26b`，运行主控 `2.6.2-dev.21`、Rust 代理 `3.2.9`。实际接口见[本机共享帧](../winui3/docs/shared-frames.md)。

首轮实现以 `gpu_info` 成功回包协商能力，公开工具为 `yomori_frames`。每个读者按请求获取独立源帧，不向多个读者广播同一个帧；通道和窗口共享连接上的采集门。使用一对隔离的写入和交付资源，不借用预览槽。PNG 请求单独分配并在编码后释放，连续读回使用 `bgra8` 流。未删除预览重绑缓存和协议所需的 GDI/GFX。按连接只复用一个窗口采集器，切窗使旧流下一次采集失败。未验证跨进程纹理、长时间使用、实战耗时或净节省。

## 默认行为

选定 `direct_gpu` 后，所有面向应用的通道帧和指定窗口帧都必须来自对应的 WGC/D3D11 显存源。调用方不再选图像后端，不再开第二个显存开关。模式表示要求，不能代替实际就绪检查。尚未出帧、断线、GPU 丢失、适配器不符或代理不支持时明确报错，不从 FreeRDP、GDI、WARP、其他通道、本机桌面或旧帧补图。其他连接模式不变。

**区分采集来源和交付格式。** 保留 `yomori_screenshot` / `yomori_observe` 和 `yomori_window_screenshot` 的 PNG 返回契约，让旧应用也自动使用 GPU 源；只有请求图片时才读回并编码。新增本机通用帧接口，默认给支持 D3D11 的应用共享纹理，支持显式请求 CPU BGRA。OKWW 仍在主控机使用 BGR 数组，不让每帧经过 PNG、Base64 或 JSON，不宣称 CPU 识别全程零拷贝。

| 请求 | direct_gpu 的唯一来源 | 边界 |
| --- | --- | --- |
| 通道画面 | 副会话主显示器的 WGC 生产者，与查看器同源 | 不能当成已核验的游戏窗口，不能授予窗口输入权限 |
| 指定窗口 | 唯一匹配的前台 HWND 的 WGC 客户区 | 同一连接、目标和尺寸复用采集器，不用桌面裁剪冒充窗口 |
| 查看器 | 原有 Composition Swapchain 双槽直呈 | 不等外部应用读取，不改变显隐、音频或连接策略 |

## 修改前的现状与测量

- `winui3/agent-rs/src/wgc_capture.rs` 的 `WgcCapturer::new` 为主显示器建两槽帧池。`winui3/src/Yomori.App/Services/DirectGpuPresentation.cs` 创建两张共享纹理，代理打开同名对象，并非两端各两张。`Ready` / `Writable` 是自动重置事件，合成器释放后才还槽。`DirectGpuBridge.TryCaptureScreenshotBgra` 依赖绑定的渲染器；不能直接当成后台应用的通用接口，也不能把读取时间当作生产时间。
- `YomoriMcpServer.ScreenshotAsync` 目前发送 `observe`，由 `agent-rs/src/desktop.rs::capture_png_bytes` 调用 `BitBlt`。它既不读 FreeRDP 帧，也不读直呈纹理。`WindowScreenshotAsync` 经 `AgentSessionServer.CaptureWindowAsync`、`session.rs` 的 `observe_window` 和 `WindowFrames::observe`，在 `wgc_window.rs` 逐次创建 HWND 采集器与 staging，再由 `window_capture.rs` 编码 PNG 和 Base64。参见[现行窗口协议](../winui3/docs/window-mcp.md)。
- `DirectGpuBridge` 成功呈现首帧后在允许时请求 RDP 裁剪。`Yomori.RdpNative/ycn_rdp.c` 的 GFX SurfaceCommand 分支先计数再判断 `ycn_direct_skip_decode`。接管前可能解码，接管后仍可收命令和 ACK，不能承诺没有图形流量。2026-12-13 UTC+8 双通道日志：00:57:01 至 00:59:11 其中一条连接增加 4,744 条 GFX 命令，`hw_frames`、`sw_frames`、`copy_frame n` 未增长。无需删除会话维持、音频、输入及流控逻辑。
- 1920×1080，OKWW beta.175 只读测量：23 帧去掉前 3 帧，`get_frame()` P50 335.86 ms、P95 367.78 ms。请求到代理读取 WGC 帧约 67.42 ms，读取到客户端完成 JSON 解析约 228.06 ms，解析后约 36.85 ms。各段独立取中位数，前两段用同机墙钟和 `capturedAtMs` 估算，未独立分离编码和 GPU 回读。PNG 中位 4604 KiB。不是预览或实战帧率。
- 双 1080p 通道在线、队列空闲，00:58:38–43 的 6 次样本：主控私有提交约 1453 MiB，工作集约 129 MiB，进程 GPU 计数专用 312.6–316.1 MiB、共享 40.9 MiB。不是纹理独占量。一个代理的专用计数 20881.6 MiB 超过同适配器整卡约 8554 MiB，不能采信或据此判断泄漏。不要叠加进程计数，也不要通过清空工作集宣称优化。

## 实施顺序与接入点

1. **统一定位来源。** 在 `Yomori.App/Services` 引入每通道帧服务。`YomoriMcpServer.cs` 的 `ScreenshotAsync`、`WindowScreenshotAsync` 先解析唯一通道并固定连接代次和模式。`direct_gpu` 必须通过帧服务，失败即返回；旧代理不支持时提示升级。保留 PNG 的裁剪、缩放、坐标、帧龄与原生窗口尺寸语义。核查 `RdpEmbeddedClient.TryCopyFrame`、原生 `ycn_rdp_grab_frame` / `ycn_rdp_copy_frame` 的调用方，禁止直连时对外返回启动阶段遗留的 RDP 快照。不得因截图临时解除图形裁剪。
2. **通道源按需分发。** `gpu_direct_capture.rs` 与 `DirectGpuBridge.cs` 将应用订阅和预览订阅分开计数。一个主显示器只建一个 WGC 生产者。有读者时才从同一源纹理并行发布到有界导出槽；无需重建桌面采集器。查看器隐藏、全屏换绑或关闭预览时，有授权读者就保留生产者，不依赖视图对象，最后一个读者退出后回收导出资源。每槽记录真实源时间、序号和代次；静止桌面重绘不生成新的观测序号。
3. **窗口源复用。** `AgentSessionServer.cs` 逐连接协商 `window_gpu_v1`；由 `session.rs` 的每连接 worker 管理 `WindowFrames` 与专用 `CreateForWindow` 采集器。复用 WinRT、D3D11 设备、帧池和匹配尺寸的纹理。沿用 `identify` 的前台 HWND、PID、启动时间、会话、客户区和外框校验，取帧前后及发布前复核；只复制客户区。同目标共享生产者，切目标要显式结束旧绑定。旧连接不可授权新连接。销毁前先解绑回调并关闭帧池，设备与 WinRT 由所属线程释放。
4. **本机应用接口。** 通过已鉴权的本机控制入口打开 `frames.open(channel_id, scope, process_exe?, format?)`，`scope=channel|window` 必填，窗口必须给精确进程名，默认 `format=d3d11`。校验本机调用者身份和读取权限，用受限本机 IPC 交付只读资源，不向任意进程、命令行或日志公开全局句柄。`frames.acquire(stream, after_seq, timeout)` 返回该来源的新帧、槽代次、连接代次、源序号、源时间、尺寸、格式、LUID 和必要的完成同步信息。`frames.release` 归还读取权，`frames.close` 销毁订阅。只读订阅不改变输入授权，不允许指定任意资源名、PID 或 HWND。
5. **同步与隔离。** 不向外部应用暴露预览双槽的事件或可写句柄。GPU 读者必须等写完成，交还时等 GPU 读操作完成，不能只靠 COM 引用或 CPU 回执。慢读者丢弃新发布，不让其阻塞呈现；异常退出、超时或撤权时隔离旧资源，无法确认完成的槽不得复用。按来源、权限域和代次隔离槽，限定并发、总字节数和待回收量；用尽时拒绝订阅而不是继续分配。共享读者需独立通知和完成计数，禁止消费同一个自动重置事件。
6. **CPU 交付。** 仅 `format=bgra8` 或 PNG 消费者存在时，在非呈现线程复用 staging，按 `RowPitch` 回读；同一源帧在同一权限域最多回读一次。使用受限、只读、有界共享映射，校验格式、行距、长度、首尾代次与序号，SDK 在归还槽前完成 BGRA 到 BGR 转换。MCP 传元数据，不传高频像素。跨适配器或格式不支持时报告错误，不自动切换图源。
7. **观测与输入分离。** `WindowCaptureGate` 保持每通道最多一个授权观测在途。无租约时，沿用窗口观察 → `acquire` 顺序，以新鲜窗口帧申请原连接租约。有租约后，只有持有者显式请求并成功交付的新窗口观察才推进其 `WindowFrames::record` 授权序号。用受控观测流标识关联持有者，不能只凭进程名或通道 ID 判定。后台连续生产、其他应用的预览与截图不得冲掉持有者的观察。沿用 `for_input`、epoch、帧龄、窗口绑定、当前连接和原始租约检查；窗口变化、断线、设备丢失、模式切换或停止时立即失效，按原目标释放，绝不广播。普通通道帧不能换取窗口授权。

## 内存和显存预算

1920×1080 BGRA8 一张约 7.91 MiB，仅按像素面积估算，不含对齐、驱动、DWM、解码器、切换峰值或游戏。预览 WGC 两槽、直呈两槽先保留。新增导出双槽约 15.82 MiB/源，独立窗口 WGC 两槽另约 15.82 MiB；这些有成本，不能把潜在节省当成净收益。无外部读者时新增导出槽、CPU 映射和窗口采集器的常驻数应为零。

- **优先：** `RdpD3DRenderer` 把设备初始化与旧 `CreateSwapChainForComposition` 拆开。直呈模式延迟创建旧双后缓冲，调整 `RestoreRdpSurface`、尺寸变化、全屏重绑和销毁逻辑。理论最多减少约 15.82 MiB/同尺寸渲染器。不在直传失败时恢复 RDP 像素。核查 `ycn_rdp.c` 裁剪前的 `s->frame` 快照，在无读者、无借用且同步安全时释放；不直接拆 GDI/GFX 初始化。
- **其次：** `CaptureTextureBgraLocked` 当前按次创建整帧 staging。预热只检查 16 点，评估小纹理采样；高频读回改成有界复用，空闲超时销毁。CPU 读者退出后不能让 GPU 读者继续承担回读成本。
- **最后：** `wgc_capture.rs` 的 `last_gpu_tex` 每次成功发布多复制一张，`gpu_direct_capture.rs` 在重绑时用 `reblit_last_gpu_to_shared` 解决静止桌面不出帧。先保留；验证能从受保护的最后已呈现帧换绑或按需保留后再尝试去掉，理论另省 7.91 MiB 和一次全帧 GPU 复制。缓存不得被当作新的窗口观察。不得为省空间把直呈双槽改成单槽。

## 验收与发布

- 所有编译和需要构建的测试只通过 GitHub Actions；提交、推送、构建、部署按各自授权执行。同步更新 `winui3/docs/window-mcp.md`、`winui3/docs/agent-protocol.md`、应用 SDK 示例及变更日志。
- 验证直连默认图源，包括旧 PNG、区域截图与两个外部应用同时读。注入旧代理、GDI/RDP 残帧、GPU 失效、窗口遮挡/切换、后台预览、慢消费者、越权、断线、停止、全屏换绑、分辨率变化。失败时不得获取替代来源或旧帧；普通连接模式回归不变。
- 双 1080p 固定相同画面、可见性与负载，分别测无订阅、仅 GPU、GPU+CPU、双读者、最后读者退出、反复开关 100 次和至少 10 分钟稳定运行。记录真实分配数、资源寿命、主控与代理私有提交/工作集、整卡及进程专用/共享指标，异常用 ETW/WPA 交叉核对。验收无无界增长、无读者无额外常驻池，预览不被读者阻塞。
- 静态和动态场景各预热 30 帧、采样 300 个不同源帧或记录静态无新帧超时。核对同源像素、颜色、客户区边界、帧龄、吞吐和丢帧。建议热路径请求到 BGR 的 P50 ≤ 33 ms、P95 ≤ 50 ms，错窗/过期帧交付为 0。目标未实测。只读验收后另行授权游戏控制验证，回滚需显式结束新会话，不得运行中自动换源。
