# MCP 窗口取帧

`yomori_window_screenshot` 截取指定通道前台窗口的客户区，按原生像素返回 PNG。它不改变焦点、不发送输入，也不启动或重连代理。此工具需要支持 `window_capture_v1` 的主控和 Rust 会话代理；旧代理仍可使用 `yomori_screenshot` 截取通道桌面。

## 截取前台窗口

1. 在主控的「设置 → 开发者」启用 MCP。只读模式即可。客户端连接设置中显示的本机回环地址。
2. 确认目标通道的会话代理已在线，并把目标应用置于该会话的前台。用 `yomori_status` 获取通道 `id`。
3. 调用 `yomori_window_screenshot`，传入确切 ID 和带 `.exe` 的可执行文件名。不传通道名、用户名、文件路径、PID 或 HWND。例如：

   ```json
   {"channel_id":"<通道 ID>","process_exe":"Client-Win64-Shipping.exe"}
   ```

成功时，`content` 包含 `image/png` 图像和元数据文本。`structuredContent` 提供同一份元数据：

| 字段 | 含义 |
| --- | --- |
| `channelId`、`channelName` | 本次取帧的通道。 |
| `sessionGeneration` | 当前代理连接的代次；代理重连后变化。 |
| `windowBinding` | 该连接内的窗口不透明标识。它不是 HWND，也不授予输入权限。 |
| `width`、`height` | 输出客户区的物理像素尺寸，不缩放。 |
| `frameSeq`、`capturedAtMs` | 连接内递增的窗口帧序号、代理读到该帧时的 Unix 毫秒时间。 |

工具在取帧前、读取帧时和返回前核对窗口。如果目标无法唯一确认、不在前台、最小化，或核验发现连接、窗口身份或客户区变化，工具返回错误。只有 WGC 帧尺寸与已核验的窗口边界匹配时才裁出客户区。不支持的显示模式、捕获超时或 PNG 超过协议上限也会报错，不返回桌面或缓存画面。

`yomori_input` 仍是通道级接口，不接受这份绑定。不要用窗口 PNG 的客户区坐标直接调用通道级输入。
