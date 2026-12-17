# cases 历史实验索引

本目录保存实现进度、A/B 对比与故障记录（历史快照），不是规范本身。文档权威等级见 [`../README.md`](../README.md)：
`spec/TBTun-主文档-v2.2.md`（历史权威原文）> `DECISIONS.md`（现行裁决）> 根目录 `AGENTS.md` / `README.md`（操作准则）> 本目录与 `design/`、`async-rewrite/`（历史实验）。

状态口径：**活跃参考** = 仍被现行文档/代码直接引用，排障时优先看；**已合入决策** = 结论已进入 `DECISIONS.md` 或主线实现，本文件为证据存档；**历史实验归档** = 一次性矩阵/A-B/复盘记录，不代表现行结论。原文件不移动、不删改，以避免 `DECISIONS.md`、`README.md` 与代码注释中的既有互引断链。

**特别提醒**：clamp=600k 时代语料（UNSTABLE，pace=1 + clamp=600k 污染几何）已被 `DECISIONS.md` M1 作废，相关数字不得再作生产数据引用；现行生产锚点用 M1 的 16 MiB window-clamp 口径。

## 活跃参考

| 文档 | 主题 |
|---|---|
| [measurement-validity.md](measurement-validity.md) | 分段有效性：主机暂停/时钟跳变/日志缺口的测量段作废规则 |
| [rto-envelope.md](rto-envelope.md) | 吞洞可检验包络：无 RTO 承诺的边界 |
| [uplink-observation.md](uplink-observation.md) | 上行观测与判别条件（`UPLINK_PACE=0` 时发送控制在客户端内核） |
| [rate-group-idle.md](rate-group-idle.md) | 真空闲后清除旧满管计数、保持 startup 的机制与回归 |
| [tun-ack-drain.md](tun-ack-drain.md) | 不可用 ACK 不再中断 TUN drain |
| [directional-evidence-validation.md](directional-evidence-validation.md) | 本轮候选的构建、测试与待验收矩阵记录 |
| [uplink-window.md](uplink-window.md) | window-clamp 对上行排队/吞吐的对照 |
| [uplink-ssthresh.md](uplink-ssthresh.md) | D-SACK 与断网降窗不可撤销的判定 |
| [matrix.md](matrix.md) | 固定 rho 净吞吐预算算术与窗口预算（历史基线口径） |
| [original-scenario.md](original-scenario.md) | 原验收场景（400 ms RTT、每五元组令牌桶多路径）定义 |
| [wanem-profile.md](wanem-profile.md) | wanem 测试床 profile 说明 |

## 已合入决策（证据存档，结论见 DECISIONS.md）

| 文档 | 主题 |
|---|---|
| [ready-set.md](ready-set.md) | 就绪集 RS-1…3 与有界批次 Q-3 的合入 A/B |
| [rate-group-cap.md](rate-group-cap.md) | 速率组 1.25 BDP 在途上限的合入 A/B |
| [ctrl-session-close.md](ctrl-session-close.md) | CTRL 可靠日志、SESSION_CLOSE、换钥与关路径 |
| [flow-report-lifecycle.md](flow-report-lifecycle.md) | FLOW_STATE 信用与报告生命周期 |
| [unique-repair-accounting.md](unique-repair-accounting.md) | 唯一修复记账 |
| [karn-srtt.md](karn-srtt.md) | 会话 SRTT 的 Karn 规则 |
| [write-gate-thresholds.md](write-gate-thresholds.md) | 写门控阈值 |
| [rtt-send-time.md](rtt-send-time.md) | RTT 与发送时刻口径 |
| [2026-11-26-baseline-verify.md](2026-11-26-baseline-verify.md) | window codec 基线验证 |
| [2026-11-25-clean-break-wan-handoff.md](2026-11-25-clean-break-wan-handoff.md) | clean-break WAN 交接（真实广域网长 RTT/25% 丢包改造记录） |
| [2026-11-28-loss-path-and-beginfail.md](2026-11-28-loss-path-and-beginfail.md) | 丢包路径与 BeginFail 修复记录 |
| [clock-jump-cwnd.md](clock-jump-cwnd.md) | 时钟跳变与 cwnd 归因 |
| [outage-deadlock.md](outage-deadlock.md) | 断网死锁复盘 |

## 历史实验归档

| 文档 | 主题 |
|---|---|
| [production-fastcom-2026-11-19.md](production-fastcom-2026-11-19.md) | 生产形状早期实测记录（历史样本，非现行证明） |
| [deployment-route-and-cleanup-2026-11-18.md](deployment-route-and-cleanup-2026-11-18.md) | 部署路由与清理记录 |
| [link-speed-2026-11-20-cases.md](link-speed-2026-11-20-cases.md) | 链路提速专项案例汇总 |
| [link-speed-2026-11-20-result.md](link-speed-2026-11-20-result.md) | 链路提速专项结果（clamp=600k 时代口径，已被 M1 作废） |
| [link-speed-2026-11-20-g14.md](link-speed-2026-11-20-g14.md) | 链路提速 gate-14 记录 |
| [link-speed-2026-11-20-s7.md](link-speed-2026-11-20-s7.md) | 链路提速 S7 记录 |
| [2026-11-26-wave1-matrix.md](2026-11-26-wave1-matrix.md) | wave1 矩阵 |
| [2026-11-26-wave6-matrix.md](2026-11-26-wave6-matrix.md) | wave6 矩阵（含 clamp4m A/B） |
| [2026-11-26-wave8-matrix.md](2026-11-26-wave8-matrix.md) | wave8 官方 netns 矩阵 |
| [2026-11-26-wave9-loss5-matrix.md](2026-11-26-wave9-loss5-matrix.md) | wave9 5% 丢包矩阵 |
| [2026-11-26-wave10-loss5-clean.md](2026-11-26-wave10-loss5-clean.md) | wave10 干净树 5% 丢包矩阵 |
| [shallow-queue-ab.md](shallow-queue-ab.md) | 浅队列 Q-1 单独上线 A/B 更差、未合入 |
| [slow-bulk-mode.md](slow-bulk-mode.md) | 慢 bulk 模式诊断 |
| [slow-consumer-cpu-stall.md](slow-consumer-cpu-stall.md) | 慢消费者 CPU 停顿诊断 |
| [server-stall-rtt.md](server-stall-rtt.md) | 服务端停顿与 RTT 诊断 |
| [synack-stall.md](synack-stall.md) | SYNACK 停顿诊断 |
| [under-bulk-tail.md](under-bulk-tail.md) | 负载下 ping 尾部根因（瓶颈常驻队列 + 队头阻塞） |
| [review-group1.md](review-group1.md) | 代码评审组 1 记录 |
| [review-group2.md](review-group2.md) | 代码评审组 2 记录 |
| [test-build-latency-2026-11-18.md](test-build-latency-2026-11-18.md) | 测试构建时延记录 |
