# MCP 窗口取帧与输入

## 安装时授权

仅全新安装提供「允许本机 AI 助手协助配置 Yomori」，默认不勾选。勾选会同时开启本机 MCP 和控制权限，其他本机应用也可能查看画面、发送输入和管理任务。仅需观察时不要勾选，请在「设置 → 开发者」手动选择只读。安装不会启动任务。

安装器只新建配置，不覆盖已有或损坏的配置。启动主控后核对回环地址（默认 `127.0.0.1:23100`）和 `yomori_status.controlAllowed`。环境变量限制、端口占用仍可能阻止监听。可随时在开发者设置关闭。

静默安装默认不授权。仅当外层安装向导已向用户说明上述权限并取得主动勾选时，才可传 `/ALLOWAIMCP=1`。交互安装忽略此参数。静默退出码 `21` 表示安装完成但请求的授权未保存（例如检测到已有安装），不要自动重试或改写配置。

`yomori_window_screenshot` 截取指定通道前台窗口的客户区，按原生像素返回 PNG。它不改变焦点、不发送输入，也不启动或重连代理。普通模式需要 `window_capture_v1`。选择 `direct_gpu` 后，通道和窗口截图均要求配套的显存代理；未就绪、无新帧或旧代理不支持时直接报错。连续读取可使用[本机共享帧接口](shared-frames.md)。

AI 只需查看通道内的局部时，用 `yomori_screenshot`，例如 `{"channel":"<通道 ID>","xywh":[100,200,320,180]}`。在新版显存直连模式下，主控在 GPU 上裁剪，只读回该区域，随后按需缩放并编码 PNG。`frameSize` 表示原始尺寸，`xywh` 使用原图坐标。`max_width` 单独使用不会减少整帧读回量。通道截图不能取得窗口输入租约。窗口授权仍使用原生完整客户区。

本机 MCP 默认免令牌，但不会自动允许控制。只启用需要的权限。已设置 `YOMORI_MCP_TOKEN` 时，控制和帧订阅请发送 `Authorization: Bearer <token>`；原有只读 PNG 接口的权限不变。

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
| `frameSeq`、`capturedAtMs` | 观察序号与 Unix 毫秒时间。直连用 WGC 源时间；只读帧和可用于输入的观察序号不能混用。 |

工具在取帧前、读取帧时和返回前核对窗口。如果目标无法唯一确认、不在前台、最小化，或核验发现连接、窗口身份或客户区变化，工具返回错误。只有 WGC 帧尺寸与已核验的窗口边界匹配时才裁出客户区。不支持的显示模式、捕获超时或 PNG 超过协议上限也会报错，不返回桌面或缓存画面。

`yomori_input` 仍是通道级接口，不接受这份绑定。不要用窗口 PNG 的客户区坐标直接调用通道级输入。

## 按下后根据画面决定何时松开

在主控启用 MCP 的控制模式，并更新主控及会话代理以支持 `window_input_v1`。所有 `yomori_window_input` 调用都传同一个实际 `channel_id` 和截图中的 `sessionGeneration`（参数 `session_generation`）。不要根据通道名或新连接重试旧动作。

1. 调用 `yomori_window_screenshot`。用返回的 `windowBinding` 和 `frameSeq`（参数 `window_binding`、`frame_seq`）调用 `action: "acquire"`。从成功结果读取 `leaseId` 和 `leaseMs`。
2. 传 `lease_id`、最新窗口绑定和帧序号，调用 `key_down` 或 `mouse_down`。键盘每次只接收一个 `key`，或一个 `scancode`（1–255，可加 `extended`）。鼠标按下传 `button`（`left`、`right` 或 `middle`）和客户区坐标 `x`、`y`。
3. 需要时继续截取同一窗口。直连 PNG 租约持有者须在后续截图中附带 `lease_id` 才能更新输入观察；其他截图只供读取。共享流则必须继续用申请租约前的同一控制流。`move` 和 `wheel` 使用最新帧及客户区坐标；`wheel` 另传 `delta`（-24 至 24 的非零格数）。拖动依次调用 `mouse_down`、`move`、`mouse_up`。只接受最近一次成功观察，且帧龄必须小于 5 秒。
4. 调用 `key_up` 或 `mouse_up`，传原 `lease_id` 与要松开的键或鼠标键，不传新坐标，也不必先截图。结束时调用 `close` 清理并归还租约。

租约自 `acquire` 起有效 5 秒，普通输入不会续期；需持续更久时，在到期前用同一 `lease_id` 和最新窗口帧调用 `renew`。应串行派发输入；只读观察不占用输入。租约阻止同一代理的旧 MCP 输入；已运行的代理任务会拒绝新租约，启动新的代理任务前会先清理已有租约。不要并行使用 RDP 手控、另一控制器或其他非 MCP 输入。Windows 会话内输入在派发前检查窗口与落点，不能锁住操作系统焦点，也不能以回执代替游戏内结果。

超时、代理断开、持键期间目标失效或调用 `close` 时，代理尝试释放这份租约记录的键鼠。紧急情况下调用 `action: "stop"`，只传目标通道 ID 和原连接代次，不传租约 ID 或帧。它不会停止任务队列或清理其他通道。发生超时、断开或释放未确认时，不要重发按下；等待原连接清理或租约到期，重新观察后再决定是否恢复。不能确认释放时，代理会继续尝试，不接受新输入。

代理调用失败时，错误结果的 `structuredContent.delivery` 为 `rejected` 或 `uncertain`。`cleanupConfirmed` 为 `true` 时表示原代理确认该租约已清理；`false` 表示未确认；省略或 `null` 表示没有单独的清理确认。即使已确认清理，也不要把该错误当作游戏已执行或未执行的证明。
