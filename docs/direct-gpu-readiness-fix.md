# 修复直呈成功后 MCP 仍拒绝窗口取帧

状态：方案已确认。基线为 `Tonkic/Yomori` 的 `ci/direct-gpu-frames`，本地 `d168b2a`（`2.6.2-dev.24`）。本计划补充[显存取帧方案](window-gpu-frame-plan.md)，不变更对外协议。

## 现象和原因

现场主控 02:00:29 启动直传，02:00:30 唯一一次正常状态查询返回 `desktopState=settling`、`frames=0`、`adapterLuid=0`，02:00:31 已通过非黑首帧检查。随后同一通道的 OKWW 只读检查和单独窗口请求都收到“直连显存源未就绪或连接方式已更换”，没有派发游戏输入。

[代理采集](../winui3/agent-rs/src/gpu_direct_capture.rs)先等桌面稳定 800 ms，再初始化 WGC 并写入显卡标识。主控 [DirectGpuBridge](../winui3/src/Yomori.App/Services/DirectGpuBridge.cs) 在 `gpu_direct_start` 成功后延时 800 ms 调用 `PollStatusOnceAsync`，拿到零值时不更新 `PreferredAdapterLuid`；另一次查询仅在致命错误分支触发。预览成功并不刷新该字段。[FrameBridgeAsync](../winui3/src/Yomori.App/Services/YomoriMcpServer.Frames.cs) 拒绝零值，PNG、共享帧及依赖该检查的新输入均受影响。更改 OKWW 的采集模式、延时、令牌或按键设置不能补齐主控的标识。DXGI 裁剪查看器不具备窗口和输入租约校验，不作为替代路线。

## 范围和数据流

1. 仅改主控显存就绪检测及必要的测试与文档。保留原有启动诊断，不能把单次 800 ms 改为另一固定等待。`DirectGpuBridge.EnsureBoundOnUi` 在建立或更换绑定时记录本轮绑定标识、渲染适配器和代理连接，禁止复用旧轮次的就绪结果。
2. 当首次查询尚未取得有效标识时，以 `Tick` 观察到生产者在线和共享激活为补查条件，异步读取 `gpu_direct_status`。每个绑定最多一个在途请求，限制重试频率和总等待时间；取得有效值后停止，不在稳态逐帧发 RPC。首帧早于首次查询返回时也必须能恢复。不在 UI 线程等待网络，不持有桥锁跨越 `await`。
3. 只接受当前绑定、同一代理连接的有效响应。核对非零适配器标识与实际渲染适配器；断开、重新绑定、释放、致命错误或代次变化均使旧响应失效。空值、运行未就绪、超时和无效数据不得授予取帧权限；记录受限诊断。明确错卡时拒绝，不能用渲染器标识冒充代理上报值。保留 `FrameBridgeAsync`、`OpenFrameAsync` 中 `gpu_info` 的独立比对、时间及窗口检查。
4. 保持 [窗口租约](../winui3/docs/window-mcp.md)、[共享帧](../winui3/docs/shared-frames.md) 和释放路径不变。无桌面、RDP、旧帧、本机键鼠回退；不改 OKWW 配置、令牌、Rust 代理、游戏映射或其他会话。同步 `winui3/CHANGELOG.md` 的未发布 MCP 小节及受影响说明。

## 回归与交付

- 在 [AgentWindowChecks](../winui3/tests/AgentWindowChecks/Program.cs) 引用实际就绪判断逻辑，使用可控时钟和模拟状态，覆盖首次为零、随后就绪、响应乱序、过期绑定、销毁、并发重复触发、持续为零、超时、错误适配器、致命错误及就绪后无持续查询。保留现有窗口与输入回归。不得只测一份复制的判断逻辑。
- 在本机仅检查差异、静态语法和文档。按确认范围核对远端基线和暂存内容，只提交本次修复到 `Tonkic/Yomori` 的 `ci/direct-gpu-frames`，不推 `AITNR/Yomori`，不合并 main。通过 [CI](../.github/workflows/ci.yml) 的 `workflow_dispatch` 在 GitHub Actions 上执行[编译、测试和打包](../.github/workflows/build.yml)。核对远端 SHA、运行 `headSha`、测试结果、`app-package` 和测试版附件的版本、大小及 SHA-256，不以滚动标签推断代码版本。不发布正式版。
- 已获准构建后部署并验证。只在队列空闲时更新主控，保留配置和回退路径，不注销会话。仅验证 Gamer，先检查早期空标识和后续有效标识，再检查 OKWW 连续返回同一窗口 1920×1080 新帧且只读输入为零。按实际配置记录 PNG 或 BGRA，不把单一路径当作两种都通过。验证 F2、Esc 和原租约释放后再做每日与每周，分别核对 100/100 五档、6000/6000 六档。构建通过不等于实机验收。
