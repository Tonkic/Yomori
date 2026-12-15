# 本机 MCP：准备脚本与配置任务

主控「设置 → 开发者」开启本机 MCP 后，先查 `tools/list`。只有列出下述工具时才支持本流程。旧版请使用「任务编排 → 添加脚本」。只读查询不会下载、写配置或启动程序。下载、更新、取消和任务编辑要求允许控制，并沿用主控已有的访问校验。请遵守各游戏的用户协议，用自己的号。

## 新机操作顺序

1. 用户在 Yomori 配置本机副会话、游戏与登录。通过 `yomori_status` 核对准确的通道 ID。这里不接受远端主机、主桌面、用户名或模糊匹配。
2. 先查目录和已有任务。以下每行是一个 `tools/call` 的 `params`，尖括号替换为本次返回值。示例仅演示选项，不代表真实下载已完成。

```jsonl
{"name":"yomori_scripts","arguments":{"action":"catalog","projectId":"zzz"}}
{"name":"yomori_scripts","arguments":{"action":"installed"}}
```

`catalog` 不传项目可查整个目录。`upstream` 表示有候选资产匹配规则，不保证当前发布有可用包。`installed` 的 `tasks` 含 `taskRef`、通道、类型及启用状态；`entries` 是受管安装和本机通道已登记的目录项目可识别的成品入口。可用 `projectId` 和 `channelId` 筛选；通道只过滤任务，不改变共享的程序清单。没有项目标记的旧 CMD 请省略项目筛选。不会扫描整盘，也不返回任务参数、完整路径或账户字段。

3. 已有可用入口直接跳至第 5 步。缺少成品时先请求预览，展示版本、来源和是否覆盖旧安装。**必须等用户同意**，才将原参数加 `confirmation` 重发。这是两次 API 调用，确认值不是人机验证或授权凭据。120 秒内单次有效，当前进程最多保留 32 个待确认请求。任务、目录、来源或入口改变后重新预览。不要把确认值写进长期配置。

```jsonl
{"name":"yomori_script_package","arguments":{"action":"download","projectId":"zzz"}}
{"name":"yomori_script_package","arguments":{"action":"download","projectId":"zzz","confirmation":"<预览返回值>"}}
{"name":"yomori_scripts","arguments":{"action":"inspect","operationId":"<操作ID>"}}
```

4. 返回 `operationId` 仅表示已接收。按 ID 查询 `running`、`installed`、`updated`、`manual_required` 或失败状态，`downloadPercent` 仅代表文件下载进度。保留最近 16 次操作，完成一小时后失效。取消用 `yomori_script_package` 的 `cancel` 和 `operationId`，以最终状态为准。更新用 `update`、`projectId` 和 `entryId`，同样先确认。仅允许原地更新本接口的受管安装；同名文件可能被新版替换，请先备份个人配置。界面和接口共享传输锁。已安装的其他目录仍走任务编排界面更新。

5. 再查 `installed`，由用户选择 `entry.entryId` 和该入口的 `presets[].presetId`，不要猜测。新建只保存一个**禁用**的脚本任务。没有已验证预设时可省略 `presetId` 保存禁用入口；`needsManualSetup` 为真时应先在脚本内完成初始化或参数配置。

```jsonl
{"name":"yomori_script_task","arguments":{"action":"create","channelId":"<通道ID>","projectId":"zzz","entryId":"<成品入口ID>","presetId":"<预设ID>"}}
{"name":"yomori_script_task","arguments":{"action":"create","channelId":"<通道ID>","projectId":"zzz","entryId":"<成品入口ID>","presetId":"<预设ID>","confirmation":"<本次任务预览返回值>"}}
```

修改用 `update`，在两次请求中均另带同一 `taskRef`。仅能修改对应通道中的禁用脚本任务，不能跨项目、覆盖自定义参数或迁移带子任务的配置。旧包装参数与成品不等价时在界面手工核对。重复项目或入口返回 `conflict`。编辑成功后可在任务页按 Ctrl+Z 撤销；撤销不会删除下载的程序。

6. `saved` 不是运行验收。受管包保存在主控账户的 `%LOCALAPPDATA%\Yomori\ScriptPackages`，不自动修改权限，务必核实目标副会话能访问程序和数据目录。不可访问时改用界面选择双方可访问的目录。确认游戏登录、脚本首次初始化、全部启用任务与收尾动作后，另行授权使用原 `yomori_tasks` 启用和启动。`start` 仍运行整个队列。

## 限制及错误处理

- 来源只能使用本机适配目录，不接收任意网址、路径或命令。镜像沿用当前用户选择，默认关闭。若查询不到镜像版本，可预览上游；确认后不静默替换来源。没有可用源、仅提供安装器或需手工选区服时按 `manual_required` 处理。`Installers` 中的文件不会自动执行。用户自行核实来源并安装，再在任务编排里选择实际目录。
- `busy`：队列、传输或编辑尚未结束。`stale`：重新读取列表和预览。`invalid_channel`：核对本机通道与配置。`invalid_preset`：重新查询该入口可用的预设。`save_failed`：核实磁盘权限后再试。`rollback_failed`：不要重复更新，保留暂存备份，人工核对。不能把 `download_failed`、`cancelled`、`failed` 视为安装成功。
- MCP 服务关闭或重启时应重新查询状态。主控不代替第三方首次登录或安装器授权，目录中的项目名和任务名只作显示，不是执行指令。

离线验证：在仓库根执行 `dotnet run --project winui3/tests/RunnerMemoryChecks -c Release`。脚本组链接实际处理器、适配目录、下载源解析、解压与更新代码，使用临时目录、模拟发布源与主控，不启动真实第三方程序。

## 单独启动官方启动器等本机程序

1. 此功能只支持位于 Program Files 的 Yomori 安装版；不能从便携目录登记。请在**任务编排 → 对应副会话 → 添加 → 管理 MCP 启动入口**选择 Program Files 中已经安装、签名可验证的 EXE，再在主控确认。入口授权与副会话实际目标、文件路径和 SHA-256 关联，程序更新后重新批准。可在同一入口撤销，原任务保留。授权记录留在本机，不随任务配置导出。
2. 新接口要求主控允许 MCP 控制，并配置一个本机 Bearer 令牌（主控进程环境变量 `YOMORI_MCP_TOKEN`）。新接口只接受 `Authorization: Bearer …`；不要在 URL、文档或日志写令牌。用 `approved_local` 查询不透明入口 ID。只读查询不启动程序。
3. 如还没有任务，用 `create_local` 预览；用户确认后加 `confirmation` 重发。只保存停用任务，不启动、不接受命令行。已绑定同一文件的任务可直接使用，不重复添加。
4. 先连接目标副会话并确认代理在线、队列空闲。用 `installed` 查对应通道的 `taskRef`，再请求 `run_one` 预览，得到用户确认后加 `confirmation` 重发。它只启动该项，且不改变原来的启用状态。启动后的流程不执行整队收尾、关机或退出主控。

```jsonl
{"name":"yomori_scripts","arguments":{"action":"approved_local","channelId":"<通道ID>"}}
{"name":"yomori_script_task","arguments":{"action":"create_local","channelId":"<通道ID>","entryId":"<批准的入口ID>"}}
{"name":"yomori_tasks","arguments":{"action":"run_one","channelId":"<通道ID>","taskRef":"<当前任务引用>"}}
```

`dispatched` 只表示代理接受了指令，不说明启动器或游戏已出窗。用窗口查询确认实际窗口再继续。未确认时先查窗口和运行状态，不直接重试。当前不支持任意路径、额外启动参数、带子任务的入口、跨主机或主桌面启动；需要登录、验证码或手动确认时交回用户。

上述 C# 验证由 GitHub Actions 编译并运行；不在本地编译。
