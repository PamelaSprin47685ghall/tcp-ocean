# 变更日志

本文件记录 TBTun 的重要变更，格式遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循[语义化版本](https://semver.org/lang/zh-CN/)。完整历史见 `git log` 与 `docs/DECISIONS.md`，本文件不追溯全部早期实验提交。

## [Unreleased]

### 新增

- HTTP 视频流外壳（`Tbt.Carrier/HttpVideo`，内核 TCP 路径默认开启）：每条路径的 HTTP/1.1 头改为 `POST /live/news24.ts` 请求与 `200 OK` 响应，`Content-Type: video/mp2t`，附带常见浏览器头；全双工 chunked 保持不变。外层 chunk 的负载是合法的 MPEG-TS 流（PAT、PMT、PID 0x0101 数据分组、PID 0x1FFF 空分组）。
- 尺寸特征规避：握手阶段（前 16 KiB 内层字节）随机拆分数据分组、随机插入空分组、随机选择外层 chunk 大小；同一批发送的多个帧合并编码；稳态按大 chunk 打包以保持吞吐，不引入定时等待。
- 兼容：服务端按请求行自动识别，旧客户端的 `POST /upload` 仍按原格式应答。客户端 `--http-wrapper legacy` 恢复旧格式；服务端 `--http-wrapper legacy` 拒绝视频外壳。新客户端不能连接旧服务端，升级时先升级服务端。实验性 TUN 服务端载体与 NativeLib 客户端仍使用旧格式，需配合 `--http-wrapper legacy` 的客户端 / 支持旧格式的服务端。
- 视频外壳审查修复：解码输出边界检查覆盖所有分组长度；`encodedBound` 按 shaping 最坏情况重算，异步 `encBuf` 与同步 `CommitFrame` 编码前按上界扩容；`EnsureTx` 扩容时保留未发送字节；`Detach` 分别零拷贝移交未解码与已解码缓冲并传递外壳失败状态；`ReceiveBudgeted` 在视频模式下检查已解码缓冲；异步路径在背压恢复和 `Attach` 后继续解码 `wireBuf` 残留；`innerSeen` 饱和不再回绕；`PendingTxBytes`/`UnsentBytes` 计入 `encBuf` 未发送字节；chunk 扩展长度上限 128 字节并严格校验 CRLF；chunk 长度行改为无前导零的最短小写十六进制。

## [0.3.1] - 2026-12-20

端到端低时延优化版本：在不退化窗口编码、多路径调度与吞吐公平性的前提下，消除发送、传输与接收全链路上的结构性排队延迟。

### 变更与优化

- 发送步交互隔离（`Tbt.Session/TxHalf`）：交互流到达时若当前存在未封口的 bulk 半步，先封口送入普通队列再开启独立 urgent 步，消除交互包被最多 15 个 bulk cell 拖尾的问题。
- 链路帧边界抢占（`Tbt.Carrier/AsyncPaths`）：新增 `IUrgentPath` 接口与 8 槽 `urgentSlab` 高优环形队列，在精确 TCP 帧边界上抢占已排队的 bulk 帧而不撕裂半发帧；同时将 `rxRoundsPerWake` 从 16 收敛至 4，并在 `RxChannel` 增加 `hiQueue` 使 `WinAck` 与 `EndOfBurst` 交互帧优先送达解码器。
- ETA 感知选路与交互快车道（`Tbt.Carrier/SessionCarrier`）：升级 `pickLeastQueued` 引入 `requireCredit` 过滤与 ETA 评分；在 `paths >= 4` 且存在交互流量时，以 2 s 保持窗口为最低 RTT 健康路径启用交互快车道（收紧 bulk Pass 1/2 门限并豁免 Phase 0.5 weighted credit 门控），纯 bulk 场景零影响。
- 本地流小包直刷与内核低延迟调优（`FlowBridge` / `SocketTuning` / `RxHalf`）：对小于单 symbol（`< 1024B`）的本地交互写入立即 `flushSlot`（大块写入保持 32 KiB 聚合），Linux 侧启用 `TCP_QUICKACK`，消除 `RxHalf` 冗余二次 `drainKnown`。
- 新增 `tests/Tbt.Tests/LatencyWave1Tests.fs` 四项低时延对抗性单元测试。

## [0.3.0] - 2026-12-17

成熟化里程碑：项目已在实际生产形态（内核 TCP 监听 + window codec + 默认 async）下运行，
本版本把“靠运维脚本对齐的生产真值”收敛为代码与仓库内的显式契约。

### 新增

- 编译期零反射版本溯源：仓库根 `VERSION` 文件为唯一版本源，MSBuild 在构建时生成
  `BuildVersion.Full` 字面量（`tbtun 0.3.0+<git-sha>[.dirty]`），不使用程序集属性反射，
  与 NativeAOT、`--reflectionfree` 兼容。`tbtun --version` 输出完整溯源。
- `--config PATH` 配置文件：`key = value` / `key value`，`#` 注释、空行忽略，
  布尔值支持 `true/false/1/0`；文件缺失或语法非法报错退出 2。
- `--profile default|production|low-mem` 场景预设：优先级为
  `CLI 显式参数 > --config 文件 > --profile 预设 > 代码默认值`。
  `production` 固化现役生产形状（kernel 载体、window codec、16 MiB window-clamp）；
  `low-mem` 为低内存档位（见 `docs/DECISIONS.md` K4）。
- `--check` 配置自检：完整校验参数与 PSK 文件后打印一行摘要并退出 0，不绑定端口、不启动运行态。
- `--shutdown-drain-ms`（100..60000）：服务端默认 5000、客户端默认 2000，替代硬编码排空时长。
- 角色级未知参数严格拒绝：拼错或已移除的开关直接报错退出 2，不再静默忽略。
- 版本化 `--stats-file` JSONL：新增 `"schema":1` 与 `"build"` 字段，`tag` 改为干净值；
  原有 `ts/role/tag/line` 外壳与 8 MiB 单代轮转不变。
- 统一启动摘要日志：保留既有就绪锚点，同时输出一行含版本/role/profile/carrier/codec 的摘要。
- 标准运维模板：`deploy/tbtun-server@.service`、`deploy/tbtun-server-tun@.service`、
  `deploy/tbtun-client@.service` 及服务端/客户端配置示例。
- 单一发布配方 `scripts/publish.sh`（双架构 NativeAOT、JIT、NativeLib，附 sha256 校验和）。
- CI/CD 工程化：双架构（linux-x64 / linux-arm64）NativeAOT 构建与烟测、NativeLib C ABI 验证、
  tag 触发的 Release 工作流（校验 tag 与 `VERSION` 一致）。
- `SECURITY.md`：安全边界、多 PSK 零停机轮换与私密漏洞报告流程。

### 变更

- 生产基线在文档与代码默认值中显式对齐：内核 TCP 监听为生产唯一主力载体，
  window codec 为生产主力编码，async 模式为默认；TUN 与 UDP 明确标注为实验/阶段门轨道。
- 服务端参数互斥/缺失错误与客户端统一为单行 `UsageError`、退出码 2（原 `failwith` 栈转储路径移除）。
- `TBTUN_RHO` 环境变量非法值改为受控用法错误（退出码 2），不再栈转储。
- 客户端退出时发布者任务等待由无界改为有界（`--shutdown-drain-ms`）。
- 文档真相源收敛：`README.md`、`AGENTS.md`、`docs/README.md` 口径对齐，
  `docs/cases/` 建立状态索引（`docs/cases/README.md`），历史实验不移动、不删改。

### 移除

- 彻底移除 `docs/DECISIONS.md` K3 永久拒绝的 `--rate-group-bdp-exp` 实验开关及其全链路代码
  （CLI、SessionCarrier、RateGroup、SessionAccounting）。K3 裁决理由存档于 `DECISIONS.md`。

### 修复

- 对齐近期稳定性修复的文档口径：全路径中断时保留监听并恢复已认证会话、
  流回收僵尸/死锁与小步 parity、kernel 载体 NACK 时标与擦除记账时标一致（K7）、
  window 模式前沿洞快速修复（W1）与 rho 进展/字节抽水项（W4）。

[0.3.1]: https://github.com/PamelaSprin47685ghall/tcp-ocean/releases/tag/v0.3.1
[0.3.0]: https://github.com/PamelaSprin47685ghall/tcp-ocean/releases/tag/v0.3.0
