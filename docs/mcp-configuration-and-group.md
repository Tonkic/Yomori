# Yomori MCP：配置与双通道试用

地址以本机设置为准，默认是 `http://127.0.0.1:23100/mcp/`。先用 `initialize` 和 `tools/list` 核对服务。旧版没有配置工具与组动作时请停，不应改用全局 `yomori_tasks(start)`。

## 查询与编辑

两个固定工具，不因通道数增加而增长：

| 读 | 写 |
| --- | --- |
| `yomori_config({section:"settings"})` | `settings_update`：FPS 显示、事件行数、空闲工作集回收、连接模式、内嵌解码/渲染、音频、连接超时、GFX 和 AVC444 低色度。连接类改动需要离线，不自动重连；显存直传不接受软件渲染、关闭 GFX 或开启低色度。 |
| `yomori_config({section:"layout"})` | `layout_update`：模式、主画面通道 ID、槽位 ID 顺序、内嵌分隔比例。应用到现有多画面布局，不改输入保护或焦点。 |
| `yomori_config({section:"appearance"})` | `appearance_update`：主题、系统背景类型和不透明度；不接收图片文件路径。 |
| `yomori_config({section:"notifications"})` | `notifications_update`：本机的任务、通道、整轮完成通知；无远程通知、账号或收件人设置。 |
| `yomori_config({section:"channels"})`，或传 `channel_id` 读一条 | `channel_create` 建禁用的占位通道；`channel_update` 只改公开名称、启用状态、分辨率；`channel_remove` 只删无会话、无账户、无凭据、无任务引用且禁用的占位通道。 |
| `yomori_config({section:"tasks",channel_id:"<ID>"})`；另传 `task_id` 查详情 | 创建/改目录入口用原有 `yomori_script_task`；`task_update` 改禁用受管项名称与可用的启用状态；`task_reorder` 提交同通道全部、禁用且有稳定 ID 的受管项 ID 顺序；`task_remove` 删除无子任务的禁用受管项，不删文件。 |
| `yomori_config({section:"subtasks",channel_id:"<ID>",task_id:"<ID>"})` | `subtask_create/update/reorder/remove` 管理禁用父任务的子任务列表。新项未绑定且禁用；不传路径、参数或点击素材；重新启用或配置绑定仍走界面。 |

`yomori_config_edit` 必须带相应读取结果的 `expected_revision`；变动后先重读。删除和移动先不带 `confirmation` 预览，明确批准后仅重发相同请求并带回原凭证。列表默认 10，最多 50；使用同范围和页大小的 `nextCursor`。任务范围版本在主控重启后失效，不能视为永久 ID。配置版本与分页不是队列执行授权。令牌已配置时写操作需要有效 Bearer，始终需要启用 MCP 控制；忙碌、存在未决队列或 UI 脚本编辑未提交时拒绝。无任务 ID 的既有项目先人工处理，不会在只读调用中迁移。账户配置、真实通道移除及凭据由界面处理。通用命令、脚本注册路径、输入保护、账号与控制开关不开放。

`task_move` 传源的 `channel_id`、`task_id`、`expected_revision`，以及目标的 `target_channel_id`、`target_revision`。两条通道都必须是已配置且离线的本机会话，任务须是已有入口的禁用受管项，无子任务；目标不应已有同一项目、入口或 ID。移动后排在目标组最后的普通任务位置，必要时补一条不操作会话的默认收尾。已有收尾不改；保存失败则还原原归属和顺序。移动不验证另一个 Windows 帐户对入口的访问权限，启用前要在目标会话核对。子任务排序用 `subtask_ids`，且该父任务的子任务全部已停用。

## 两条通道（试验）

仍用显式启用并要求 Bearer 的 `yomori_conditional_queue`：

1. 用 `group_snapshot` 传 `scope_channels:["<A>","<B>"]`。要求两条已上线、能给出可靠终态且 Windows 会话 ID 不同的副会话，收尾必须 Keep，且当前无未决操作。只核对快照，不会自动连接或启动。首次可能初始化本机回执存储。
2. 在预览明确批准后，用 `group_start` 传 `operations`：原顺序下每项包括独立的 `operation_id`、`scope_channel`、两项共用的 `controller_id` 和 `contract`，以及该项的 `revision`、`finish_digest`、`tasks`。任务只传每项的 `task_id/channel_id/binding_digest`，不要传 `task_ref`。
3. 两项均通过才一次持久保留，然后复用现有并行执行器。两个通道的网络派发并非原子，必须分别读取回执确认实际发送和终态。复查用原 `controller_id/operation_id/run_id`；`cancel` 仅发到该运行绑定的代理代次和命令。重试时原样重发或单独查回执，不临时换操作号；无法确认派发时不自动重发。

单通道兼容接口仍如 [指定一条通道](mcp-scoped-queue-phase1.md)。组预览的能力上限是两条，不能用此版本验证八通道。该回执只证明脚本执行状态，不证明游戏目标完成。

## 没有开放的面板

真实通道接入与账号/凭据、Windows 管理、自启或电源、认证与输入安全、通用路径和任意命令不经此工具开放。已配置通道的销毁、任意任务导入导出、GUI 定位模板的绑定、全局快捷键管理及高影响收尾仍由人工入口处理。

## 环境预检、代理与标注素材

- 按指定通道调用 yomori_channel_agent(action:"check",channel_id:"<ID>")。分别查看远程桌面支持、目标会话、代理在线、安装包载荷一致性以及该通道的登录项状态；不读密码或凭据存储，不返回账户、主机地址、程序路径，不探测远程主机。credential_configured_hint 只是现有配置标记，不保证凭据有效。yomori_connect 检查失败时返回 MCP_AGENT_NOT_READY，不弹部署/修复窗口。
- yomori_channel_agent(action:"deploy") 需要控制权限和已配置的有效 Bearer。使用预检的 expected_revision，先预览，批准后重发并带上 confirmation。仅为一条未连接、代理未在线的现有本机通道，验证本产品随包载荷与已就位共享代理一致，再创建缺少的登录项。不会启动代理、覆盖同名登录项、替换全机代理副本或改 Windows 策略；副本未就位、不同版本、所有权不明等由应用界面处理。显示“已登记”不等于代理在线。
- yomori_config(section:"materials",limit:10) 分页列出 WinUI 已保存的单点标注素材 ID，不提供文件路径、窗口标题或坐标。yomori_config_edit(action:"subtask_bind") 传 channel_id、task_id、subtask_id、material_id、expected_revision，单独确认后绑定，不会启用。subtask_enable 不传 material_id，按当前受管绑定重新校验并独立确认。它们都要求 Bearer 和已停用的受管父任务，不能投递命令、创建素材、启动任务或点击窗口。
- MCP 没有通用 CMD / PowerShell 命令入口。目录脚本和受管任务依然用已有授权、预览、队列回执。若要补排障能力，优先增加明确的会话/代理版本/进程存活检查，不接受任意命令字符串。
