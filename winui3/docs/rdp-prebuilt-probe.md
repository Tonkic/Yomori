# 试跑：让 Yomori 使用锁定的公开 rdp-runtime Release

本试跑固定 Windows x64、桥接 ABI 1，以及 Yomori-core/rdp-runtime v0.1.0-rc.2 发布包。原 CI/发版路径和源码构建仍是默认；Prebuilt RDP client probe 只手动运行，既不部署，也不上传或发布程序。

## 两个 ZIP

- rdp-runtime-0.1.0-rc.2-win-x64.zip：下游构建用。包括 13 个 DLL，外加头文件、导入库、PDB、能力清单、依赖和许可记录。SHA-256：23283331df470fe7b1726982d000fc3cb6b554691642632e304e695535f5de1b。
- rdp-runtime-0.1.0-rc.2-corresponding-source.zip：审查、合规和重建用。包括实现源码、确切第三方压缩包、依赖/补丁、构建说明及实际 FFmpeg 配置；不要放进应用目录。SHA-256：bbcad51be32adbe0bba5ee97c47db08520d3e378d3c35bab8da881896319bdb3。

两份文件均在 https://github.com/Yomori-core/rdp-runtime/releases/tag/v0.1.0-rc.2 。

## 本地复跑

前提：在 Windows x64 的**干净源码目录**中运行（Yomori.RdpNative/build/Release 不得存在），使用 Python 3.12 和 .NET 8 或兼容 Windows App SDK 的更高 SDK。新建空的输出目录，别改已安装的 Yomori。

~~~powershell
python -B winui3/tools/stage_prebuilt_rdp.py stage --work 'D:/yomori-rc2-test/prebuilt'
dotnet build winui3/src/Yomori.App/Yomori.App.csproj -c Release -r win-x64 --self-contained false -p:Platform=x64 -o 'D:/yomori-rc2-test/app'
python -B winui3/tools/stage_prebuilt_rdp.py verify-app --work 'D:/yomori-rc2-test/prebuilt' --app 'D:/yomori-rc2-test/app'
dotnet run --project winui3/tests/RdpPrebuiltProbe/RdpPrebuiltProbe.csproj -c Release -- 'D:/yomori-rc2-test/app'
python -B winui3/tests/h264_decode_probe.py --dll 'D:/yomori-rc2-test/app/freerdp3.dll'
~~~

有本机受支持的 GPU 可另加 --hardware --backend both。该无会话探针只加载 DLL、检查 H.264 解码，不启动主界面、登录 RDP 或验证双账号并发。

试跑不回退到源码编译：缺包、摘要、ABI、来源或本地原生输入不匹配均退出；发布包验证用的脚本与 ABI 锁均固定 Git 提交和摘要。Git 文件 LF 与 Windows 构建 CRLF 的差异只允许在源和成品两份摘要都匹配时转换。WinUI 主程序继续使用原 RdpNativeInterop C# 接口和原应用目录布局。

如果试跑通过，将来可考虑给可复用主构建增加显式选择；在此之前，Release 安装包与现有安装保持原行为。

下载使用迁移后的官方 Yomori-core/rdp-runtime。rc.2 内嵌收据保留构建时的 AITNR/rdp-runtime 仓名；这个历史字段仍须与资产完全匹配。
