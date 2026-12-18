# 受控队列：指定一条通道

- 沿用 fork 现有的 `yomori_conditional_queue`、操作日志与代理终态，不新增一套队列或 Agent 输入路径。
- `snapshot(scope_channel="…")` 和 `start(scope_channel="…")` 使用同一个唯一、大小写精确的已配置 ID。只包含该通道启用的任务和收尾，禁止退回本地或全局执行。按现有 RDP 规划与专用代理身份核验，有歧义、顺序或代理代次变化就不派发。旧调用不带 scope，延续原契约。
- `receipt` 仍按主控 ID、操作 ID 返回持久回执；`cancel` 不走全局停止，只联系该运行绑定的连接和指令。区分报告状态与游戏完成。
- 保留原有本机监听、Bearer、显式控制和试验开关；保留原 UU、全局收尾的拒绝条件。此版只跑一条通道；并行仍需每通道独立持久回执后再另行实现。
- 兼容 SaveMyLiver 当前严格的 `scope_channel`、`blocker: null`、`run_id: null` 检查。全局普通 MCP 包装不变。
- 验收：错误/重复/大小写冲突的 ID 不进入派发；另一条通道与本地任务不进入冻结范围；修改、重试、错误运行号、断线均不误派发或停止其他运行。`ConditionalQueueChecks` 和 `RunnerMemoryChecks` 可本地执行；云端构建与隔离的非游戏脚本联调需另行验证。
