# 本机 MCP 免令牌与通用显存取帧优化

状态：已确认，首批源码已接入，待云端编译及实机验收。以 `ci/direct-gpu-frames` 的 `32d4427` 为源码基线，保留[显卡就绪修复](direct-gpu-readiness-fix.md)。此前实测的安装版 `dev.24` 对应 `d168b2a`，不能当作本轮实现。本文补充[首轮取帧方案](window-gpu-frame-plan.md)。

## 目标与范围

让本机 AI、非 Python 脚本、Python 自动化程序和支持 D3D11 的应用使用同一套通道或窗口采集服务。默认无需配置 MCP Bearer 令牌；避免整帧经过 CPU 共享映射。保留旧工具和用户显式配置的保护，避免把硬件纹理句柄交给不能访问本机显卡的模型。首批不修改第三方 OKWW 识别引擎、游戏配置、FreeRDP 或代理输入协议。

## 本机访问和能力发现

- [YomoriMcpServer.cs](../winui3/src/Yomori.App/Services/YomoriMcpServer.cs)：在 `HandleHttpAsync` 入口统一检查实际远端和本地端点均为回环、Host 为受支持的回环名称及监听端口，拒绝带 Origin 的浏览器请求。不只依赖 `IsLocal`、Host 或转发头。监听仅限现有回环前缀，默认仍关闭。回环 HTTP 不证明调用者是某个 Windows 用户；开启免令牌控制后本机其他可访问此端口的进程也可能调用控制接口。不能接受此信任边界时用只读模式、显式令牌或关闭 MCP。
- `DispatchToolAsync`：无 `YOMORI_MCP_TOKEN` 时帧订阅和已有本机控制均不要求令牌，不构造校验用字节数组。有显式令牌时保持现有控制验证，帧接口仍要求正确 Bearer，不允许查询串替代。保留 `McpAllowControl`、流归还、租约、停止与撤销检查；流 ID、窗口绑定和代次不是 MCP 密码，不能删。纹理继续只读并受主会话用户 ACL 限制。不要把节省鉴权开销当作内存或延迟优化的主要来源。
- `yomori_status` 保留 `frameProtocol` 和 `tokenRequired`，增加明确的帧访问策略和交付格式能力；新客户端不能凭旧 `dev.24` 的 `tokenRequired:false` 推断支持免令牌订阅。旧版不支持时在开流前说明，绝不失败后静默换源。

## 通用图像路径

1. **原生脚本与 GPU 应用。** [FramesAsync](../winui3/src/Yomori.App/Services/YomoriMcpServer.Frames.cs) 沿用 `open → acquire → release → close`，默认 `d3d11`，支持 `scope=channel` 和指定 `window`。保留显式 `bgra8` 供已有 CPU 应用使用，不在新路径自动选择它。GPU 订阅只用独立写入纹理和只读交付纹理；禁止创建像素映射或 staging。控制块仍用于同步，不存图像。按来源、LUID、代次、尺寸和当前连接校验，不复用预览槽。适配器选择只按硬件能力和 LUID，不依赖 CUDA、厂商 ID、主显卡顺序或 WARP。
2. **AI 观察与旧脚本。** [DirectFrameSlot](../winui3/src/Yomori.App/Services/DirectFrameSlot.cs) 和 `CapturePngAsync` 在分配前校验 `xywh`，使用防溢出的源边界验证。保留原生大小的 GPU 写槽，只按实际区域分配读回纹理。用 `CopySubresourceRegion` 在 GPU 上裁剪后 `Map`，按 `RowPitch` 编码，移除整帧回读后的二次裁剪。全图请求仍按需读回，缩放在裁剪后进行。保留 `frameSize`、坐标、比例和源时间，窗口授权图保持原生完整客户区。示例：1080p 请求 320×180 时，读回像素从 8,294,400 字节降到 230,400 字节；不代表进程内存按同等比例减少。
3. **可复用的脚本客户端。** 在 SaveMyLiver 的 `src/savemyliver/backends/yomori/` 提供独立于 OKWW 的 Python 只读纹理消费入口和示例，复用现有 MCP 调用与校验。支持通道、指定窗口、按次回调和多帧复用，不强制依赖 NumPy、CUDA 或第三方游戏。按 LUID 打开硬件 D3D11 设备，`OpenSharedResourceByName` 只读打开并核对 BGRA8、尺寸、单层、单采样。持有 `AcquireSync(1)` 后才能使用纹理，限时等待且只接受 S_OK，提交 GPU 操作后 `ReleaseSync(0)`，再由 MCP 确认归还。不要将借用的资源交给模型、日志或保存到下一帧。脚本仅需像素时支持按区域读回，由应用显式选择。同步检查 SaveMyLiver 的观察和 OKWW 格式协商，不因免令牌误启用 CPU 共享内存。
4. **后续扩展。** 全图 GPU 缩放、色彩统计、模板匹配和 OCR 预处理依据本轮测试再单独规划；不在首批宣称 Python 现有 NumPy 识别已零回读。不调整普通连接模式，不操作游戏或改动正在运行的主控。

## 失败、回收及验收

- 对窗口、通道、权限、代次、时间、显卡或格式变化拒绝交付；不回退到桌面、GDI、FreeRDP、其他显卡、旧帧或其他通道。保持现有 8 路、256 MiB 像素预算，按实际输入和输出尺寸计算。异常、取消、超时或设备丢失时释放本地资源并关闭原流，不能用 HTTP 成功替代 GPU 同步。普通只读流和 AI 图像不得获得窗口输入授权。
- [AgentWindowChecks](../winui3/tests/AgentWindowChecks/Program.cs) 覆盖回环/远端、错误 Host、Origin、显式与空令牌、只读和控制；覆盖 ROI 越界、整数溢出、边缘像素、全帧、缩放、读回预算。Python 回归覆盖能力协商、旧主控、错卡、错窗、帧龄、异常清理、归还顺序与按需回读。同步 README、[共享帧](../winui3/docs/shared-frames.md)、[窗口 MCP](../winui3/docs/window-mcp.md)、相关示例及更新日志。
- 本机只做源码、文档、Python 和无需编译的既有产物测试。Yomori 构建及需要编译的回归仅走 GitHub Actions。AMD、NVIDIA 分别验证硬件打开、同步、同源 ROI 逐像素一致、100 次开关和双通道 10 分钟趋势。记录 P50/P95、主控和客户端私有提交、工作集、专用及共享显存、资源释放。未测平台标注未验证。提交、推送、云端构建、安装、重启及实机控制另按授权执行。
