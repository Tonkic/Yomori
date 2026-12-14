# 通过本机 AI 管理 Yomori

## 连接日常端点

在「设置 → 开发者」打开本机 MCP，然后点「复制日常地址」。默认是 `http://127.0.0.1:23100/mcp/daily/`。日常端点只列出 9 个工具：状态、连接、队列控制、紧急停止、脚本目录/包/预设，以及应用偏好和任务编排。不需要同时连接原地址。截图、窗口输入与帧流继续使用 `http://127.0.0.1:23100/mcp/`，旧端点的工具列表不变。

要修改偏好或编排，启动主控前为该进程配置 `YOMORI_MCP_TOKEN`，在本机 MCP 客户端使用同一值作为 Bearer 凭据。不要把令牌放进聊天、工具参数或 URL。之后在「设置 → 开发者」开启「允许控制」，再按需要勾选「修改偏好」或「编辑编排」。两项新增写权限默认关闭，并可分别撤销。原有脚本包操作与启停队列仍沿用各自的权限和确认流程。

## 改偏好与编排

以下每行是一次 `tools/call` 的 `params`。将尖括号替换为本次工具的实际返回值。

```jsonl
{"name":"yomori_settings","arguments":{"action":"list","key":"theme"}}
{"name":"yomori_settings","arguments":{"action":"get","key":"theme"}}
{"name":"yomori_settings","arguments":{"action":"set","revision":"<修订号>","changes":{"theme":"dark"}}}
{"name":"yomori_task_plan","arguments":{"action":"list","channelId":"<通道ID>"}}
{"name":"yomori_task_plan","arguments":{"action":"move","channelId":"<通道ID>","revision":"<修订号>","taskRef":"<任务引用>","anchorRef":"<锚点任务引用>","position":"before"}}
```

- 偏好用 `list` 获取支持的键和取值，用 `get` 读当前值。可以一次提交多个设置。有一个值不合法就拒绝整批。自动下载更新模式仅能在界面开启。
- 编排按精确通道 ID 操作。列表默认返回前 30 项，可用 `nextOffset` 继续读取；子任务默认只显示数量，确需查看或开关时传 `includeSubtasks: true`，并使用 `subtaskRef`。不能移动或开关收尾任务。
- `enable`、`disable` 需要 `taskRef`；`subtask_enable`、`subtask_disable` 另需 `subtaskRef`。`undo` 可撤销仍处于当前撤销历史顶端的最近一次 MCP 编排改动，界面也可用 Ctrl+Z。编排本身不启动队列。
- 遇到 `stale` 重新读取设置或编排；遇到 `busy` 等待任务、脚本传输或未提交编辑结束；`save_failed` 表示未成功保存。
- 精简状态只列必要的通道与运行信息，不返回用户名、原始日志或帧参数。当前版本不支持通过该端点增删子任务、跨通道移动、编改通道配置或直接操作系统设置。受管脚本仍走[脚本目录与预设](mcp-scripts.md)。

## 开发验证

运行 `dotnet run --project winui3/tests/RunnerMemoryChecks -c Release`，验证权限、设置原子写入、旧修订拒绝、通道内重排、分页和撤销。完整 WinUI 验收还需 Windows：分别配置两个 MCP 客户端，核对 `tools/list` 兼容性、开关的即时效果、保存后的 UI 回显与重启后的持久化。
