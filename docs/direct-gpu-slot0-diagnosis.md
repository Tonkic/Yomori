# Yomori 显存直传首槽打开失败：复现与修复计划

## 范围和证据

- 基线：`Tonkic/Yomori:test/continuous-rdp-decode` → `6f96e5fd15546269c548799c0fa3f226f648d3e5`，远端分支已核对。[原构建](https://github.com/Tonkic/Yomori/actions/runs/49495126332) 的 `app-package`（[产物 16860787329](https://github.com/Tonkic/Yomori/actions/runs/49495126332/artifacts/16860787329)）元数据显示该 SHA、141588955 字节，归档 SHA-256 为 `8dc90f1fbb55472acbc86d351eca0a5f56f32b108903c93d77d5fa40bc966031`。**这是外层 CI ZIP 的摘要，不是安装 EXE 或代理的摘要。**
- 状态：Linux 静态检查、Git 差异核对、探针语法及 `--help` 验证。当前没有可连接的同机双 Windows 会话。未运行 D3D11、未确认根因、未修改产品、未构建新包。当前消息只有内嵌交接和脱敏日志摘录，未收到单独的 `logs.7z`；以下现象来自摘录，不是对原始日志的独立复核。
- 按摘录，代次 1、2、3 都在第 0 张纹理、首帧之前返回 `E_INVALIDARG`；两端报告相同的 RTX 3060 LUID。代理的启动应答不保证纹理已打开或已出帧。不要只靠版本号 `3.2.10` 对安装包做归因。
- 不改普通内嵌的 `75e068e` 输入事件、`b7f6b11` 的 IDR 超时和 90 帧兜底、`d387ed3` 的后台连续解码。保持直传零解码、现有 ACL、明确报错；不静默回退，不扩大授权，不安装/发布/合并。

## 源码核对与优先顺序

| 检查点 | 已核对事实 | 真机要验证的区别 |
|---|---|---|
| `DirectGpuPresentation.cs:64–84`、`RdpD3DRenderer.cs:665–685` | 两个 BGRA8 默认纹理，单层单采样，绑定 SRV 和 RTV。使用 `Shared \| SharedNTHandle`，每槽各持有一枚命名句柄；创建端请求 `0x80000001`。 | [CreateSharedHandle 文档](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiresource1-createsharedhandle) 描述 NT Handle + Keyed Mutex 路径，而直呈的同步依靠槽事件、GPU 完成和 Composition buffer 退役。[Composition Swapchain 官方示例](https://learn.microsoft.com/en-us/windows/win32/comp_swapchain/comp-swapchain-examples) 本身使用 `SHARED | SHARED_NTHANDLE`；通用文档与直呈示例的上下文不同，不能据此直接把产品改成 Keyed Mutex。 |
| `wgc_capture.rs:1140–1201` | 先 QI Device1；带 NUL 的 UTF‑16 名称、读取/写入权限、Texture2D IID、调用槽 49；第 0 槽纹理打开在任何槽事件访问之前。 | 探针也走手写槽 49 和同类 IID，成功不是独立的 ABI 校验；失败时再与 Windows SDK 官方绑定做对照。不要把随后未执行的 OpenEvent 或显示提交当作本次错误来源。 |
| `RdpD3DRenderer.TryCreateDirectPresentation/ReleaseSharedTextureLocked`、`DirectGpuBridge.cs:466–545`、Rust `gpu_direct_capture.rs:1265/1480` | 主控先构建两槽，再发布带 LUID 和代次的目标；对象存活期间持有句柄，重建先释放旧直呈；代理可在异步首槽挂载前返回启动应答。 | 正常代码顺序不是实际句柄存活的证明。只有产品失败时，重点对齐创建、发送、代理接收/打开和主控释放时刻，查 UI 重建或旧代失效。 |
| `DirectGpuControlBlock.TryCreateSecurityDescriptorForSid`、现有探针 | `Global\\` 名称不等于放开 ACL。正式路径仅授权 SYSTEM / Administrators / 目标 SID（GR/GW）。探针跨会话用目标 SID 的 GA，另有 OW/SYSTEM；默认同会话用默认描述符。同会话模式还使用 `Local\`，跨会话模式才使用 `Global\`。探针 128×128、设备旗标 `0x29`，产品主控和代理都是 BGRA `0x20`；两者打开掩码和纹理共享 flags 相同。 | 两个探针都成功也不能排除正式 ACL、尺寸/设备、时序或部署不一致。对照必须一次只改一项，不得扩大生产 ACL。 |

[Microsoft SDK 的 Presentation 接口](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/Presentation.h) 与主控所用的工厂、管理器及缓冲相关槽号一致。Composition 示例强调工厂设备的线程优化标志，产品与探针确实不同，但本例已走到随后代理的 open，故它只能作为变量，不能当作这三次打开失败的结论。

`git diff 75e068e..6f96e5f` 在此范围只改变普通内嵌相关的 RDP client/view、CHANGELOG 和 CI，纹理的创建和打开实现未改。它不能排除 UI 触发时序。没有证据把 `6621f47`、`c40bf68`、NVIDIA 驱动或任一共享标志认作根因。

## 现在就可运行：无需重新安装 Yomori 或编译

1. 在 RTX 3060 Laptop 上，将包内原样 Python 探针放在**两个已授权用户都能读取**的目录，使用本机已有的 Windows Python 3（仅标准库）。保留原工作配置，不操作游戏，不切换生产 ACL。两个 Windows 桌面会话保持登录，探针的主控会话窗口应可见，不要遮住彩色测试块或锁屏。跨会话切换可能影响取屏像素，请把像素采样超时与句柄打开错误分开记录。
2. 首先核验实际二进制：在本机的任务管理器「详细信息 → 打开文件所在的位置」确认运行的 Rust 代理实例和路径（或按已知代理 PID 查看 `Get-Process -Id <PID>` 的 `Path`）。用 `Get-FileHash -Algorithm SHA256 -LiteralPath '实际运行的代理完整路径'` 和 `Get-FileHash -Algorithm SHA256 -LiteralPath '从已核实的同一包取出的代理路径'` 比对。绿色目录中的原件路径是 `agent-rust\Yomori.Agent.exe`。主控也做同样比对并记录产品版本。若不一致，先保留结果，不覆盖或重装。
3. **同会话双进程**（主控会话 PowerShell；若没有 `py`，将 `py -3` 替换为该会话已有的 `python.exe`）：

   ~~~powershell
   py -3 .\direct_gpu_presentation_probe.py --help
   py -3 .\direct_gpu_presentation_probe.py --adapter 0 2>&1 | Tee-Object .\same-session.txt
   ~~~

   首行显示 session、适配器名称和 LUID。混合显卡机器上，若默认不是产品日志的 LUID，用 `--adapter 1`（按实际 DXGI 索引继续选），记录最终一致的索引。写端由脚本拉起并按 LUID 匹配，不按副会话索引猜测。正常为三个纯色帧及前一缓冲退役。若失败，保留**第一个失败函数和 HRESULT**，不用反复重试。
4. **跨会话**（将下方占位符只在本机替换；不要把实际 SID 发回来）。在目标副会话用 `whoami /user` 私下查看该用户 SID，确认不是主控用户的 SID。准备好两个终端再启动：

   ~~~powershell
   py -3 .\direct_gpu_presentation_probe.py --adapter <主控匹配的索引> --writer-sid '<仅本机的副会话SID>' --writer-timeout 180 2>&1 | Tee-Object .\reader.txt
   ~~~

   在目标副会话执行主控打印的整条 `--luid … --write …` 命令。它含主控进程的 Python/脚本路径：如果副会话无法访问这些路径，**仅换成副会话已有的 Python 和同一份脚本的位置**，保留 LUID 与资源名。打印命令针对 cmd.exe；在 PowerShell 中，若程序路径以引号开头，需在前面加 `& `。单独保存写端结果。不要提交 shell 历史。主控超时或遮挡时优先看写端实际失败阶段；区分打开槽、打开槽事件、写入、呈现和像素校验。
5. 回传下方一张表即可。用 `主控路径确认：匹配/不匹配`，不要发送路径中含用户名的部分。如果可以补充原始日志，只提供三次失败附近约 20 行、去掉账号、凭据、完整 SID、绝对用户目录、通道私有名字及资源名前缀。保留代次、槽号、会话 ID、HRESULT 和相对时序。

   ~~~text
   系统版本 / GPU 驱动版本：
   主控与代理：版本、实际/包内 SHA-256（或相等/不等）、会话 ID、两端 LUID：
   同会话：两个进程 LUID；退出结果；第一处失败函数/槽/HRESULT 或 3 帧通过：
   跨会话：两个进程 LUID；退出结果；第一处失败函数/槽/HRESULT 或 3 帧通过：
   产品：最近可确认直传成功 SHA（没有则填未知）；75e068e 和 6f96e5f 的同机场景对比（仅在已有已核实的包时）：
   ~~~

## 按结果实施最小修改（待计划确认和真机证据）

- **同会话即在打开失败**：先确认两槽创建成功，使用官方绑定核对 Device1 的方法和 IID；之后在单独的探针、同 adapter、同访问权限中逐项比对尺寸、创建旗标和共享描述。只测试打开时不要使用不配套的 mutex 同步去写帧。
- **同会话通过、跨会话失败**：先校验会话、LUID、目标 SID 所属身份；同会话通过、跨会话失败本身不能定位到「会话」，因为原探针也改变了命名空间和 ACL。第二轮以生产参数为准、固定 `Global\` 和受限描述符，确认创建端句柄持续存活，然后比较同一进程第二个 D3D11 设备、同会话另一个进程和目标会话进程。记录每次是否已调用 AddBufferFromResource。只有必要时，按明确授权用同一资源的诊断句柄调用 OpenSharedResource1 对照命名打开；不改变产品的授权和传输协议。
- **两种探针均通过而产品失败**：首先核验部署哈希，再加有界、脱敏的产品诊断。计划在构造函数每槽记录 `create_texture / create_handle`，在 Bridge 记录 `publish`，在 Rust 记录 `open_begin / open_end`，释放时记录 `close`。现有写入超时恢复依赖此前已有呈现帧，不能解释或修复首次挂载失败。同一次复现以代次、槽号和一致计算的名称摘要关联，同步标记 UTC 与各进程单调时间，含尺寸/标志/访问掩码/LUID/HRESULT/设备移除原因；保留已知的超时上限，不暴露资源全名、句柄值、SID 或账号。只有证据显示异常才修改行为。
- **修复验收**：有修改后更新测试版 CHANGELOG；按仓库要求经 GitHub Actions 编译，不本地编译。真机同一台 RTX 3060 连续三次冷连接，两个槽均成功打开且有真实首帧；mstscax 往返、快速换页、隐藏 60 秒恢复和重连均刷新，排除回退，检查旧代资源及句柄/显存趋势。普通内嵌键鼠、IDR、90 帧兜底和后台连续解码须分别回归。报告静态差异、云端运行号、`app-package` 的实际 EXE 及摘要、探针和实机结果；未执行的逐项标出。
