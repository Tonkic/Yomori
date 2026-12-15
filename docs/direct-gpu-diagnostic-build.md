# 显存直传诊断测试版：RTX 实机回传

这是定位首槽 `0x80070057` 的诊断版，不代表故障已修复。选择显存直传后照常连接，无需 Python、SID 或自建副会话探针。诊断版由 `Tonkic/Yomori:fix/direct-gpu-shared-texture` 的 Actions 构建；不创建 Release。普通构建默认不启用该诊断。

## 最短测试流程

1. 从这次 PR 对应成功的 GitHub Actions **app-package** 中下载并解压。可选择安装 EXE 或解压绿色 ZIP 后启动 `Yomori.exe`，两者选一个。不要混用两个包的主控与代理。退出旧主控后再启动，使用同一台 RTX 3060 Laptop 和同一个已授权的副会话。如果代理未更新，用 Yomori 已有的代理更新/部署入口，重新连接；不修改账户、代理权限或 ACL。
2. 选择显存直传并冷连接。看到首帧或错误后先保留日志。若第一次成功，再做另外两次冷连接；仍失败且错误一致时不必反复重试。两端都出现打开成功后才测试 mstscax 往返、切页和隐藏 60 秒恢复。记录是否真正有直传首帧，而不是普通内嵌画面。
3. 只回传这次的两个专用日志（不要发普通业务日志或诊断总包）：
   - 主控：在资源管理器地址栏输入 `%LOCALAPPDATA%\Yomori\diagnostics`，选择这次的 `direct-gpu-controller-*.log`。
   - Rust 代理：在资源管理器输入 `%ProgramData%\Yomori\logs`，选择主控 identity 行中 `agent_pid` 对应的 `direct-gpu-agent-*.log`。如果代理日志无法写到公共目录，检查**副会话用户**自己的 `%LOCALAPPDATA%\Yomori\logs`。
   - 告知 Windows 版本、GPU 驱动版本、首帧是否可见、是冷连接还是切换后复现。不需要账号、凭据、完整 SID、资源全名或用户目录。日志中的标识是每槽资源名的 SHA-256 截断值，不是资源名。

## 如何解读

- 主控 `identity=match` 表示当前连接代理上报的自身 EXE SHA-256 与**本主控随包代理**一致；`mismatch` 是不同，`unavailable` 是未能验证（可能是旧代理），不能当成匹配。诊断不自行更新、重启或阻断连接。主控也记录自己的 EXE 摘要；它和绿色包内的同名 EXE 可交叉核验。
- 主控 `self-open-end` 是同一进程、同一 D3D11 设备的按名字重开，不替代跨设备或跨会话验证。即使它失败，正常的产品路径仍继续并保留原错误处理。
- 主控 `publish-request` 是进入已存在的 RPC 路径，不等于另一端打开或出帧。用相同的 `resource`、`slot` 对齐两端记录；主控发布行给出代次。如果 `close-handle-end` 已成功完成且时间确实早于代理的 `open-start`，说明创建端已提前关闭该句柄；如果关闭发生在打开调用期间，只能判为重叠窗口，不能判定因果。若没有代理打开行，不能从缺日志断言早释。
- 两端以 UTC 和毫秒记录阶段，不输出完整对象名或账户身份。卡在槽 0 时，先比较创建和按名字重新打开结果、LUID、实际打开的访问掩码与 HRESULT，再判断是否需要更窄的真机对照。已存在的键鼠、IDR、后台解码和资源清理协议不变。

## 维护者对照（普通使用者不需要）

`winui3/tests/direct_gpu_presentation_probe.py` 的原模式保留。可用 `--profile product` 固定 1920×1080、设备标志、逐槽事件及产品 ACL，再用 `--same-session` 仅改变测试会话。确切参数见 `--help`。测试只用合成图块，不连接或采集游戏；没测过的 Windows 路径不能当作已验收。回溯计划见 [排障计划](direct-gpu-slot0-diagnosis.md)。
