# 本机副会话代理：首次注册不能把乱码当作同名任务

新通道没有已注册的登录自启任务属正常状态。Windows 有时以本地代码页输出“系统找不到指定的文件”，而主控以另一代码页解码。此时单凭 `schtasks /query /xml` 的退出码 1 和错误文字不能区分缺失、访问拒绝、服务错误或乱码。旧路径出于防覆盖考虑停止注册。

本机根目录的 `YomoriAgent_*` 查询保留三态。仅在原查询的退出码 1 无法解释、且不是已知拒绝访问时，使用 Windows Task Scheduler 的只读 `GetTask` 复核同一个任务；只把这一步的 `0x80070002` 视为已确认不存在。读到任务时仍用真实 XML 校验归属。无效 XML、访问拒绝、服务故障、超时均不证明任务缺失，不允许盲目覆盖。回退最长等待 5 秒，最多一个在途读取。不会为探测而注册、启动、删除任务或变更权限。

开发验证：`dotnet run --project winui3/tests/ProcessHelperChecks -c Release` 验证混合代码页、异主已有任务、拒绝访问、服务异常、超时、坏 XML、非根目录。Windows 可选 `dotnet run --project winui3/tests/ProcessHelperChecks -c Release -- --task-scheduler-readonly` 只查询随机不存在的名称，不接触已有通道或任务。安装后的真实验收另需验证新通道的计划任务、正确代理上线和本机连接。控制端的配置写入异常和本机组映射警告不是本修复的范围。
