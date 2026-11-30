# 2026-11-28：丢包高与速度慢的定位、修复与下发

本文记录一次从现网抱怨（"外部代理后端 -> 隧道路径丢包高、几乎不可用"）到代码修复、机队下发的完整过程。
保留它，是因为其中有四条结论会让下一个人少走两天弯路。

## 1. 三个会误导人的读数（先读这一节，否则会重复我们的错误）

### 1.1 `kernel_path=` 的第 2 个字段不是 RTT
`KernelTcpInfo.describePath` 的字段顺序为
`Cwnd / Ssthresh / Unacked / SendWindow / NotSent / Rtt / Rto / Retrans / Rto / CaState / AppLimited / Delivery / Pacing`。
`tcpi_snd_ssthresh` 在 Linux 里以 `0x7FFFFFFF` 表示"尚无上限"，乘 MSS 1380 得
**2 963 527 432 860**（≈2.96 TB）。本会话中三个人先后把它读成"minRtt 被污染成 2963 秒"，
并据此推出了一整条"minRtt 错 -> cwnd 错 -> pacing 36.7 > delivery 12.9"的因果链。那条链是错的：
`RateGroup` 取的是 `session.Tx.MinRttNs`（会话层 seal→custody 样本），与 `KernelTcpInfo` 无关。
现在 `describePath` 对超过 500 GB 的 ssthresh 打 `inf`。**不要拆掉这个格式化。**

### 1.2 客户端载体的 `bytes_sent` 不是下载载荷
下载时发送方是服务端。客户端载体 socket 的 `bytes_sent` 是上行控制帧。
本会话曾据"载体运了 7.24 MB，应用只收到 49 KB"得出"载体空转"的结论——方向取反，已作废。
正确做法：看客户端 `bytes_received` 增量，或服务端载体 socket 的 `bytes_sent` 增量。

### 1.3 代理模式下，手动选择器不一定决定出口
规则决定。要用某条隧道测速，必须切换到全局模式并指定目标隧道，
并用载体字节增量自证流量真的经过载体连接。测完必须恢复原模式和 DIRECT 出口。
这些控制面的具体 API 与节点名称属于部署细节，不在公开案例中记录。

## 2. 真实缺陷与修法

### 2.1 `rho` 的擦除上限把 5% 丢包链路的冗余砍掉 42%（e2e 回归主因）
曾加入：
```fsharp
let capByErasure = max 0.12 (min rhoMax (6.0 * peerErasure))
if rho > capByErasure then rho <- max rhoFloor capByErasure
```
在 5.28% 擦除下它算出 0.317，而 5% 丢包矩阵需要更多冗余：恢复率从 ~30% 跌到 **2.3%**，
下行 **106.7 → 17.6 Mbit/s**、上行 121.3 → 7.3。删除后 rho 回到 0.550，吞吐回到
**106.2 / 120.8 Mbit/s**（`status=0`，12 段全 `pass=True`）。
**教训：不要用"按比例封顶"去省冗余。突发丢包正是 FEC 存在的理由。**

### 2.2 `beginFail` 结束整批 -> 一条拥塞路径饿死其余（已修）
`admitted && not begun`（写入闸放行、`TryBeginFrame` 开不了工）原先置
`batchLimited`/`activeSaturated` 并**结束整批**。现改为只计数，且把该 link 记入
`beginFailed: bool[]`（按 live slot 索引、每 batch 开头 `Array.fill` 清零、扩容同步），
本批不再被选中；当某 pass 里 `scanLimit` 个位置全是被阻塞者时置 `beginBlockedAll` 退出外层循环。

### 2.3 但 `beginFail` 仍然很高，且**吞吐已经不受它影响**
实测全程：`beginfail=37 355 868`、`gate1=37 951 688/0`，即 **98.4% 的放行都栽在 `TryBeginFrame`**。
与回归版（31 698 212 / 32 282 488 = 98.2%）比率相同，但吞吐从 17.6 回到 106.2。
**结论：`beginfail` 不是吞吐的决定因素，它是纯粹的 CPU 空转浪费。**
深层根因未统一：写入闸用 bytes/rate/cwnd 度量，而 `TryBeginFrame` 看该 carrier 此刻的帧槽。
根治需让准入直接询问 `TryBeginFrame` 的可行性，或把拒绝回写成该 link 的 pass2 额度扣减。

### 2.4 `PathRefresher` 把稳态限速路径当故障，反复拆建 5-tuple
现网客户端 30 分钟内 `path N joined` 12 次、服务端 0 次、路径数 4 vs 3、下载中途 `code=000`。
修法：`clean = h.RetransRate < 0.05 && h.CaState < 4uy`，仅给 `collapsedRate` 加 `&& not clean`。
**`slowNow` 必须保持原形** —— 给它加同样的门控会让 `PathPoolTests` 的
"needs repeated evidence before replacing a continuously policed path" 变红（连续 3 次样本的
`slowStreak` -> `zombie` 是现有契约）。

### 2.5 `cwndFloor` 上限 128 KiB 会让闸门超放行
降到 `min 32768 (int cwndBytes)`。这一条**不是** `beginFail` 的主因（降下来后 beginfail 反而
从 1.94 M 涨到 31.7 M），但它仍正确：闸门不该放行远超一帧的量。

## 3. e2e 必须用 `TBT_BIN`，否则每轮 >5 分钟且不确定
`tests/e2e/run.sh:282-285` 提供官方开关：传 `TBT_BIN=<dir>` 即软链 `$TBT_BIN/aot` 与
`$TBT_BIN/jit`，完全跳过第 287-299 行的 `dotnet publish`（那次 publish 传了 `-r linux-x64`
却没传 `-p:PublishAot=false`，于是 ILC 全程序集 native 编译，`publish.log` 里是
`Generating native code`）。本会话 11 个 devops scope 被墙钟截断，全部因为它。

```sh
mkdir -p /tmp/tbt-bin/aot /tmp/tbt-bin/jit
cp /tmp/tbt-pub/tbtun /tmp/tbt-bin/aot/ && cp /tmp/tbt-pub/tbtun /tmp/tbt-bin/jit/
ALLOW_DIRTY=1 ALLOW_STALE_BIN=1 TBT_BIN=/tmp/tbt-bin tests/e2e/run.sh 20 200 0.05 4 10
```
`ALLOW_STALE_BIN=1` 必需：脚本拿 mtime 当 build_commit 比较，两个拷贝必然"相位不符"。
实测 **237 s 跑完 12 段**（之前 >10 分钟且从未跑完）。

## 4. 发布命令的三参数约束
```sh
dotnet publish src/Tbt.Cli/Tbt.Cli.fsproj -c Release -r linux-x64 \
  --self-contained false -p:PublishAot=false -p:PublishSingleFile=true -o /tmp/tbt-pub
```
- 缺 `--self-contained false` -> `NETSDK1047`（restore 里没有该 RID 目标）。
- 缺 `-p:PublishAot=false` -> 触发 ILC（>5 分钟）。
- 三者同时给时实测 4.5 s。

## 5. 现网拓扑
```
客户端 -> 服务端 -> 外部代理后端 -> DIRECT
```
后端仅按规则直连，不是二次转发；
同机 loopback 亚毫秒，不是吞吐瓶颈。

## 6. 仍未修的三条（按证据强度）
1. **闸门准入 ≠ `TryBeginFrame` 能力**：见 2.3。98.4% 拒绝率，纯 CPU 浪费。
2. **`RateGroup` 用组内最小 RTT 给整组算 BDP，而 `Inflight`/`Delivered` 是四条求和**：
   用最快路径（190 ms）定整组 BDP，慢路径（435/718/1563 ms）填不满 ->
   `kernel_app_limited=3`、`pacing 36.7 > delivery 12.9`。修法：按路径加权 RTT
   （`Σ inflight_i / Σ (inflight_i/rtt_i)`）或各路径各算 cwnd 再求和。机制确定、量级未测。
3. **`er_cancel` 偏高**（`borrow_retx == seg_lost`：内核 TCP 已重传的段仍请求修复）。
   需把载体统计喂进 `TxHalf`，属新接口。本次实测 `er_src=18251/13/134951`、`er_cancel=2889`。

## 7. 仍未上生产的承载限制
`--window-clamp 16777216`（16 MiB）已下发全机队，但 netns 矩阵仍是 `window_clamp=600000`。
真实 RTT 183–1900 ms 下 200 Mbit/s × 0.4 s ≈ 10 MB，16 MiB 够；但 64 路径场景需复核队列深度。
