# TBTun

TBTun v2.2 协议的 F# 实现。规范见 `docs/spec/TBTun-主文档-v2.2.md`（历史权威来源，原文不改）；
现行架构裁决见 `docs/DECISIONS.md`。生产现役形态为 **内核 TCP 监听 + `window` codec + 默认 async 模式**：
客户端以普通 TCP 监听承接本地标准 TCP 字节流，按独立公网五元组拆分到多条内核 TCP 路径，
服务端转发到本机回环的外部代理后端。TUN 用户态载体与 UDP 载体为实验/阶段门轨道（见 `DECISIONS.md` U1），
不是生产验收前提。
公开仓库：[tcp-ocean](https://github.com/PamelaSprin47685ghall/tcp-ocean)。
当前发布版本见根目录 `VERSION` 与 `CHANGELOG.md`（0.3.0 成熟化基线）；`tbtun --version` 输出
编译期烘焙的 `tbtun <SemVer>+<git-sha>[.dirty]`，零反射、NativeAOT 兼容。

## 环境

- .NET SDK 10.0（见 `global.json`）。
- 服务器目标：Linux，NativeAOT。客户端目标：Linux / Windows / macOS，JIT。

## 构建与测试

```sh
dotnet build Tbt.slnx -c Release
./verify.sh --all
```

`./verify.sh --all` 是完整验证入口：按 MSBuild 引用图驱动选择并并行运行全部测试工程
（含不在解决方案内的 Probe 工程）与离线 Python 守卫，清单单一事实源、不会与 CI 漂移。
`dotnet test Tbt.slnx -c Release` 仍可用于快速构建检查，但不覆盖 Probe 工程。

测试工程是 xunit.v3 可执行文件，也可直接运行：

```sh
tests/Tbt.Tests/bin/Release/net10.0/Tbt.Tests
```

如果 `dotnet test` 报 “.NET location: Not found”，请设置 `DOTNET_ROOT` 为 SDK 安装目录。

重新生成独立握手向量（需要 Python 3 和 `cryptography`）：

```sh
python3 tests/vectors/make_handshake_vectors.py > tests/vectors/handshake-vectors.json
```

端到端脚本的离线测试（不建命名空间）：

```sh
python3 tests/e2e/test_tb_guard.py
python3 tests/e2e/test_echo.py
python3 tests/e2e/test_measure_segments.py
```

## 模块

依赖是平的：每个模块只依赖 `Tbt.Contracts` 和下表左侧更底层的模块。

| 模块 | 内容 | 规范章节 |
|---|---|---|
| `Tbt.Contracts` | 帧布局常量、方向、cell 类型、时钟与熵接口 | 4, 6.2 |
| `Tbt.Kernels` | 向量化密码内核：ChaCha、AES 硬件加速、Poly1305、AEGIS-128L（C# 实现，标量回退由运行时能力检测决定） | 6.3–6.5 |
| `Tbt.Codec` | TBT-SC2：GF(16)/GF(2) 运算、SplitMix64 图、编码器、增量 ML 消元解码器；window 模式滑动窗口编解码 | 5 |
| `Tbt.Wire` | 帧长与 MSS、序号扩展、源信封、meta、WIN_ACK、CTRL、FLOW_STATE 格式 2 | 4, 6.6–6.12 |
| `Tbt.Crypto` | ChaCha20 头部保护、重放窗口、cell AEAD、CLIENT_INIT/SERVER_INIT、密钥派生、JOIN/JOIN_ACK2 | 6.3–6.5 |
| `Tbt.Session` | 会话：流槽与代、发送/接收半边、许可与确认、校验暂存、NACK/BOOSTER/HEARTBEAT、握手、CTRL 可靠日志与 SESSION_CLOSE、入队、就绪集 | 5.7–5.9, 6.5, 6.9–6.11 |
| `Tbt.Carrier.Core` | 载体共享核心（经链接编译进 `Tbt.Carrier`）：路径、套接字调优、速率组与健康模型的纯核心部分 | 4, 6.8, 7 |
| `Tbt.Carrier` | 载体：内核 TCP 路径（成帧、NOTSENT 门控，生产主力）；服务器 TUN + 用户态 TCP（吞洞、借壳下行修复、RACK、RTO 兜底、D-SACK、简化 BBR、速率组，实验轨道）；UDP 载体（U1 阶段门实验）；本地流桥；Linux 默认 epoll（亦可 poll）；async 路径与会话协调 | 4, 6.8, 7 |
| `Tbt.Async` | 全异步运行时：SPSC/MPMC 队列、计算池、异步套接字、per-session coordinator 与 IO 线程池 | — |
| `Tbt.NativeLib` | 进程内原生库宿主（`tbt.h` C ABI）：供需要 TUN fd 注入等场景的宿主进程嵌入 | 6.5.8, D13 |
| `Tbt.Cli` | `tbtun client` / `tbtun server` 命令（`--config` / `--profile` / `--check` / `--shutdown-drain-ms`） | — |

热路径（编码、渲染校验、封装、解封）不分配托管内存，由测试检查。

## 运行

单一发布配方在 `scripts/publish.sh`（README 与 CI 共用，自动生成 sha256 校验和）：

```sh
./scripts/publish.sh cli linux-x64 out        # NativeAOT 服务端/客户端（x64）
./scripts/publish.sh cli linux-arm64 out      # NativeAOT（arm64，Windows/macOS 用 JIT 形态）
./scripts/publish.sh cli jit out              # JIT 发布
./scripts/publish.sh nativelib linux-x64 out  # NativeLib 共享库

out/tbtun --version   # 编译期溯源：tbtun <SemVer>+<git-sha>[.dirty]
```

部署推荐走配置文件 + Profile，二者可叠加（优先级：CLI 显式参数 > `--config` 文件 > `--profile` 预设 > 代码默认值）：

```sh
# 服务端（生产形态：kernel TCP 监听 + window codec）
out/tbtun server --profile production --config /etc/tbtun/server.conf --check
out/tbtun server --config /etc/tbtun/server.conf
# 临时覆盖单个参数（CLI 优先于配置文件与 Profile）
out/tbtun server --config /etc/tbtun/server.conf --listen 0.0.0.0:PORT --window-clamp 16777216

# 客户端（JIT 或同一二进制均可）
out/tbtun client --config /etc/tbtun/client.conf --check
out/tbtun client --config /etc/tbtun/client.conf

# 旧式长参数 ExecStart 仍完全可用（向后兼容），未知或拼错的参数直接报错退出 2
out/tbtun server --listen 0.0.0.0:PORT --target 127.0.0.1:PORT --psk-file psk --profile production
```

配置文件格式：`key = value` 或 `key value`，`#` 注释、空行忽略，布尔值支持 `true/false/1/0`。
示例见 `deploy/tbtun-server.conf.example` 与 `deploy/tbtun-client.conf.example`；
生产部署模板见 `deploy/tbtun-server@.service`、`deploy/tbtun-client@.service`。
`--check` 只校验参数与 PSK 文件、不绑定端口、不启动运行态，适合部署前自检。
`--shutdown-drain-ms`（100..60000）控制 SIGTERM/SIGINT 优雅排空时长（服务端默认 5000，客户端默认 2000）。

实验轨道（非生产验收前提）：服务器 TUN 用户态载体（须预先创建设备并授权）、UDP 载体（见 `DECISIONS.md` U1）。

PSK 文件每行一个 64 位十六进制密钥。客户端入站是普通 TCP 监听（不是 TUN），每个本地连接是一条流；
服务器把它连到 `--target`。这是规范第 4 章的拓扑：TBTun 承载上层代理的不透明 TCP 流。
客户端始终使用未修改的内核 TCP，只有服务器端可以选 TUN 载体。

全部路径中断时，客户端保留监听端口，暂停读取原连接的新数据，优先把路径接回同一会话。有存活连接时最多等 `--no-path-cap-s 90` 秒（0 不设上限）；无存活连接时 `--no-path-exit-ms 3000` 毫秒后即可重新握手。服务端默认保留无路径会话 `--no-path-grace-s 105` 秒（0 立即关闭）。调长客户端等待时间时，服务端还需留出两端发现掉线的时间差。

若对端确认会话已关闭或等待超时，客户端关闭无法恢复的旧连接，在同一进程内重新握手，继续接受新连接。不会把旧请求重放到新会话；中断期间应用自身的超时仍然有效。

服务端 `--max-paths` 默认是 64。客户端 `--paths` 若大于该值，实际建立的路径数以协商值为准；
`tests/e2e/run.sh` 会核对二者一致，多于 64 条路径时需同时设 `MAX_PATHS`。

`--window-clamp` 同时设置客户端路径套接字的 TCP_WINDOW_CLAMP 和 TUN 服务端通告的每路径接收窗口。
代码默认 600000；生产形状用 `--profile production`（16777216，即 16 MiB），长 RTT 下的 BDP 依赖此值。
历史 clamp=600k 语料已被 M1 作废（见 `docs/DECISIONS.md` M1 与 `docs/cases/README.md`），不得再作生产数据引用。对照见 `docs/cases/uplink-window.md`。

## 端到端测试

`tests/e2e/run.sh [owd_ms] [rate_mbit] [loss] [paths] [seconds]` 建立三个网络命名空间，
用 `wanem` 模拟延迟、带宽和分段丢失，然后跑逐字节校验的 echo 和 iperf3 上下行，
并报告服务器峰值 RSS 与 CPU 时间。需要 sudo、gcc、python3、iperf3。
可选环境变量：`WINDOW`（默认 1024）、`MAX_PATHS`（默认 64）、`SEED`（默认 7）、
`CARRIER=tun|kernel`、`HANDSHAKE_S`（8/64 路建议 60）、`TBT_BIN`（复用已构建的 `aot/` 与 `jit/`）、
`PROFILE=rtt400`（单向 200 ms、链路 1000 Mbit/s，wanem 每五元组 4 Mbit/s 令牌桶）、
`PROFILE=asym20_200`（wanem 上行 20 Mbit/s、下行 200 Mbit/s，见 `tests/e2e/profiles/asym20_200.conf`）。
5% 丢包必须写成分数 `0.05`（`run.sh 20 200 0.05 4 10`），不要写 `5`。
官方对照请用干净树（或显式 `ALLOW_DIRTY=1`）。

整次运行会持有 `/tmp/tbtun-netns.lock`，并发的测试床会在锁上排队。
不要在外层再套一层 `flock`，否则会与脚本自己的锁死锁。
`netns.sh up` 不会无条件删除固定名称的命名空间；清理只删除本轮记录过、且身份仍匹配的资源。
每次结果会打上提交、参数、种子、协商路径数和窗口。`pingbulk` 会让批量传输一直跑到全部探测结束，
p99 只统计收发都落在满载区间内的探测，并给出超时/失败的分母。

`CARRIER=tun`（默认）让服务器在远端命名空间的 `tbt0` 上运行用户态 TCP；`CARRIER=kernel` 使用内核 TCP 基线。

短校准（不启动 tbtun，只检查 400 ms RTT 与每五元组 4 Mbit/s）：`tests/e2e/calibrate_profile.sh`。

### 测量说明

0% 丢包、共享 200 Mbit/s 链路、固定 `ρ = 0.25` 时，净吞吐上限约为

`200 × 1328 / 1455 / 1.25 ≈ 146.0 Mbit/s`

（`S = 1344`，每源符号净荷 1328 B，每帧 IP 计费 1455 B）。主线上约 143 Mbit/s 已经是这条预算的约 98%，
并不是“还差 57 Mbit/s 没找到去处”。自适应 `ρ` 在分支上 0% 丢包大约到 169 Mbit/s，尚未合入。
完整算术和窗口预算见 `docs/cases/matrix.md`。

下表是 2026-11-12 的早期对照（单向 20 ms，200 Mbit/s，4 条路径，每例 10 s），用来说明 TUN 载体相对内核载体在丢包下的差异，属于历史实验数据（TUN 时代基线），不作当前生产性能证明。
当前生产形状（kernel 载体 + window codec + 16 MiB window-clamp）的吞吐锚点与终裁见 `docs/DECISIONS.md` M1（matrix-v1，11 格）：如 20 ms/0%/4 路上行约 170、下行约 158 Mbit/s；400 ms/0%/4 路约 155/154 Mbit/s。早期 TUN 时代数字与 clamp=600k 语料已被 M1 作废（见 `docs/cases/README.md`）。更细的有效样本见 `docs/cases/`。

iperf3 经隧道（Mbit/s），普通 TCP 不走隧道作参考：

| 丢包 | 普通 TCP 1 流 / 4 流 | 内核载体 上行 / 下行 | TUN 载体 上行 / 下行 |
|---|---|---|---|
| 0% | 188 / 190 | 142 / 125 | 143 / 140（`-R -P4` 141） |
| 1% | — | 8.2 / 5.6 | 145 / 134 |
| 3% | 2.3 / 7.3 | 3.0 / 2.1 | 148 / 137 |
| 5% | 1.5 / 4.3 | 1.7 / 1.5 | 149 / 134 |

上表中的“—”表示该项未测。逐字节校验的 echo 在 TUN 载体下 4 档丢包全部正确。
空闲会话的 echo 延迟大约等于 RTT。服务器 RSS 约 60–62 MB。
这些格子是 20 ms / 共享 200 Mbit/s、没有每五元组 4 Mbit/s 限速时测的，不能代替原来的 400 ms RTT、256 路场景。

## 当前状态

代码基线为 0.3.0 成熟化版本（根目录 `VERSION`；`tbtun --version` 输出 SemVer + Git SHA），
生产现役形态为内核 TCP 监听 + `window` codec + 默认 async 模式（见 `docs/DECISIONS.md` K1、M1 与文末 O1）。
与规范的长期偏差见 `docs/DECISIONS.md`。分项进度见 `docs/t9u-status.md`，历史实验状态索引见 `docs/cases/README.md`。
早期基线与 TUN 时代吞吐数字仅作历史记录，不作当前性能证明。
部署按专用线考虑：上下行可以不对称，也会有多种带宽；速率估计必须按方向（及路径组）分开，不能把上行学到的带宽拷到下行，或反过来。不要为跨流公平或让路做设计。合入默认参数时，bulk/iperf 不得差于当时主线，交互只需可用。

**已实现**

- 上表全部模块；只实现套件 0x02（ChaCha20-Poly1305），握手中只通告这一种。
- FLOW_STATE 格式 2，每流信用与交付预留；许可按单条报告自己的确认计算（迟到报告不再放大）；会话级信用总承诺不超过 32 MiB 池（全部槽位的 C0，已占用和已承诺都计入，不收回）。
- 生产主力载体（内核 TCP 监听）：多条独立五元组内核 TCP 承载同一会话，NOTSENT 门控、路径健康与加权调度；窗口 FEC 叠加其上（kernel 载体语义见 `DECISIONS.md` K1/K7）。`--profile production` 固化此形状（16 MiB window-clamp）。
- 服务器 TUN + 用户态 TCP 载体（实验轨道，非生产主力）：吞洞、借壳修复、RACK、与 SACK 无关的 RTO 兜底、合规 D-SACK；仅在隔离、可控的网元或测试床启用。
- 速率组：稳态在途上限约 1.25 倍带宽时延积，巡航增益 1.05，修补计入节拍；闲置或方向切换后 app-limited 轮次会清掉过期的满管计数并保持 startup，满管按在途 ≥ 1 BDP 计（不要求 pacer 拒绝）。
- 会话 SRTT 的 Karn 规则；断网时路径保活（全组停住不当成死路径）。
- CTRL 可靠日志、SESSION_CLOSE、换钥与关路径；Linux 默认使用 epoll，亦可退回 poll。
- 就绪集调度（RS-1…3）与有界批次（Q-3）。
- 会话级最后手段：对端矛盾的 k、或路径入口异常，只关闭该会话并计数。
- netns 端到端（echo、批量、丢包，两种载体，以及非对称 profile）；测试床有全局锁和所有权记录。
- 配置与运维契约（0.3.0，见 `DECISIONS.md` O1）：`--config` 配置文件、`--profile default|production|low-mem`（优先级 CLI > 配置文件 > 预设 > 默认值）、`--check` 自检（不绑端口）、`--shutdown-drain-ms` 有界排空、角色级未知参数拒绝（退出 2）；版本化 `--stats-file` JSONL（schema=1，新增 `build` 字段，保留 `ts/role/tag/line` 外壳与 8 MiB 轮转）；统一启动摘要日志（保留 `server on` / `client listening` 就绪锚点）；K3 实验开关 `--rate-group-bdp-exp` 已彻底移除。

**只有阶段数据，未合入主线**

- 自适应 `ρ`：0% 丢包上下行约 169 Mbit/s，CPU 更省；因断网压测中上行有时塌到约 60 Mbit/s，未合入。
- 浅队列单独上线的 A/B 更差，未合入（见 `docs/cases/shallow-queue-ab.md`）。
- 交互信用 CR-2 仍在分支。进一步的信用会计改造也还在 `ledger` 分支，iperf 单流曾明显回退，未过验收不得合入。
- 合规 D-SACK 已合入，但 `DSACKUndo = 0`：它不能撤销断网时真实丢包造成的内核降窗（见 `docs/cases/uplink-ssthresh.md`）。

**仍开放**

- 64 路上行的有效样本仍散在约 93–121 Mbit/s。默认 `UPLINK_PACE=0` 时，实际发送控制在客户端内核 TCP，
  上行 RateGroup 不运行；诊断入口与判别条件见 [上行观测](docs/cases/uplink-observation.md)。
- 方向切换的修复需要继续按残留类别比较。真空闲时清除旧满管计数的机制与回归见
  [速率组空闲记录](docs/cases/rate-group-idle.md)；不可用的 ACK 不再中断 TUN drain，见
  [ACK 调度记录](docs/cases/tun-ack-drain.md)。两处控制修复仍待官方 A/B，不把单测作为吞吐验收。
- 交互延迟放到最后处理。空闲时 p99 约一个 RTT；满载时还有约一个 RTT 的队头阻塞。`urgent` 队列已有优先调度，但校验渲染仍传 `urgent=false`，不能当成原设计的紧急 GF(16) 路径已经接通。
- 规范里让客户端内核始终以为工况很好：预算回路（CONGESTION_WARN、`rx_win_grant`）和断网尾部丢包隐藏，仍在进行。
- 评审指出、尚未在主线收完的计量与许可问题：JOIN 生命周期、修补节拍与“已确认送达”的分计、D-SACK 依据真实接收历史。
- 默认 `--window=1024`、接收历史 320 步，在 400 ms RTT 的理想在途预算约 299 Mbit/s；进入原场景前要先冻结窗口和内存。
- 400 ms RTT、每五元组 4 Mbit/s、256 路及 30% 丢包的原验收场景：测试床刚提供配置和短校准，还没有大战役数据。
- MemoryGovernor 的实际用量上报接线与 384 MiB 场景验收；t9u 其余项（HHF 保持定时器、完整晚绑定、浅队列需与就绪集和交互信用一起再试，等）。

**已知限制**

- 吞洞的目标是在[可检验的包络](docs/cases/rto-envelope.md)内让客户端内核看不到上行丢包。
  无内核重传、无 RTO、无窗口收缩和应用限时恢复分开验收；反馈中断超过剩余内核计时器预算时，
  不能承诺零 RTO。每路径 600 000 B 的窗口已经把上行排队从约 300 ms 降到约 110 ms；
  排队明显改善，吞吐未见一致的下降趋势，但还不宜写成已经证明完全不退（见 `docs/cases/uplink-window.md`）。
- 测量环境是共享机器，别的进程会抢 CPU，整机也出现过数分钟的暂停（例如 virtio balloon）。单轮结果有噪声，结论以多轮、同一时段交替对比为准；某一测量段若与主机暂停或日志缺口重叠，该段不能当产品结论。

官方脚本逐段保存 `segments.json`，按各自的 mux / bulk 会话检查 host pause、stats gap 和
clock jump；缺证据记 unknown。比较器按配置和残留类别池化至少两个有效种子，并保留失败和
排除原因。命令及二进制打戳规则见[分段有效性](docs/cases/measurement-validity.md)。

`Tbt.Contracts` 仍被各模块使用（布局常量、时钟、熵接口），保留。
