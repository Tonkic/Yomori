# 条件队列第六轮：显式终态与严格交接

基准为 Tonkic/Yomori:main bea2e46。按已批准的第六轮计划实施，仅开发用户 fork，不改 AITNR，不触碰另外的显存直传未提交工作。上游同步只在可取得源对象并核对差异时进行，不为合并新改动挪用任何工作树。

1. Rust runner.rs 在同一条同指令号的状态帧包含完成/异常/取消及 Finished 事件；proto.rs / session.rs 的 Hello 声明协议支持。主控 AgentProtocol / AgentSessionServer / Gateway 透传，条件队列只信固定代理连接代次的显式结果。旧代理仅走现有传统功能。
2. MainViewModel / ConditionalQueueJournal 持久记录派发、正 ACK 和负 ACK；仅同一代理连接和命令的负 ACK 证明未执行，失联或超时保持保护。任务版本、批准收尾与截图/清理能力不匹配即拒绝，不静默降级。snapshot 身份与查询保持只读，缺 ID 可经独立 prepare 执行持久迁移。
3. 护肝酱严格验证快照/回执字段，不把从未执行的操作当作启动；读日志后复核队列并保留共享日志归属不明。空白机记录 UTC ticks 而非有歧义的 JSON 时间字符串。
4. 验收包括不改原反例、编译真实 WinUI 与 Rust、跟踪协议事件的 Rust 回归、主控 Journal 状态转换、真实文件往返和 SML 的 P0/P1 回归。独立 Windows 主控与非游戏 Rust 副会话需验证后才可联调，禁止复用生产主控、游戏账号或读取私密密钥。未通过实机验收时保持所有生产入口关闭。

独立复核补充：状态来源由接收 socket 标记，ACK 只保存于该 socket。连接换代造成的明确未写入与写入异常分开持久化；后者不解除保护。重连时仅已认证且报告原指令号的 Rust 代理可接到精确紧急停，送达与终态仍分别验收。
