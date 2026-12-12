# 本机应用读取直连显存帧

适用于声明 `frameProtocol: direct_gpu_v1` 的主控源码。需配套的 Rust 会话代理，尚待云端构建和实机验证。使用自己的账号，并遵守游戏用户协议。

## 准备

在启动主控前通过环境变量 `YOMORI_MCP_TOKEN` 配置高强度随机令牌。启用本机 MCP，连接 `direct_gpu` 通道。客户端与主控须在同一 Windows 用户、同一主会话中运行。每次请求都用 `Authorization: Bearer <token>`，只连接本机回环地址。不接受仅通过 URL 传递的令牌。不要把令牌、流 ID、租约或资源名写入日志。

先查 `yomori_status`，核对确切通道 ID、模式和 `tokenRequired: true`。主控声明版本不代表显卡已就绪，须以 `open` 和新帧响应为准。不需要共享时直接使用[窗口 PNG](window-mcp.md)，不要求为 PNG 配置共享令牌。

如果首次状态查询时代理仍在初始化，主控会在显存生产者就绪后自动复查，核验成功后停止查询。预览显示画面不等于应用已经取得取帧权限。检查主控日志中的“显存源已核验”，再发起一次新的只读窗口检查。若启动期间一直未核验、显卡不匹配或连接已更换，请先检查对应通道的代理、显卡和连接状态，不要修改应用的点击延时、复用旧帧或切换到桌面采集。

## 调用示例

以下为 SDK 调用顺序。`call` 表示调用 MCP 工具并取成功结果的 `structuredContent`，`consume` 表示按下一节的约定读取并完成本机复制。只读示例不申请输入，也不保存图像。

```python
def read_one(call, consume, channel_id, process_exe):
    opened = call('yomori_frames', {'action': 'open', 'scope': 'window',
                  'channel_id': channel_id, 'process_exe': process_exe, 'format': 'bgra8'})
    stream = opened['stream']
    try:
        f = call('yomori_frames', {'action': 'acquire', 'stream': stream,
                 'after_seq': 0, 'timeout_ms': 3000})
        if any(f[k] != opened[k] for k in ('channelId', 'sessionGeneration', 'stream',
                                          'adapterLuid', 'width', 'height', 'format')):
            raise RuntimeError('source changed')
        if f['slotGeneration'] != stream or f['sourceSeq'] <= 0:
            raise RuntimeError('obsolete slot')
        pixels = consume(f)
        ack = call('yomori_frames', {'action': 'release', 'stream': stream,
                   'source_seq': f['sourceSeq']})
        if any(ack[k] != f[k] for k in ('stream', 'channelId', 'sourceSeq',
                                       'sessionGeneration', 'capturedAtMs')):
            raise RuntimeError('delivery not confirmed')
        return pixels
    finally:
        call('yomori_frames', {'action': 'close', 'stream': stream})
```

- `scope: channel` 读取副会话主显示器，不传 `process_exe`；`window` 需要唯一前台窗口的准确 `.exe` 文件名，不接受路径、PID、HWND 或自定义资源名。
- `acquire` 的 `after_seq` 首次为 0，后续传上次成功归还的 `sourceSeq`。该值是 WGC 时间刻度（100 纳秒），不要当成 Unix 时间。用 `capturedAtMs` 检查帧龄。每个流只能有一个未归还帧。`timeout_ms` 为 1–5000，默认 4000；代理等待新画面最多约 1200 毫秒。静止场景可能无新帧。
- 失败时丢弃结果，关闭原流。不要自动重试、切换通道或将上次画面当成新帧。若打开了多个读取流，分别维护各自的源序号和资源；不保证它们获得同一瞬间的帧。

## 读取资源

`resource` 是主控生成的 `Local\YomoriRead_` 加 32 位十六进制随机名。首次读取后固定名称、尺寸、代次和显卡。不得创建同名对象。归还前必须把需要保留的像素复制到应用自己的资源中。

- 默认 `d3d11`：在 `adapterLuid`（有符号十进制字符串）对应的硬件设备上，用 `ID3D11Device1::OpenSharedResourceByName` 以 `DXGI_SHARED_RESOURCE_READ` 打开 `ID3D11Texture2D`。验证 BGRA8 UNORM、原生宽高、单采样、单层。查询 `IDXGIKeyedMutex`，用有限超时 `AcquireSync(1, timeout)`，只接受 `S_OK`。完成 GPU 读取并提交后 `ReleaseSync(0)`，成功后再调用 `release`。超时或所有者异常时销毁本地引用、关闭流，不能仅靠 HTTP 归还。
- `bgra8`：用 `OpenFileMappingW(FILE_MAP_READ, ...)` 和 `MapViewOfFile` 只读映射 `length` 字节。`stride = width * 4`，`length = 16 + stride * height`。前后各 8 字节为小端有符号 `sourceSeq`，偏移 8 起为从上到下的 BGRA 行。核对首序号，复制或转换像素，再核对尾序号和首序号；两者均须匹配元数据。解除映射并关闭句柄后归还。不要保留指向共享区的数组视图。

## 窗口控制与预算

默认只读。需要控制时在 `open` 指定 `scope: window` 和 `for_input: true`，主控必须允许控制。首次成功 `release` 后，使用其 `windowBinding`、`sessionGeneration` 和 `frameSeq` 单独申请窗口租约。后续观察沿用同一流。`sourceSeq` 不授予输入权限。结束时先用原租约释放键鼠并关闭租约，再关闭流；关闭流不代替释放输入。

主控最多同时分配 8 个流或一次性 PNG 请求，像素缓冲区合计上限 256 MiB。1920×1080 下每个 D3D11 流的两张纹理约 15.82 MiB；BGRA 流的写入纹理、读回暂存和共享映射约 23.73 MiB。预算不包含 WGC 帧池、驱动、应用副本或 PNG 编码。没有读请求时不额外复制。窗口采集器空闲约 3 秒释放，未归还帧 5 秒、空闲流 30 秒失效，主控每秒清理。外部进程仍持有的旧资源无法强制收回，不再写入或向其他订阅复用。
