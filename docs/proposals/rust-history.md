# Rust 历史查询实验（#43）

## 当前边界

基线为 v0.2.1 的 `ec6babc`。P0 的 `c9cfed0` 优化 C# 短查询、日汇总的展示记录读取，以及前端日期转换和小时分桶。已有 [双平台 CI](https://github.com/lengmh/v2rayN-Monitor/actions/runs/49548283505) 覆盖该提交。普通短查询暂以 8 天为界，能够覆盖跨夏令时的一周。这个阈值需要按库的规模、节点数量和稀疏程度继续评估。

P1 增加独立的 [Rust 读取器](../../rust/history/Cargo.toml) 和 [.NET 对账程序](../../tests/History.Parity/Program.cs)。它们只用于合成验证，未接入托盘、采集器、HTTP 服务或正式包。不升级数据库，不要求现有用户安装 Rust。原有 38 项计划及正式版本的验收范围保持不变。

## 复现

在仓库根目录使用 .NET 10、Rust stable 和原生 C 编译工具链。PowerShell 7 示例适用于 Windows 和 Linux。

```powershell
cargo test --locked --release --manifest-path rust/history/Cargo.toml
cargo build --locked --release --manifest-path rust/history/Cargo.toml
$reader = 'rust/history/target/release/monitor-history'
if ($IsWindows) { $reader += '.exe' }
dotnet run --project tests/History.Parity -c Release -- $reader
dotnet run --project tests/History.Parity -c Release -- $reader --bench
```

对账程序只接受可执行文件和可选的基准参数。它在独立临时目录中用 ScopeLedger 创建 v2、v3 账本，各覆盖带和不带展示快照两种情况。运行结束后清理临时目录。不要传入用户数据库、真实配置或 CSV。

读取器接收已有数据库路径，标准输入每行一个以 .NET 默认选项序列化的 ScopeQuery，标准输出每行一个 ScopeHistory。进程只读打开 SQLite，每次请求在一个读事务内获取目录、分钟、恢复记录、展示证据和缺口。每个请求结束后释放快照。按来源记录和 rowid 保留同一分钟多片段的顺序，单独计算缺失快照的剩余量。计量用整数字节，倍率按 28 位小数缩放并用任意精度整数求和。只接受 IANA 时区标识。

对账逐字段比较完整 JSON，检查数组顺序、空值与字节字符串，覆盖超过 JavaScript 安全整数的计数、名称和倍率变化、分片、同名查询、探测最早记录、跨桶恢复、部分相交、缺口、夏令时重复小时、筛选、翻页和越界页。对照期间检查主文件和 WAL 内容，另由 C# 主动写入一段合成缺口，确认同一 Rust 进程随后能读到新提交。

## 性能观察

以下是 Linux Release 的一次合成测量。45 天、3 个实体，共 194,400 行分钟数据及同数快照。每项预热一次，取随后 7 次中位数，单位为毫秒。C# 包含查询和 JSON 序列化，Rust 还包含与常驻子进程之间的管道往返。每轮先运行 C#，再运行 Rust，操作系统缓存、运行时和 SQLite 构建差异都会影响结果。没有计入启动、首次构建汇总、HTTP 或浏览器绘制。

| 查询 | C# 当前分支 | Rust 原始查询 |
| --- | ---: | ---: |
| 1 天，按小时 | 37.48 | 10.82 |
| 7 天，按天 | 208.72 | 59.20 |
| 31 天，原始首页 | 747.33 | 264.24 |
| 31 天，原始第二页 | 708.00 | 270.30 |
| 31 天，C# 命中 31 日汇总 | 9.88 | 262.19 |

原始查询有优化空间，但应保留已有的[日汇总](history-summaries.md)。在同类合成库上，基线 C# 日、周原始查询另一次运行分别为 56.64 和 175.27 ms。周查询的结果提示短窗口索引策略在较小库上可能有额外开销。应进一步做同机交替测量，避免将单次运行差异解释为稳定收益。

## 下一步

- P2 先实现对有效日汇总的复用，并验证缓存命中、缺失、失效和当天原始尾部混读。将快照字典和存储迁移作为独立变更，保留备份、逐行校验和回滚。
- P3 让翻页复用同一修订的总览，评估浏览器首次打开、切回和手动刷新到绘制的耗时。
- P4–P6 涉及 Windows 托盘、采集与组件管理、导入导出和长期验证。当前读取器尚未验证这些路径，也没有替代 v1、服务商账本或正式程序的结构及完整性校验。
