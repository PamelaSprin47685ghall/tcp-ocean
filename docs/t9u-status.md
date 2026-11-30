# t9u(spec 13.14 / 第十六章)实现状态

截至主线 `2bc2968`（2026-11-15）：RS-1…3 与 Q-3 已合入；速率组 1.25 BDP 及闲置后保持 startup、满管按 1 BDP 计已合入。下表仍按历史核对记录保留，其中“下一项”段落可能落后于主线，请以本段和 `README.md`「当前状态」为准。CR-2、浅队列重试、HHF 保持定时器、SKW、CTRL 换钥与关路径仍开放。

按代码核对(1878365)。"有"= 已实现且有测试;"部分"= 有相近机制但不是规格写的规则。

| 项 | 内容 | 状态 |
|---|---|---|
| T9-1 | 协议边界(FlowSlot 255、FlowCount) | 不存在于本设计,无需改 |
| T9-2/3 | 按完整解码影响挑洞(HIS-1…3)、离线反事实(CF-1…4) | 无:TunPath 只按固定宽限或解码前沿吞洞 |
| T9-4 | 条件保留 8/12/25 ms,四条件最早者结束(HHF-11…13),指标 MET-1 | 部分:固定 graceNs = 15 ms |
| T9-5 | 借壳机会与内容分开、提交时晚绑定(LB-1…7) | 部分:ProduceFill 在发送时选 BOOSTER/校验/PAD |
| T9-6 | 浅队列 Q-1 | 试过(sq3),A/B 变差,未合入 |
| T9-6 | 有界批次 Q-3、就绪集 RS-1…3、会话级交互信用 CR-1…4 | RS-1…3 + Q-3 已合入(9f98c0f,见 docs/cases/ready-set.md);CR:已有 16 步授权预留与 64 Cell urgent 队列,缺步记录/源槽预留(CR-2)与耗尽时出就绪集(CR-3) |
| T9-7 | 修复预算先给前沿(PE)、成本指标 COST-1、紧急 k(URG-5/6)、分批副本 STAG-2 | 部分:NACK 修复针对前沿;无成本指标与分批 |
| T9-8 | 256 流小状态、FLOW_STATE、内存警示 | 有(6.10b、FlowTable、FLOW_STATE 测试);MEM-9 无 |
| T9-9 | 分流边界 SPL、OPEN 流水 OPN、活动三态 IA | OPN-1 有;SPL/IA 无(属上层代理侧) |
| T9-10 | 路径偏斜:理想到达回放 SKW | 无 |
| T9-11/12 | 结果记录、"只会更好"判定 | 用于 A/B(docs/cases) |

## 下一项:就绪集 RS-1…3(+ 有界批次 Q-3)

理由:
1. sq3 的结论是 Q-1 单独不成立;规格 16.3 把浅队列和就绪集、交互信用作为一组,下一步应补齐这一组的前提。
2. 直接命中服务端目标:现在每轮循环对 256 个槽位做 3 遍扫描(Watch、可写、两遍读),
   成本与流数无关;RS-3 要求成本 ∝ 就绪流数、零分配,可用单元测试与 AOT 分配计数直接证明。
3. 可确定性测试:就绪/离开/事件唤醒、NextAfter 回绕、零分配;不依赖嘈杂的 netns。
4. 验收按 E-T9c:5% 交替 A/B,负载下 ping p99 与 bulk 不退。

## 更新:RS-1…3 + Q-3 已合入(9f98c0f)

A/B(5%,有效 B 4 次 / A 5 次):负载下 ping p99 无差别(U = 10/20),bulk up 中位 151.6 vs 142.9,其余持平。
下一项:CR-2 交互步记录预留(大流量不得占满编码器全部保留步),再在 RS + CR 之上重试浅队列 Q-1。

## 更新:跟踪工具已合入(be97ed3);CR-2 留在 cr 分支

cr(CR-2 + 旧跟踪开关)对 main 5 + 5:负载下 ping p99 在噪声内,服务端 CPU/Gbit +4.6 %(> ONLY-4 的 +3 %),不合入。
疑因旧跟踪开关;新开关的 cr 复测被中断,待重做。负载下 ping 尾部的根因是瓶颈常驻队列 + 队头阻塞
(docs/cases/under-bulk-tail.md),下一项:速率组拥塞控制(在途上限约 1.0–1.25 × BDP)。

## 更新:速率组改动已合入(1dad255)

组在途上限 1.25 BDP、修补副本计入组节拍、速率样本以发送速率为上界、0.75 相位排空即止、巡航增益 1.05
(docs/cases/rate-group-cap.md)。A/B:down 135.0 对 133.4,up 150.1 对 139.2,负载下 p99 114.5 对 133.7,
下载中 RTT 42–46 ms(原 60–120)。交互延迟相关工作(lane、CR、交互修补)按用户要求暂缓,放到最后。

## 更新:异步模式落地(2026-11-18)

P0-1/P0-2/P0-4 达成:`Tbt.Async` 零错误编译;`TBTUN_ASYNC_MODE` 在 Server/Client 生效,
日志有 `async mode` 启动行;`tests/Tbt.Async.Tests` 8/8 可重复通过(SPSC 100 万、四窃取者、
ComputePool 优先级、BufferPool、FrameAdapter)。路径 IO 拆成 4 个 IO 线程 + 每会话一个状态机线程,
`AsyncPathLink` 的跨线程协议见 docs/async-rewrite/06-verification-log.md。

已修四个数据面缺陷:路径 socket 未设非阻塞(IO 线程在 `Send` 里阻塞整组路径)、tx 槽位未记录
每帧提交长度、槽位复用未清 `txSent`、以及接收环 accept 缺陷(`BeforeService` 在 `Wait` 之后
注册 listener,清空本轮 `Revents`,导致 `flows=0`)。完整 4 路与 256 路的吞吐数据待补。

## 更新:clean-break WAN 交接(2026-11-25)

真实广域网(112.8 ms RTT、25% 丢包)上完成一轮 clean-break 改造:及时擦除失真与速率控制
死锁/过冲、解码器行与列索引泄漏、异步路径丢唤醒与无界接收排空、用户态发送环过小、
控制帧饥饿与健康分层误判、路径刷新空转、`Tbt.Async` 未入 slnx、流控与用户态 TCP 缺陷。
详见 `docs/cases/2026-11-25-clean-break-wan-handoff.md`。

实测:build 0 Warning/0 Error;单测 566/566(`Tbt.Async.Tests` 8、`Tbt.Tests` 195、
`Tbt.Session.Tests` 363);离线四套 18/19/11/通过。同窗口 112.8 ms/25% 丢包下,
裸 TCP 1/16 流 33.6/43.5 Mbps,纯隧道窗内 39.4 Mbps(物理 16 流的 90.6%),
本地代理端到端单流 30.8 Mbps、4 并发 23.7 Mbps 且零流饿死;服务端 `rho` 0.406→0.104,
`iter_us_max` 9891→27–150 µs。

未完成:定稿控制律(`RhoMax=0.38`、`minActivePaths=16`)尚未与 `bac3c61` 同批做官方
`run.sh` 全矩阵对照(含 NativeAOT 服务端);其中 `RhoMax=0.38` 是设计意图，clean-break 后代码一直使用 `0.55`，尚无床测证据裁定应保留哪一值。旧鉴别推导不适用于默认 window 模式：该模式不使用 `RhoGain × peerErasure / (1-peerErasure)` 目标值；其 rho 上限由候选 ceiling 控制，在观测擦除率 `L≥0.12` 时开始区分 `0.38` 与 `0.55`，`L≥0.188` 时两者均触及各自上限。需以实测 `peerErasure` 与 rho 验证鉴别样本。`minActivePaths=16` 已落地为 CLI 默认上限：`defaultMinActivePaths None bundle = min(bundle,16)`
（`src/Tbt.Cli/Common.fs`）。≤16 路时仍等于全宽，因此当前 `--paths 4/8` 部署行为逐字节不变；
>16 路才保留 16 条常驻并留出扩路空间。此前默认 `min(bundle,64)` 使 `scanLimit = n` 恒成立，
扩路门结构性不可达。饱和下行仍有 ~500 ms 发送侧排队;`cell_loss`
仍在 0.28–0.36,高于物理丢包;偶发 `JoinTests` 失败未复现;TUN 拒绝 ACK 单发为 `[OPEN]`。

## 更新:内核 TCP 载体架构裁决(2026-12-01)

生产基线取证确认为内核 TCP 监听载体:客户端 7 个单元 `--codec window`、`--paths 4/8`、`--window-clamp 16 MiB`、无 `--pace`/`--min-active-paths`。据此裁定 window+FEC 叠在可靠 TCP 之上带来的机制与杠杆,详见 `docs/DECISIONS.md` K1–K6。

床证据(kernel 载体,HEAD 二进制):
- 0% 丢包 4 路 20 s:上行约 173 Mbit、下行约 163 Mbit。
- 5% 丢包 4 路 20 s:上行约 39 Mbit、下行约 112 Mbit;上行 `rho` 钉 0.280、`er_src` 冻结、`repair_repeats=0`、`spurious_repairs=0`。
- 机制:上行 = CUBIC 降窗(聚合约 70 Mbit)× 约 28% 基本无用 parity;下行 = 内核套接字恢复,无 parity 浪费。此即相对纯 TCP 代理的速度劣势来源。
- `--rate-group-bdp-exp` 判定永久拒绝(结构性恒等式 + 准入自反 + 无可观测 stat)。

内存:`WindowTxStore` 本就严格有界;16 MiB 单会话目标在生产几何下不可达(需 `capacitySteps×symbolSize ≤ 512 KiB`,实为约 724 KiB)。空闲解码器 reserve 改为按类型回收的 8 种子,热路径零分配。

当前提交 `d9f286d`(900 测试绿,含既有 1 skip)。后续:内核 TCP 拥塞控制选择(per-socket)与 kernel 载体 parity/乱序语义重设计,均为本地行为、不改线格式。
