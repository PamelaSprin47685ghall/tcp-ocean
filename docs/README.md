# 文档

## 权威等级（4 层，冲突时以上层为准）

1. **历史规范原文**：`spec/TBTun-主文档-v2.2.md`（v2.2 唯一历史权威，原文不改；代码注释中的“spec x.y”指本文件章节）。
2. **现行架构裁决**：`DECISIONS.md`（规范未写死、本实现定下的互通规则与生产裁决，含 D/K/U/M/W/R/O 条目）。
3. **操作准则**：仓库根目录 `AGENTS.md`（工作准则与验收门禁）与 `README.md`（构建、运行、当前状态）。
4. **历史实验快照**：`t9u-status.md`、`cases/`、`design/`、`async-rewrite/`、`test-optimization.md`（实现进度、A/B 与故障记录；不是规范本身，不作当前性能证明）。

## 目录索引

- `spec/TBTun-主文档-v2.2.md`：协议规范 v2.2。
- `DECISIONS.md`：规范性决定与生产载体/速度裁决；文末 O1 为 0.3.0 成熟化与运维契约。
- `t9u-status.md`：spec 13.14 / 第十六章实现状态（历史核对记录，头部已声明可能落后于主线，以 `README.md`「当前状态」与 `DECISIONS.md` 为准）。
- `README.md`（本文件）：权威等级与索引。
- 难点跟进：[上行观测](cases/uplink-observation.md)、[真空闲后的组计数](cases/rate-group-idle.md)、
  [ACK 与 TUN drain](cases/tun-ack-drain.md)、[丢包隐藏包络](cases/rto-envelope.md)、
  [分段测量有效性](cases/measurement-validity.md)。
- 本轮候选的构建、测试和待验收矩阵：[验证记录](cases/directional-evidence-validation.md)。
- `cases/README.md`：`cases/` 全部历史文档的状态索引（活跃参考 / 已合入决策 / 历史实验归档），不移动原文件以避免断链。
- `design/`：链路提速专项的设计与计划快照（historical）。
- `async-rewrite/`：异步重写的状态、验收与验证日志快照（historical）。
- `test-optimization.md`：测试优化记录（historical）。
- 仓库根目录 `CHANGELOG.md`：发布变更（0.3.0 起）；`SECURITY.md`：安全边界与漏洞报告流程。

## 测试向量

测试向量在 `../tests/vectors/`：

- `tbt-sc2-vectors.json`、`join-ack-v22-vectors.json`：随规范发布的规范性向量。
- `handshake-vectors.json`：由 `make_handshake_vectors.py`（Python `cryptography`，与 F# 代码无共享）按 spec 6.3–6.5 独立生成。
