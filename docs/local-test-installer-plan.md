# 本地编译与试装包

状态：本地构建及离线验证完成，待用户试装。先交付安装程序，实测之后再决定是否推送。本轮不提交、不推送、不触发云端构建，不执行 Yomori 安装程序，不重启或部署代理。

## 规则与边界

修改 [AGENTS.md](../AGENTS.md) 的“编译与验证”：允许本地编译、运行测试、制作带本地标识的试装包；GitHub Actions 仍用于正式发布及远端验证。各次本地构建记录基线、工作区源码指纹、复用组件来源、包大小、版本和 SHA-256。不把本地结果写成 CI 结论。保留原有代理、提交及部署授权要求。

## 构建与核验

1. 从 `32d4427`、已确认的[本机显存改动](local-gpu-consumers-plan.md)和[代理时间复核修复](wgc-source-time-fix.md)复制独立源码快照到临时目录。仅使用实际需要的文件，排除本机账户、日志、缓存和旧构建输出。若其他任务已改变编译输入，重新确认差异。主控使用 `UpdateService` 识别的 `2.6.2-dev.local` 后缀，以源文件清单的 SHA-256 前 12 位区分本地包，不冒用远端构建编号。
2. 参照 [build.yml](../.github/workflows/build.yml)，用 .NET 执行 [AgentWindowChecks](../winui3/tests/AgentWindowChecks/Program.cs) 并构建 [Yomori.App](../winui3/src/Yomori.App/Yomori.App.csproj) 的 Release x64 自包含产物。从该快照重新编译 Rust 代理，运行窗口、输入、时间和协议回归。仅未修改的原生桥、看门狗和第三方依赖可复用已核验的 `dev.25` 归档。按需获取缺失的 NuGet 和打包工具，限制在临时目录。缺少可信依赖时停止，不用旧主控或旧代理改名交付。
3. 按 [打包脚本](../winui3/tools/package_release.py) 核对合并文件，使用 [installer.iss](../winui3/tools/installer.iss) 和独立 Inno Setup 工具目录制作安装 EXE。沿用原安装路径、用户配置保护、代理部署和管理员清单要求，不改系统安装设置。
4. 验收：回环权限及截图布局回归通过，主控版本及新能力字段正确，依赖齐全，安装程序具备管理员清单并通过大小、版本、SHA-256 校验。单独归档并交付用户。实机安装、重启、通道和 GPU 验证由用户执行或另行授权。

## 本地验证记录

`2.6.2-dev.local+local.28fa43232e5e` 使用 .NET 8.0.34 自包含运行时。主控、Rust 代理均为本次本地编译。通过 AgentWindowChecks、17 项 Rust 专项测试、原生依赖及调试符号校验。RX 9070 XT 上加载待打包程序集，用合成像素验证整帧、局部、单像素、非对齐宽度、缩放尺寸及 D3D11 读取，释放后槽预算归零。没有执行安装、跨会话游戏取帧或 NVIDIA 实机验证。
