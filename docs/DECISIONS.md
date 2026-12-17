# 规范性决定

规范 v2.2 没有写死、但两端必须一致的几处细节。本实现按下面的规则收发；第二个实现照此即可互通。
每条给出规范章节、决定和验证它的测试。

## D1 引导帧加密体中的整数为小端（spec 6.5.2）

CLIENT_INIT 的 1008 B 明文与 SERVER_INIT 的 1032 B 明文中，所有 u16 / u64 字段（caps、unix_time_ms、
mss_client、max_paths、S、path_id、rx_win_grant0、echo_time_ms）按小端写。这与 meta（6.2）、
JOIN/JOIN_ACK 明文（6.5.7）一致。字段按表中顺序紧密排列，无对齐填充。
session_id、client_id 为 16 个原样字节（不是 GUID 的混合字节序）。

测试：`CryptoTests` 中的 CLIENT_INIT / SERVER_INIT 字节比对，参考值由
`tests/vectors/make_handshake_vectors.py` 独立生成。

## D2 k_hist 的位序（spec 6.2，meta 偏移 32，3 B）

把 3 字节按小端读成 24 位整数 h。第 i 个 4 位组 `(h >> 4i) & 0xF`（i = 0…5）存第 t − stride_i 步的
k − 1，stride = 1, 2, 4, 16, 64, 256。即 i = 0 是 t − 1 步，在第一个字节的低 4 位。

测试：`WireTests` 中的 meta 往返与 k_hist 用例。

## D3 块头十六进制的大小写（spec 6.1.1）

发送端写小写（例如 S = 1152 时为 `4c0\r\n`）。接收端大小写都接受。
块头在 AAD 中按线上原样字节参与认证，所以发送端选定后不会改变。

测试：`WireTests` 中的块头用例。

## D4 默认只通告套件 0x02（spec 6.4.1）

默认 CLIENT_INIT 的 suites 只置 bit1，SERVER_INIT 选 0x02（ChaCha20-Poly1305）。现有握手向量与此一致。
AEGIS-128L（bit0）已实现，但默认仍不通告也不选择，以免改变既有握手向量；双方显式 `offerAegis` 且本机有 AES 硬件时才协商，见 D12。ChaCha8（0x03）在双方显式提供时可以协商，见 D11。

## D5 FLOWSTATE 只与 FLOWSTATE2 一起协商（spec 6.10b.1）

caps bit8 只在 bit9 同时置位时发出；收到只有 bit8 的对端时视为两者都不启用。
因此本实现只使用 FLOW_STATE 格式 2。

## D6 服务端在收到第一个认证通过的客户端信元前不发下行步

规范允许服务端在 SERVER_INIT 之后立即发送下行数据。本实现的服务端等到第一个认证通过的
上行信元（DATA、PARITY 或 WIN_ACK）后才发下行步。这样 SERVER_INIT 丢失或被重放时，
服务端不会把加密数据发给一个没有会话密钥的对端。客户端在握手完成后立即发 WIN_ACK，
所以代价最多一个往返。

## D7 全部丢失的步：k 由 BOOSTER 解出的内容推出（spec 5.8 尾部规则）

一个步的 DATA 和 PARITY 全部丢失、后面又没有新步时，接收端从 HEARTBEAT 知道这个步存在，
但 k 不在任何 Cell 里（k_hist 只描述更早的步）。规范的 BOOSTER 覆盖全部 16 个槽，
编码时 s ≥ k 的槽按零参与组合（5.6）。所以 16 个槽全部解出后，接收端取
k = 1 + 最后一个非零符号的槽号。真实源符号不会全零：它的 16 字节信封含非零的
flow_generation（或 PAD 标志）。线上格式不变。

测试：`SessionTests` 中"全部丢失的尾部由 HEARTBEAT 发现、由 BOOSTER 修复"。

## D8 每流信用与交付预留的实现取舍（spec 6.10b）

- 接收端把本地连接一时收不下的已交付字节移入该流的交付预留（字节环，按需增长，上限为单流窗口），
  使慢读者不再占住解码窗口里的步。`delivered_offset` 含预留字节，`limit = 已被本地读走 + 单流窗口`，只增不减。
- 会话级预算：池 32 MiB 计入一切尚未被本地读者取走的承诺——预留中已到未读的字节与已承诺未到的信用都算
  （每流 = `limit - 已被本地读走`）。初始信用 C0 在池内：256 个槽的 C0（16 MiB）先行预留，因为对端随时可在
  任一空槽以 C0 开流；其余 16 MiB 为共享部分。新信用先从共享部分取预算，取不到就不发；已发出的上界不收回，
  预算只因本地读走或流关闭而释放。单流窗口 = clamp(C0 + 共享部分 / 打开的接收流数, C0, 单流上限 8 MiB)。
  代价：同时打开 3 个以上接收流时单流窗口小于旧值（4 流：约 4.06 MiB 对旧 8 MiB）。FIN/RST 之后承诺只剩预留字节。
  可检查的总量 `FlowTable.CommittedBytes`（每活动槽 max(C0, 未读承诺)，每空槽 C0）恒 ≤ 池。
  旧算法（窗口 = 池 / 流数，已发上界不收回）顺序打开 256 个不读的流时可承诺约 161 MiB；测试见
  `256 flows opened one after another ... stay within the 32 MiB pool`（旧算法 41.7 MiB > 32 MiB 即失败）。
- 每流记录独立比较 (epoch, seq)，只取更大的上界；快照不做组装——缺席不是释放证明（6.10b.3 第 5 条），
  所以单条记录单独生效即可，与组装后提交等价。增量中每个变化重复 2 份报告，另有每 1 s 冻结快照兜底。
- 未协商 bit8+bit9 时发送端不受每流上界约束，预留仍然生效，但慢读者超过预留上限后会退回旧行为（占住窗口）。

## D9 TUN 载体：一段一帧（spec 4、6.8、7）

- 服务器用户态 TCP 在协商 MSS 不小于帧长 L 时才发数据，每个 TCP 段正好是一帧。
  于是下行整帧洞可以用借壳填充，不必重建描述符。L 由会话握手给出，客户端用未修改的内核 TCP。
- 上行按帧边界切分接收字节，乱序到达的完整帧立刻交给会话。片段槽 32 个，洞超过 16 个就提前退休最老的洞。
- 吞洞：每个洞记录其后第一个认证通过的 cell 的 carrier_wm。Frontier 越过该值就立即吞，否则 15 ms 宽限期满后吞。
  租约只在数据阶段有效，且要求路径已挂接、未关闭、对端未发 FIN。宽限期内不发重复 ACK 和 SACK。
- 下行修复使用 RACK，重排窗口为 0（HOLE-1）。第 j 次修复发 min(2 + j, 4) 份（HOLE-2）。
  修复的内容是新的：优先 BOOSTER，其次最老未确认步的下一个额外校验，最后是 PAD。修复帧带 FILL 标志，cell_seq 也是新的。
  HTTP 头和引导回复按原字节重传。

## D10 TUN 载体与规范的偏差（待补）

- 速率控制用简化 BBR（交付速率采样、startup 增益 2.885、drain、8 相 ProbeBW、10 轮最大值滤波）。
  速率组在途上限在启动之后是 1.25×BDP（不再是 2×BDP），巡航增益 1.05，修补副本计入节拍；
  速率样本以发送速率为上界。会话积压少于 16 cell 的轮次算应用受限，这些轮次沿用上一轮的带宽估计；
  连续 3 轮以上受限后重新进入 startup。app-limited 或在途不足 1 BDP 的轮次会清掉
  过期的满管计数，以免方向切换后在残留带宽上提前结束启动；满管按在途 ≥ 1 BDP
  计，不要求 TryTake 拒绝，连续 3 轮无增长再退出（`2bc2968`）。
- 尾部定时器会修复所有超时未确认的段（不只是最后一次交付之后发出的段）；另有与 SACK/RACK
  无关的 RTO 兜底。令牌桶深度为 2 ms 速率（至少 4L）。
- 宽限期固定 15 ms，未按 RTT 调整。HHF 的保持定时器（hold）为 0，交互流候选尚未实现。
- 每路径接收窗口按规范第 9 章通告 600 000 B。吞洞仍让客户端内核 TCP 看不到上行丢包；
  窗口收紧后上行排队明显缩短（见 `docs/cases/uplink-window.md`），但断网造成的内核降窗
  还没有被完全隐藏（见 `docs/cases/uplink-ssthresh.md`）。

## D11 X25519 装饰器与 TBT-ChaCha8-Poly1305（spec 6.5.8、6.4.1）

X25519（RFC 7748）按规范 6.5.8：两端都置 caps.bit1 时，CLIENT_INIT 与 SERVER_INIT 各带 32 字节临时公钥，
IKM = PSK ‖ X25519(本端私钥, 对端公钥)。共享秘密为全零（低阶点）或 bit1 已置但公钥全零时，握手失败。
只一方通告该位时，交集不含 bit1，IKM 仍是 PSK。默认不通告 bit1，以免改变既有握手向量；
`ClientOffer` / `ServerOffer` 的 `offerX25519` 打开后才置位。引导帧本身仍用 ChaCha20-Poly1305（6.5.2）。

套件 0x03 是规范登记的 TBT-ChaCha8-Poly1305。归档没有完整算法说明和协商位。本实现将其定义为
RFC 8439 第 2.8 节的 AEAD，只把 ChaCha 从 20 轮改为 8 轮（4 个双轮）；Nonce、AAD、Poly1305 与 klen=32
与 0x02 相同；头部遮蔽用同样布局的 ChaCha8。CLIENT_INIT 的 suites 位图 bit2（0x04）通告 0x03
（规范只写了 bit0/bit1）。默认仍只通告 0x02；双方 `offerChaCha8` 时服务端才选 0x03，不会把 0x02 悄悄换成 8 轮。
JOIN / JOIN_ACK 的引导 AEAD 仍是 ChaCha20-Poly1305；ACK 里的 suite 字段回显本会话数据套件。

测试：`HandshakeCryptoTests` 中的 RFC 7748 向量（含 1 次与 1000 次迭代）、独立脚本 `tests/vectors/chacha8_ietf.py` 的 8 轮 KATs、
以及客户端与服务端在 X25519 / 0x03 / 两者同时开启时的互通。

X25519 使用 5×51-bit limb 的恒定时间 Montgomery ladder（cswap、固定指令序列、ladder 与求逆不分配）。
每 cell 的 AEAD 零分配：ChaCha 在 AVX2 上走 8-block Vector256 核，否则 Vector128；Poly1305 是 donna-64（UInt128 乘法，预计算 r²..r⁴，一次吸收 4 块）。
套件 0x02 也可与平台 `ChaCha20Poly1305`（Linux 上为 OpenSSL）交叉验证。TryDecrypt 不抛异常，伪造帧也不分配。

## D12 AEGIS-128L（spec 6.4.1、RFC 10032）

套件 0x01 按规范：128 比特密钥、128 比特随机数、128 比特标签；klen=16。数据帧随机数是常用的 96 比特
`[dir | BE16 path_id | 0 | BE64 cell_seq]` 再补 32 个零比特。头部遮蔽为 AES-128-ECB(K_hp, sample)
的前 8 字节。CLIENT_INIT 的 suites 位图 bit0（0x01）通告本套件，与规范一致。

算法遵循 RFC 10032（AEGIS v1.1 的 Finalize：长度以比特计，小端 LE64||LE64，再 Update(t,t) 七次；
128 比特标签是 S0..S6 的异或）。测试向量取自该 RFC 附录 A.1 / A.2 以及草稿仓库 commit d3ef9984
的 `aegis-128l-test-vectors.json` 与 `aesround-test-vector.json`。

实现只用硬件 AES：x86 上 `System.Runtime.Intrinsics.X86.Aes`（AES-NI），ARM 上
`System.Runtime.Intrinsics.Arm.Aes`（AESE+AESMC 合成与 AESENC 等价的一轮）。没有表驱动 AES，
也没有软件 AES 回退。本机没有硬件 AES 时，`advertisedBits` 即使 `offerAegis` 也不置 bit0，
`select` 不选 0x01，构造 `Aegis128LAead` / `AesHeaderMask` 会抛出；默认路径不受影响。

规范写明两端都有 AES 硬件时用 0x01，但没有写 0x01 与 0x03 同时出现在交集里时的优先级。
本实现在硬件 AES 可用且双方都通告 bit0 时优先选 0x01，然后再按 D11 考虑 0x03，否则 0x02。
默认 CLIENT_INIT 仍只通告 0x02。引导帧 CLIENT_INIT / SERVER_INIT 与 JOIN / JOIN_ACK 始终是
ChaCha20-Poly1305；0x01 只用于套件选定之后的数据帧 AEAD 和头部遮蔽。

测试：RFC 附录与 JSON 参考向量、伪造标签零分配、客户端与服务端在 `offerAegis` 时的互通，
以及只一方通告时仍落在 0x02。

## D12a CLI 套件与 X25519 通告

`tbtun client` / `tbtun server` 增加 `--suites`（逗号分隔：`aegis`、`chacha8`、`chacha20`，亦接受 `0x01`/`0x02`/`0x03`）
和 `--x25519`（布尔旗标，或 `--x25519 0` 显式关闭）。省略时行为与原先完全一致：只通告并选择套件 0x02，不通告 X25519。
双方都列 `aegis` 且本机有 AES 硬件时，服务端按 D12 优先选 0x01。选定的套件与是否启用 X25519 写在 `session up` 日志里。

## D13 客户端可移植性与 Android TUN fd 注入

规范要的是高兼容 JIT 客户端，并单独列出 Android。服务端仍是 Linux NativeAOT，其 epoll、
SIOCOUTQNSD、TUNSETIFF、TCP_NOTSENT_LOWAT、TCP_WINDOW_CLAMP、Linux TCP_INFO 快路径在探测成功时
与原先 `OperatingSystem.IsLinux()` 分支一致，默认 Linux 行为不变。

共享层把 Linux 假设改成启动时探测（`Platform.current`），失败则优雅回退，不当成“队列为零”：

| 能力 | 探测 | 缺失时的回退 |
| --- | --- | --- |
| epoll(7) | `epoll_create1` | POSIX `poll(2)`（macOS / 无 epoll 的 Unix），再不行 `Socket.Select`（Windows） |
| poll(2) | `poll(..., 0, 0)` | `Socket.Select`（只能等套接字，不能等原始 fd） |
| `/dev/net/tun` | 路径存在再 `open`/`TUNSETIFF` | `TunStack.Open` 返回 null，不调用 libc |
| 原始 TUN fd | libc 可解析 | `TunStack.Attach` 返回 null |
| SIOCOUTQNSD | 对 TCP 套接字 ioctl，成功才通告 | 改用 Linux 布局的 `TCP_INFO.tcpi_notsent_bytes`（Android：SELinux 拒绝该 ioctl） |
| Linux TCP_INFO | `getsockopt` 选项 11，optlen ≥ 104 / 148 | `KernelTcpInfo.tryRead` 为 none；写门控为“不可知”（-1），不是 0 |
| TCP_NOTSENT_LOWAT | 试 Linux 25，再试 Darwin 0x201 | 不设该选项 |
| TCP_WINDOW_CLAMP | 选项 10 | Linux/Android 不设 SO_RCVBUF（保持自动调谐）；Windows 把 SO_SNDBUF 限制在 384 KiB 作为粗门控 |
| SIGINT/SIGTERM | `PosixSignalRegistration` | Windows 上 `Console.CancelKeyPress` |
| RSS | `/proc/self/status` | `Process.WorkingSet64` |

`TunStack.Attach(fd, ...)` 是 Android VpnService 的注入入口：宿主用 `Builder.establish()` 拿到 fd
后交给用户态 TCP 栈，本进程不执行 TUNSETIFF / SIOCSIFTXQLEN，fd 仍由宿主持有。现有 `Open(name)`
只用于 Linux 命名设备，行为不变。当前 `tbtun client` 仍是内核 TCP 监听器，没有改默认数据路径。

**产品路径是 `linux-bionic-arm64` NativeAOT 共享库，而不是 `net10.0-android` / Mono。**
新增 `src/Tbt.NativeLib`（C#，`PublishAot=true`，`NativeLib=Shared`），通过
`UnmanagedCallersOnly` 导出 C ABI（`tbt.h`）：`tbt_start(fd, cfg)`、`tbt_stop()`、
`tbt_stats(buf, len)`、`tbt_set_protect(fn, ctx)`。配置版本 2 在提供 `server_port` 和 32
字节 PSK 时走真正的客户端入口（`ClientHost`，仅 NativeLib 使用）：每个路径套接字在
`connect` 之前调用 `protect(fd)`，握手后把 TUN 上捕获的 TCP 流接到现有 `Session` /
`SessionCarrier` / `FlowBridge`。捕获栈（`CaptureStack`）在用户态终结 IPv4 TCP，再经一对
回环 TCP socket 交给 `FlowBridge.TryAdd`，因此不必改 `FlowBridge` 或默认的 `tbtun client`
（后者仍只在本地内核 TCP 端口上监听）。无服务器或 `TBT_FLAG_SMOKE` 时仍是原来的
`TunStack.Attach` 烟测路径。默认 Linux 数据路径未改，也没有动 RateGroup、startup、drain、
ledger credit、deadline scheduling、lanes。

交叉与导出已在本环境验证（NDK r27c，`/workspace/tools/android-ndk-r27c`，clang 18.0.3，
Pkg.Revision 27.2.12479018；`PATH` 上 NDK clang 优先，并加上 `DisableUnsupportedError`、
`PublishAotUsingRuntimePack`、`-Wl,--undefined-version`）：

- `linux-bionic-arm64`：`tbt.so` / `libtbt.so` 约 3.4 MiB，ELF64 AArch64，`NEEDED` 为 bionic 的
  `libdl.so` / `libm.so` / `libc.so`。四个 C ABI 导出仍在（`@@V1.0`）。当前镜像不依赖
  `libssl` / `libcrypto`。
- `linux-x64` ABI 烟测（`tests/native/tbt_abi_smoke.c`）仍通过：`socketpair` 假 TUN，
  `TBT_FLAG_SMOKE` 下 `pkts_in=1`、`protect_calls=1`。
- 宿主端到端（`tests/native/tbt_e2e.c` / `run-e2e.sh`，不需要 netns 或 CAP_NET_ADMIN）：
  本机 echo、`tbtun server --listen`（内核 TCP，egress 到 echo）、NativeLib 客户端挂在
  `socketpair` 假 TUN 上。测试注入 SYN 与 `"hello\n"`，读回同样的数据；`protect` 在路径
  `connect` 之前被调用一次。服务端无需 TUN 特权。

`android/vpn/` 薄壳已在本环境用 Android SDK 命令行工具编出 debug APK（SDK 与 JDK/Gradle
装在 `/workspace/tools`，NDK r27c）。APK 含 `libtbt.so`、手写 `libtbtjni.so` 和
`libc++_shared.so`。JNI 把 server/PSK 和 `VpnService.protect` 交给 `tbt_start`。前台通知
不是存活保证。

本机 `/dev/kvm` 存在，但当前用户（`box`，仅本组成员）对设备是 Permission denied，无法
做加速模拟器启动或 VPN 烟测；未尝试无 KVM 的模拟器（过慢且不稳定）。真机/模拟器加载仍待做。

仍待完成：

- 真机或可用 KVM 的模拟器上安装 APK，完成 VpnService.prepare 之后的启动烟测（AndroidSpike S1
  的设备证据）。
- Doze 下的单调时钟推进与进程保活策略（前台通知本身不是 liveness）。
- 若日后 BCL 密码路径引入 OpenSSL，APK 需随包提供 `libssl`（当前 `.so` 的 `NEEDED` 里没有）。
- Windows `SIO_TCP_INFO` 写门控；macOS/iOS `utun` 设备（不只是注入 fd）。
- 把本地 VPN 捕获接到默认 `tbtun client` CLI（有意未做：默认客户端仍只听本地 TCP）。

## D14 tbt_config.local_port 保留但客户端不读取

`tbt_config.local_port` 是 v1 配置的保留字段：`src/Tbt.NativeLib` 的捕获客户端不读取它
（捕获地址来自 TUN 上看到的流），服务端由 `server_port` / `host` 决定。保留它是为了不改动
`tbt_config` 的二进制布局与既有调用方；新增字段只追加在末尾。`src/Tbt.NativeLib/tbt.h`
的字段注释指向本条。

验证：`grep -r local_port src` 只命中 `tbt.h`；`tbt_start` 不读取该字段。

## D15 `--repair-clock` 的 minrtt 基准是载体条件化的，生产保持 srtt

`--repair-clock srtt|minrtt` 把两个修复 deadline 站点的时钟基准从 SRTT 换成
`1.25×minRTT + 2×RTTVAR`。矩阵按载体分裂，两侧分别测得上行/下行，每臂 ≤60 s、ABBA 或
交错：

| 载体 | 床形 | 上行 OFF→ON（Mbit/s） | 结论 |
| --- | --- | --- | --- |
| tun | 20 ms/200 Mbit/5%/4 路 | 46.6,47.8 → 61.2,58.5（+26.8%） | 采纳 |
| tun | rtt400 逐五元组 4 Mbit/1% | 4.2,4.7 → 6.6,5.8（+39.3%） | 采纳 |
| tun | 下行 20 ms/200 Mbit/5% | 50.4 → 62.4（+23.2%） | 采纳（下行） |
| kernel | 20 ms/200 Mbit/5% | 102.6,113.7 → 103.5,96.8（−7.4%，噪声内） | 不采纳 |
| kernel | 20 ms 上行瓶颈 20 Mbit/3% | 10.7,10.9 → 11.0,11.0（+1.9%，噪声内） | 不采纳 |
| kernel | rtt400 逐五元组 4 Mbit/1% | 7.0 → 6.6（−5.7%，n=1） | 不采纳 |

因果：tun 载体中隧道可靠性层是瓶颈（同床 tun 基线约 47 Mbit，kernel 约 108 Mbit）；丢包
把 srtt 顶高（rtt400 下 srtt 约 1050–1175 ms，minRTT 400 ms），故把修复 deadline 从 srtt
降到约 `1.25×minRTT` 直接影响吞吐。kernel TCP 投递足够高效，修复时钟不是约束，改基准在
三种床形均为噪声内、无收益。

安全：30+ 轮全部 `spurious_repairs=0`、`repair_repeats=0`，无自锁、无修复风暴、无吞吐
坍塌；交互性无退化（A/B 床 OFF 与 ON 均 6/6 ontime；rtt400 下 minrtt 的 p99 705 ms 不高于
srtt 的 944 ms；唯一的 C3 pingbulk 失败是 400 ms RTT 下负载未爬坡的 harness 启动伪影，同
minrtt 的 C2 通过且 p99 更低）。

结论：生产部署基线是内核 TCP 监听（kernel 载体），三种床形均无增益，故生产保持默认
srtt，不为速度开启 minrtt（避免长 RTT 回归风险）；minrtt 仍作为 `--repair-clock minrtt`
opt-in 保留，仅对 tun 载体（隔离、测试床、mesh netns）场景建议启用。

验证：`tbtun client --repair-clock bogus` 输出 `option --repair-clock must be srtt or
minrtt`（rc=2）；上述数值来自本地 netns 矩阵（tun/kernel 各三床形，每臂 ≤60 s，ABBA 或
交错，全轮 `spurious_repairs=0`），生产 4 PoP + 7 客户端单元保持默认 srtt。

# 新一代 window 模式实现决议

本节记录当前 window 模式的实现行为，不是 v2.2 线协议互通决议。新协议的正式版本、能力协商、线格式和不匹配对端的拒绝行为仍需核实并决议。下述测试和本地短时实验不构成生产 WAN 验收。

## 冗余控制

处理对端擦除反馈时依次处理最大值、有效下限、有效上限、自损检测和洞口证据。超过有效上限时每反馈轮最多下降 0.02。自损检测比较八轮前的 rho 与对端擦除估计，回退至该历史 rho 但不低于有效下限，触发后冷却八轮。

洞口报告计数至少为 2 或洞口计数至少为 8 时进入洞口分支：洞口与报告数之比以 1 为目标，变化量限制在 -0.06 至 +0.05，误差绝对值小于 0.3 时进入死区；低于目标的 0.3 倍时每轮下降 0.02。证据不足时，每反馈轮向有效下限下降 0.005。洞口分支另将两个计数各乘 0.5；每轮结束时，小于 0.05 的计数清零，否则乘 0.98。没有反馈时不保证按墙钟衰减。

排队判别使用连续反馈轮的 `srtt / minRtt`：比值大于 1.5 连续达到三轮后，指标为 clamp((比值 − 1.5) / 1.5, 0, 1)，否则为零。这是排队候选信号，不是物理丢包与排队延迟的可靠判决；真实丢包、修复和排队可能同时存在。指标大于 0.5 时，擦除下限乘以 `1 − 0.5 × 指标`，洞口下限和配置下限不变；指标大于 0.8 时，洞口分支冻结向上调整，仍允许向下调整。在死区内且指标大于 0.5 时，每轮向有效下限下降 `0.008 × 指标`；证据不足时的下降量则增加同一数值。这些调整不会越过有效下限。

有效下限是配置下限、洞口下限和擦除下限的最大值，受 rhoMax 限制。洞口计数至少为 4 时，洞口下限为 min(0.25, 0.03×洞口计数)；对端擦除估计大于 0.01 时，擦除下限的原始值为 min(0.30, 2×擦除估计)，再按上述排队指标调整。候选上限为 min(rhoMax, max(0.28, 2.5×max(慢速擦除基线, 当前擦除估计)+0.08))；有效下限优先，最终上限取二者较大值。重复 NACK 可重复计入同一缺口：计数是反馈事件，不是唯一丢失符号；未知 lane 不是精确空集。

测试：`WindowTxHalfTests` 中的洞口衰减、稀疏反馈、重复 NACK 与上限用例。已有本地无损及 5% 丢包短测，不能据此证明生产 WAN 优势或覆盖所有丢包形态。

## 缺口报告与乱序宽限

认证通过的后续封口步驱动缺口候选，接收前沿由解码器确定。宽限由学习的 spread 计算为 clamp(5 ms + 2×spread, 5 ms, 25 ms)；tracker setter 的防御范围为 1–50 ms。`seenEnd - frontier >= 66` 时不等待宽限，相当于缺口后已观测到至少 65 个后续步；否则等待宽限结束。候选 span 不超过协议窗口，不为未知步伪造 deficit。会话以至少 10 ms 的间隔请求 NACK，保留尾部恢复和 RTO 兜底。

spread 可能包含 drain 和调度延迟，不能视为纯路径传播时延差。66 步快速分支是现有恢复契约；改变前须同时验证受控路径时延差与真实丢包。测试：`WindowRxGapTrackerTests` 及 window 接收测试。

## 普通源队列准入

普通新步须同时有对端 grant、编码窗口余量及队列余量；候选 cell 数须小于总队列和普通队列两个门槛。已打开的步可以完成，封口时允许一个步的有界超限。门槛不是字节速率、RTT 或 BDP。交互与 close 准入有独立保护，但仍受真实 grant 与编码资源约束。

测试：Session / FlowBridge 的队列准入及阻塞恢复用例。

## 速率感知写门控

没有有效健康快照时，使用 4 KiB 首遍门和不超过配置上限的 16 KiB 探测次遍门。健康有效但速率证据无效时，不使用旧 DeliveryRate；两遍分别使用 4 KiB / 6 KiB 最低值和至多 32 KiB 的 cwnd floor。速率有效但非正时回退探测门。正速率时分别使用 12 ms 与 40 ms 的速率预算，再按代码中的门限、cwnd floor、恢复状态和配置上限约束。

测试：`WriteGateRateTests`。当前采样读取失败或长期不采样时可能保留旧健康值，尚无完整时效保证。

# 生产载体与速度架构裁决

本节记录 clean-break 新协议在当前部署形态下的架构裁决。生产客户端单元均为 `--codec window`、`--paths 4/8`、`--window-clamp 16 MiB`、无 `--pace`、无 `--min-active-paths`；服务端为内核 TCP 监听。结论来自本地 netns 床（kernel 载体）与静态核对，不构成生产 WAN 验收。

## K1 公网路径是内核 TCP，FEC 叠在可靠传输之上

公网每条路径是内核 TCP 套接字（`SocketType.Stream` / `ProtocolType.Tcp`），window+FEC 运行在 TCP 之上。后果：

- kernel 载体上 cell 不会真正丢失，除非 TCP 连接断开；擦除恢复在稳态基本闲置（实测 17 s 内 `er_src` 冻结、`repair_repeats=0`、`spurious_repairs=0`）。
- 观察到的“擦除”主要是跨路径乱序伪影：某条 TCP 路径因重传停顿，迟到 cell 超过乱序宽限（`clamp(5 ms + 2×spread, 5, 25)`）被判为丢失，`peerErasure` / `cell_loss` 因而高于物理丢包，rho 被推到上限（实测钉在 0.280）。
- 覆盖率控制律（按窗口二项尾分位数提高 parity 下限）与 NACK 节奏收紧只在 UDP/TUN 载体有意义；kernel 载体上增加 parity 只加深带宽浪费，禁止以此方式部署。
- 打不赢纯 TCP 代理的直接机制：纯代理无 FEC 开销；本实现在内核 TCP 的 5% 丢包上先被 CUBIC 降窗（聚合约 70 Mbit），再叠加约 28% 基本无用的 parity（约 39 Mbit）。
- 修复杠杆排序：内核 TCP 拥塞控制选择（per-socket，无需改线格式）> kernel 载体下 parity/乱序语义重设计（本地行为，无需改线格式）> UDP 载体（远期架构，需重新验证可靠性边界）。

## K2 方向不对称是结构性的

上行 `send_control=group`，走信用+parity 引擎，rho 可升到 0.28；下行 `send_control=kernel`，rho 约 0.02、`cell_loss` 近零。5% 丢包下上行约 39 Mbit、下行约 112 Mbit（同床 0% 基线约 163 Mbit）。因此覆盖率/乱序类修正只能通过上行实验判定，不能跨方向套用结论；下行瓶颈在内核套接字恢复，不在 parity 引擎。

## K3 `--rate-group-bdp-exp` 永久拒绝

组 cwnd 取 `max(baseBdp, g×ΣpathBdp)` 只能放大、不能收紧，同构路径下为恒等式（实测 −0.3%）。Σ 的准入要求 `RateValid`（非 app-limited），恰好排除最快的路径，与设计意图相反。组 cwnd 与 `pathBdpSum` 无可观测 stat，任何差异不可归因。故保持默认关闭，不在任何床上重跑，除非先补可观测性并修准入语义。

**实施注记（0.3.0）**：`--rate-group-bdp-exp` 开关已在 0.3.0 彻底移除，CLI/Carrier/RateGroup/Accounting 全链路代码一并删除（K3 裁决理由保留于本条存档）；未知该开关名现在按未知参数拒绝（退出码 2）。

## K4 16 MiB 单会话内存目标在当前几何下不可达

会话峰值约 24.6 MiB = 上行驻留 `(maxWindows+poolWindows)×64×symbolSize` + 下行解码器 `maxWindows×64×symbolSize` + 空闲解码器 reserve。满足 16 MiB 需要 `capacitySteps×symbolSize ≤ 512 KiB`，而生产几何为 512×1448 ≈ 724 KiB，超出约 45%。这是容量换内存的产品取舍（降低 capacitySteps 直接缩小源窗口与可承载 BDP，与速度目标冲突），不是簿记问题；只能作为显式配置层级并附速度/内存曲线证据，不得作为隐式上限。空闲解码器 reserve 已由“按类型回收”改为 8 个矩阵种子（约 757 KiB），热路径不产生新分配；`ReservedBytes` 仍是配置预分配额度，`IdleReservedCount` 是实时持有量。

## K5 拒绝为发送存储增加驱逐字节预算

`WindowTxStore` 本就严格有界（`windows.Count ≤ maxWindows`、`free.Count ≤ poolCapacity`），每次分配受 `windows.Count >= maxWindows` 门控，每窗口固定 `64×symbolSize`；真实上界即内存账本里那约 11.5 MiB。若在托管帧确认前沿之前驱逐仍在使用的窗口，修复仍可请求的字节会丢失，违反可靠性不变式；按托管前沿驱逐正是 `ReleaseThrough` 已有的行为，字节预算只是更弱的第二触发器。诚实做法是输出上下行驻留字节的可观测项，而非新增会丢数据的预算。

## K6 `minActivePaths` 默认上限 16 与生产无关

生产 `--paths 4/8`，`min(4|8, 16) = 4|8`，与旧的 `min(bundle, 64)` 逐字节相同；该上限只在 `--paths > 16` 的实验室场景改变扩路门可达性，属护栏而非生产行为变更。

## K7 kernel 载体 NACK 时标匹配擦除记帐时标（reoTol = deadlineNs）

机制：kernel TCP 载体上一个“洞”是延迟事件而非擦除——迟到的 cell 终将由 TCP 重传交付，gap 层从未把迟到 cell 从窗口移除。因此凡未被及时账本（timely ledger）记为擦除的 cell，都不应被 NACK。旧乱序宽限 `clamp(5 ms + 2×spread, 5, 25)` 比任何真实链路的 RTT 低一个数量级，每次重传停顿都被记为洞并驱动 `wndHoles ≥ 4 → holeFloor = min 0.25 (0.03 × wndHoles)`，把 rho 钉死在 0.25–0.28，约 28% 的带宽永久花在覆盖“损失”的 parity 上，而那其实是延迟。

编辑点（控制律内改动，不动线格式）：`WindowRxGapTracker` 的 setter clamp 改为 `[5 ms, 1.2 s]`；`RxHalf` 新增 `reorderTolNs () = deadlineNs ()`（类型内 local，DRY 单点），两处喂入改调它；`deadlineNs` 本身（`clamp(45 ms + 4×spread, 90 ms, 1.2 s)`）不动。因子裁决为 ×1（reoTol 等于擦除记帐时标本身），不是设计初稿的 ×0.5——一致性读法要求未被记擦除者不可被 NACK。

预注册 falsifier：床 A/B 后若 bulk 回归且 tx stall 持续（`tx_head` 冻结且队列非空），说明 slack 吸收失败，升级到 K3 slack-aware rho cap 设计，而不是回退本裁决。低 RTT 床边际性警告：RTT 40 ms 床上 fast retx 约 60–80 ms 对比 reoTol 地板 90 ms，ON/OFF 差异小不证明机制错误；收益主要在高 RTT/大 spread 的生产场景。持久洞（路径死亡、深度停顿）仍会 NACK——修复兜底语义完整保留，这正是 kernel 载体上修复机制唯一真正有价值的场景。

预测（预注册）：5% 丢包下 rho 0.28 → ≤ 0.12，`wndHoles` 与修复帧锐减，`spurious` 不变（约 0）；0% 护栏不变；RTT400 格单独收益预期 < +10%（串行化主导，非本裁决目标）。

## U1 UDP 公网载体架构裁决（设计冻结，实施按阶段门）

定位：kernel TCP 是可靠载体，TBT 的窗口 FEC+擦除修复架构是为不可靠载体设计的——在 kernel TCP 上擦除语义名实不符（K1/K7）。UDP 载体上丢包=真擦除，parity/NACK 第一次名实相符；无传输层重传使跨路到达离散度从 1–2 RTT 收缩到亚毫秒级，reoTol 收窄、修复提前，是 RTT400 串行化崩塌（实测 up 4.6 Mbit）的最大潜在收益点。终局对照是 hysteria2 UDP 节点，故 UDP/TUN 研究不是可选方向。本裁决与 K7 互补不互斥：K7 是 kernel 载体的止血（今天可部署），UDP 是天花板提升。

设计裁决要点：D1 一帧一 datagram（最大帧 1415 B），保界/丢包粒度/擦除粒度三者对齐，永不需 IP 分片；D2 服务端单 wildcard UDP socket + recvmmsg 批量收 + 用户态路由表 `(src ip, src port) → (session, pathId)`，fd 数 O(1)，客户端每路径独立 connected UDP socket；D3 不重造 QUIC——无传输层 ACK/重传/拥塞控制（内层 TCP 已有端到端可靠性，外层可靠性是双重重传反作用），crypto 零改动（AEAD 晚绑定 direction/path/counter、nonce 唯一、重放防护全部保留），未认证首包零会话状态分配（防放大防耗尽）；D4 必须自带 pacing（UDP 无内核背压），速率估据=session 层交付反馈，per-path 健康改由 cell 到达顺序/缺口模式估计（无 TCP_INFO 是唯一倒退观测面，一期接受 session 级粗略）；D5 IPv6 路径 symbol 上限 1152（udpPayload 1232 = 1280−40−8，frame ≤ 1232，symbol = frame−71，合法集 step64 向下取整）；IPv4 1500 无约束（1492 预算，symbol 上限 1344），二期 DPLPMTUD；D6 载体选择=两端显式 flag，不做自动协商，不匹配则 JOIN 超时快速失败，不复用 v2.2 版本号表达新语义，kernel TCP 保持默认直至床证据与生产测量双过门。

分阶段路线图（每阶段独立床验证，go/no-go 预注册）：phase0 前置裁决零代码——matrix-v1 kernel 载体生产形状数据落地后按 G1 门裁决：5% 保持率 ≥ 0.75 则 UDP 降档为架构储备，< 0.5 升档主战线；phase1 最小环路 `UdpPath`/`UdpDemux` 实现 IPath 契约（`Tbt.Session`/`Tbt.Wire`/`Tbt.Contracts` 零改动——载体无感是架构健康的直接证据），netns 0% 正确性 + 吞吐不劣于 kernel 臂 80%；phase2 语义红利验证：5%/burst/乱序注入下对照 kernel 臂，决策门=UDP 臂 5% 保持率超 kernel 臂 20%；phase3 pacing + recvmmsg/UDP_SEGMENT 批量 syscall + 弱端 CPU 核算；phase4 生产灰度单 PoP 可回切。主要风险诚实记录：运营商 UDP QoS/限速未知（go/no-go 级，逐 PoP 测量，禁止先验假定）；UDP 丢包全额打到 FEC，rho 必须真实覆盖丢包率——性能假设从“parity 浪费”反转为“parity 终于干活”，床验证必须重测而非外推。

## M1 matrix-v1 生产形状矩阵终裁（11 格，二进制 sha dbe827fb，SEED=7）

生产形状门：`carrier=kernel ∧ uplink_pace=0 ∧ window_clamp=16 MiB`，逐格 stamp 校验；有效性代理 = 段 rc ∧ host-gate quiet ∧ `host_pause_events=0` ∧ `echo ok==flows`（本 harness 版本无 per-segment validity 字段，validity 自动化假设作废）。

关键锚点（up/down Mbit，30 s 窗）：20 ms 0% p4 169.9/157.7；20 ms 0% p8 144.9/156.1；20 ms 5% p4 109.6/106.7；20 ms 5% p8 121.1/118.6；400 ms 0% p4 154.6/154.1；400 ms 0% p8 148.5/152.9；400 ms 5% p4 15.9/18.2（ping-under-bulk ok=18/200 ontime 0.090 FAILED）；400 ms 5% p8 15.8/25.0；asym20/200 0% p4 12.0(上行整形)/171.3；asym 5% p4 11.0/101.8；asym 5% p8 10.9/113.1。完整表见 `/tmp/matrix-results/MATRIX_V1_SUMMARY.txt`；本二进制即 K1 A/B 的 OFF 臂，无需重建。

F1 旧数字作废：39.2/112 Mbit 与“RTT400 崩到 up 4.6”都是 pace=1+clamp=600k 污染几何的产物；window_clamp 16 MiB 恢复几何后 400 ms/0% = 154.6 Mbit，无崩溃。clamp-600k 语料不得再作生产数据引用。

F2 擦除过报是主机制（最强、可行动）：真实丢包 5% 时 peerErasure 过报倍率 20 ms 对称 0.85–0.92×（准确），400 ms 2.97–4.26×，asym（上行整形）3.25–4.28×。驱动器 = reoTol clamp 5–25 ms，任何排队（整形器）或内核 TCP 重传（1–2 RTT）都超它 → 迟到被记为擦除 → rho 过报 3–4× → parity 烧掉 15–55% 带宽。“holeFloor 在 5% 钉 rho 0.28”在 20 ms 为假（holes=0、rho=0.043≈真实丢包）；hole 分支只在 400 ms+5% 的 server 侧触发（holes=11.53、floor 0.25–0.55）。数据支持 K7，且其可作用区间正是高 RTT 与/或整形上行——即生产。k1ab A/B 必须含 ping-under-bulk ontime/p99 与尾部完成时间，不可只看 bulk。

F3 丢包放大生产致命：5% vs 0% 保持率 20 ms p4 up 0.645/down 0.677；400 ms p4 0.103/0.118；asym p4 0.917/0.594。对裸 TCP N-flow 比 0.585/0.226/0.585；TBT 比裸 TCP 退化差 2.5–9×，且随 RTT 放大（生产 726 ms 以 400 ms 行为下界）。0%/单流对照下 TBT 达单流 TCP 的 3.5×（多路径击败单流 BDP 上界）——架构在无丢包且单流比较时是对的。

F4 8 路不付费：8/4 比 up 0.853（20 ms/0%）起，其余 0.96–0.99，无一格达预注册 1.3；G2 FAIL。额外路径只增加跨路离散（lateClock 7255 vs 2380）并多耗 15% 上行。生产 hnd0 用 `--paths 8`；降到 4 是低 RTT 零风险收益、别处中性，待生产 A/B。

F5 弱端饱和：server CPU 20 ms 17–36%，400 ms 62–65%，400 ms+5%+8 路 148.4 s / 163 s wall = 91%。同样 150 Mbit 在 400 ms 花 2× CPU（在途随 BDP 缩放，每次重传成解码工作）；生产 RTT 下 AGENTS 的 2 vCPU/1 GiB 弱端预算承压。

F6 B3 交互死亡：ping-under-bulk ok=18/200、unrun=181、ontime 0.090、p99 1617.7 ms，而 bulk 仅 15.9/18.2 Mbit。非容量（wire 1000 Mbit、flow credit 用 1.00/2.76 MB=36%、cs_queued=0）。TBT srtt 1104 ms vs 链路 400 ms（2.8×），server rho 0.168–0.550。session 内调度/排队确切点未被本矩阵定位；候选 = 窗口完成停顿与修复周期延迟，不得声称计数器未显示的机制。

预注册门裁决：G1 FAIL（保持率 0.645/0.677@20 ms、0.103/0.118@400 ms）→ 擦除重设计确认为头号杠杆，瞄准高 RTT；G2 FAIL（无 ≥1.3 的 8/4 比）；G3 CONFIRMED（B3 0.103 vs A3 0.645，RTT 放大误判）；G4 0% 锚点重立（20 ms p4 169.9/157.7、400 ms p4 154.6/154.1、asym p4 up 12.0/down 171.3，回归门 −10% 且 pingbulk ontime 不退化）；G5 除 B3(0.090) 外处处 ontime 1.000，负载下 p99 407–1632 ms 为常设时延地板。

注意：hnd0 生产运营报告的 PoP 路径 RTT/丢包分布为假设，非本床实测；C1 run.sh status=2（各段 rc=0）、B3 rc=1（pingbulk）。单种子 SEED=7，每个数字受种子约束。

## W1 window 模式前沿洞的 bitmap 快速修复（已实施，床测证实 20 ms 格收益）

状态：已实施。`OnPeerDecodedBitmap` 的 proven-hole 条件在 windowMode 下改走新成员 `ArmWindowProvenHole`，经 `windowRepairs.TryRequest` 请求；`ArmProvenHole` 的 `not windowMode` 守卫原样保留，legacy `repairs` / BOOSTER 形状零改动。单测见 `WindowTxHalfTests`（waited 前不 arm、waited 后 arm、bitmap 不足三步不 arm）。

床测（OFF = fa59e62，ON = fa59e62 + W1 两段，netns，1 rep，SEED=7）：L8（20 ms、5%、8 路）up 121.1 / 113.0 = **1.072×**，down 121.8 / 118.0 = **1.032×**，pb_ontime 1.000 / 1.000，`up_holes_max` 137.19 / 92.15（1.49×）、`down_holes_max` 144.97 / 158.82（0.91×）——增益伴随有界空洞增长，不是靠少报洞换吞吐。R4（400 ms + 5%）两臂仍 `joined=0`、bulk 5–7 Mbit：**W1 不修 B3 型崩塌**，其价值限于 20 ms 邻域；B3 仍需 W1b 或新法医轮。

下文保留原始机制分析与设计规格，作为该实现的依据与 falsifier 存档。

机制：生产用 `--codec window`，故 `windowMode = defaultArg useWindowCodec false` 为真（`TxHalf.fs:63`）。window 模式下前沿洞的快速关闭只走 NACK 计时器：接收端 reoTol 等待 + NACK 上行 + BOOSTER 下行，单轮 ≥800 ms–1.5 s；修复格自身晚到则重来一轮，尾分布达数秒。窗口前进速率因此等于最坏洞关闭延迟，而非链路速率。B3（400 ms RTT、5% 丢包、4 路）实测全窗 1024 步周转 8–10 s，理论 RTT 上限 128 Mbit 被压到 18 Mbit，`ping-under-bulk` ontime 0.090。M1 的 F6 只把 session 内站点列为“候选”；本条目把它定位到发送端 bitmap 快路径的缺失。

负结果（不可行形状）：不能只删除 `ArmProvenHole` 的 `not windowMode` 守卫（`TxHalf.fs:1051`）。window codec 的 `ICodecEncoder.TryRenderBooster` 返回 false，BOOSTER 一旦入 legacy `repairs` 会形成队头死锁：`TryRenderNext` 取 `repairs.Peek` 渲染失败且不出队，其后所有修复被堵死。该守卫防的是错误形状本身，不是遗留耦合。`repairs` 队列与 BOOSTER 形状只属于 legacy 行存储编解码。

正确形状（待实施）：在 windowMode 分支内新增 window 原生、bitmap 触发的前沿修复，不改 legacy 路径，不改线格式（bitmap 已在线上传输）。

1. `OnPeerDecodedBitmap` 已统计 `count`（已解码步数）与 `highest`。条件 `count ≥ 3 ∧ highest ≥ ackLo + 4` 证明 frontier 的副本不是单纯乱序。
2. 触发时 arm frontier 单步：`t = max(peerAck, ackLo)`；守卫 `t ≥ peerAck ∧ t < encoder.Head ∧ encoder.StepUsed t > 0 ∧ ¬peerDecoded[si]`；`waited = now − (firstSend[si] | sealNs[si]) ≥ minRtt + ReoWndNs`；`cooled = lastRepairNs[si] = 0 ∨ now − lastRepairNs[si] ≥ max(100 ms, minRtt)`。`lastRepairNs` 由 `TryRenderNext` 成功渲染 window 修复时写入，arm 本身不写戳，冷却天然闭环。
3. 动作：`mask = uint16 ((1u <<< k) − 1u) &&& ~~~peerKnownSlots[si]`（k = `encoder.StepUsed t`），`windowRepairs.TryRequest(t, mask)`。不写 legacy `repairs`，不发 BOOSTER。
4. 只 arm frontier。非 frontier 洞不阻塞任何进度，arm 它们是纯带宽浪费。且全步 16 槽重传相对典型 1–2 槽缺失放大 8–16×，5% 丢包下 P(步有洞)≈56%，扫描式 arming 会让修复流量爆炸。
5. legacy 路径逐字节不变：`ArmProvenHole` 的 `not windowMode` 守卫保留，新逻辑为独立成员。

前提（实施前复核）：bitmap 随每个 WIN_ACK 发出（约 10 ms 节拍，见 `OnPeerDecodedBitmap` 邻接注释）。实施者应以 `RxHalf` 的 WIN_ACK 发射点复核一次。若 bitmap 低频，本条目价值大幅缩水，须先修节拍再实现。

与 K7 的交互（无负交互，正协同）：K7 延长接收端 reoTol（NACK 生成延迟 → 90 ms–1.2 s）。W1 的 `waited` 用发送端自有 `minRtt + ReoWndNs`，与 K7 零耦合。bitmap 路径完全绕过 K7 加长的链条，故 K7 上生产后 W1 价值上升。

验收与 falsifier：单测覆盖 (a) waited 前不 arm、waited 后 arm；(b) 冷却内不重复 arm；(c) 已解码/已释放步跳过；(d) 回归：windowMode 下 legacy `repairs` 恒空（防死锁形状）；(e) mask 被精确 NACK 的 lanes 经 `RemoveKnown` 收缩。床 B3 格：`ping-under-bulk` ontime 必须改善且 bulk 不退。预注册 falsifier：若 B3 型吞吐不升且 ontime 不改善，说明瓶颈不在发送端 arm 侧，转 W1b（接收端立即发 bitmap + lanes、乱序判断移发送端 RACK 窗），而不是加大 arm 频率。

## W2 window 模式下 srtt 被累计确认污染：概念成立，但「删除阻尼」被床测否定（已回撤）

状态：**已回撤**（`64d5db1` 之上再回撤）。概念判断（window 模式 srtt 含修复往返尾，不能当排队证据）成立，但据此删除阻尼被两次床测否定，现保留 `fa59e62` 原阻尼代码。下文保留推理，作为「为何正确的前提导出了错误的改动」的存档。

床测否定一（原形状，只删阻尼）：L8 20 ms/5%/8 路，OFF 124.8/115.2 → ON 102.7/108.5 = up **0.823×**，`up_rho_med` 0.025→0.097，`up_holes_max` 106→2062（**19.4×**）。
床测否定二（换锚形状，`lossBase` 长程锚地板与上限）：同格 OFF 115.2/122.0 → ON 114.0/102.7 = up 0.990×、down **0.842×**，`down_holes_max` 94→1840（**19.6×**），`down_rho_med` 0.213→0.264。同一 OFF 水平下，W1-only（保留原阻尼）为 up 1.072×、down 1.032×、holes 1.49×/0.91×。

结论（机制）：被删除的阻尼并非「错误信号带来的偶发副作用」，而是该系统当时唯一的**抽水机**——它把 rho 从上限拉回与损失相称的水平。srtt 在 window 模式确实被污染，但它与「修复在等、parity 没换来进展」同向，所以它触发的加速衰减**效果正确、信号错误**。换锚（地板/上限改读长程均值）只修正了地板，没有提供任何把 rho 从上限抽回的力，因此下行仍被钉在 0.26–0.28 并以 parity 挤占 goodput。

因此恢复 `fa59e62` 的 dampening，并把「用正确信号复现该抽水效果」列为 W4（见下）。

床测反证（OFF = fa59e62，ON = fa59e62 + W1 + 原形状 W2，L8 20 ms/5%/8 路）：up 102.7 / 124.8 = **0.823×**，`up_rho_med` 0.025 → 0.097，`up_holes_max` 106.15 → 2061.81（**19.4×**）。同床 W1-only 为 1.072×，故回归源是原形状的 W2，不是 W1。机制：地板/上限读瞬时擦除上报，而 parity → 排队 → 迟到 → 被判擦除 → 地板更高 → 更多 parity，构成自激；srtt 门控被删后 再无任何刹车。

下文保留原设计的机制推导与验收规格，作为该实现的依据；其中「实施方向」一段已被本节取代。

概念错误：windowMode 下 ack 是累计确认（`peerAck` 单调前进，`encoder.Release` 按 ack）。Karn 采样只排除“该 step 自身被修复”，但 `sample = now − firstSendNs[cleanStep]` 度量的是首发到累计 ack 越过它的距离；累计 ack 越过它意味着它之前的洞都已闭合。样本因此含前序最坏洞关闭尾延迟。`srtt` 是平滑平均（被所有样本拉高），`minRtt` 取最小值（只要有一个无前序洞的样本就干净），故 `rttRatio = srtt / minRtt` 放大污染。B3：srtt 1104 ms 对链路 400 ms = 2.75×，与实测 rttRatio 2.8× 吻合。B1（0% 丢包、同 RTT）ping p99 403 ms 全准时，说明机制是 loss × RTT 交叉，不是 RTT 本身。

后果：`sustainedQueueRounds` 以 `rttRatio > 1.5` 起算，`queueingIndicator > 0.5`（即比值 > 2.25）时对 `erasureFloor` 减半并对 climbing 冻结。修复驱动的 srtt 膨胀被误判为排队，恰在最需要 parity 时削弱它。实现与注释漂移：注释称阈值提到 2.0×，代码仍是 1.5 / 2.25，实施时须同步纠偏。

收益边界（诚实）：B3/B4 的 `floorEff` 由 `holeFloor = min 0.25 (0.03 × wndHoles)` 主导（holes 11.53），`erasureFloor = min 0.30 (2 × peerErasure)` ≈ 0.083 从不主导。故 W2 对 B3 的真实影响是解除 freeze、让 rho 从 floor 向 limit 爬，吞吐收益小于 W1。W2 是正确性清理（去掉一个概念错误的输入），不是主要吞吐杠杆，不得当作 B3 交互死亡的修复。

实施方向（已被上方「正确形状」取代，保留以说明为何不能只删驱动）：原设想是在 windowMode 下禁用 `queueingIndicator` 驱动——`erasureFloor` 不减半、climb 不冻结、decay 不加速。删除本身正确（该信号在 window 模式不可用），但不换锚会造成自激，故现已改为按 `lossBase` 换锚。真实过度发送由 `selfHarm` 的 8 轮反馈对（rho↑ 且 loss↑）独立防护，不依赖 srtt。保留 `RhoControlSnapshot.QueueingIndicator` 但 windowMode 下恒 0.0，并在诊断申明“windowMode: 未测量”，不伪装成 0 排队。

与 K7 交互：K7 延长 reoTol → 洞关闭更慢 → srtt 污染更重 → W2 必要性上升（协同非重复）。W1 使洞关闭更快 → 污染减轻（双保险）。

验收：单测 (t1) 注入 srtt 膨胀但 wndHoles / peerErasure 稳定 → rho 不被冻结、floorEff 由 holeFloor 主导；(t2) 真 selfHarm 场景独立触发回滚，证明安全不依赖 srtt；(t3) 短 RTT 5%（rttRatio ≈ 1.1、holes = 0）与旧行为逐字节一致。床：B3/B4 bulk ±3% 不退且 pingbulk ontime 不退；C 组（asym / 整形，真排队风险面）down ±5% 退化则回退到只解 freeze / decay 的分步方案。

## W4 window rho 需要「进展/字节」抽水项（已实施，待床数）

状态：已实施（99fd841），待床数。信号源为自有计数 `eff = ΔuniqueAcked / ΔsealedCells`（`uniqueAcked` 为 custody cells，`sealedCells` 为含 parity 的发送计数），不读 srtt/rttRatio。实现 slice 为 TxHalf window 分支 branch 7 + `RhoControlSnapshot.Eff`；单测为 WindowTxHalfTests 五例；床 slice 为 L8/Z0 A/B（OFF 锚 fa59e62）。

实施修正（重要，勿照旧处方重犯）：本节原处方第 2 条要求 `rho > rho8 + 0.02`（8 轮内 rho 上升）
才允许判定。实测证伪该门：该病症的形态是 rho **停在**上限（L8 下行 0.26–0.28、holes 1800+），
而在这区间里能移动 rho 的分支只有「保持」与「下压」（branch 2 floor、branch 3 over-limit decel、
branch 5/6 收敛），因此「上升」永不成立，该分支成为死代码。现判据去掉上升门，改为
`rho > floorEff + 0.02`（parity 高于地板即可，地板由 hole 证据与上报擦除拥有），其余保持：
`histFill ≥ 8 && wndHoles ≥ 4 && probeCooldown = 0 && eff8 > 0 && eff < eff8 × 0.85`。

缺口的形式化：rho 上升的唯一正当理由是「解码进展随之上升」。若 rho 升而单位字节换来的步进进展不升，
多余的 parity 只是挤占 goodput。B3/L8 实测都指向这一点：ON 下行 rho 0.26–0.28 时 holes 仍 1800+，
goodput 反降 16%。`fa59e62` 的加速衰减恰好做到了这个效果，只是用被污染的 srtt 当代理。

设计（建议实现形状）：
1. 每轮采样自有计数：`progress = peerAck − lastPeerAck`（步进进展）、`sent = 本轮发送字节`
   （或 `encoder.Head` 增量 × symbolSize 近似），`eff = progress / sent`。
2. 保留 8 轮环（现有 `rhoHist`/`lossHist` 旁再加一条 `effHist`）。判据：`rho > floorEff` 且
   `eff < eff8 × 0.85` 且 `rho > rho8 + 0.02` → 判为「parity 未换来进展」，以 0.02/轮抽回，并对
   climbing 设 4–8 轮冷却。
3. 只用自有计数，不读 srtt / rttRatio；与 W1（更快关洞）正协同：洞关得更快 → eff 更少被等待拉低。
4. 保守回退：`eff` 在拥塞起始阶段天然偏低（起步慢启动），故必须在 `histFill ≥ 8` 且
   `wndHoles ≥ 4` 时才允许判定，避免在冷启动削掉必要 parity（这正是历史上 5% 崩溃的失败模式）。

验收与 falsifier（预注册）：单测覆盖 (a) rho↑ 而 eff 不升 → 抽回；(b) rho↑ 且 eff 同升 → 不抽；
(c) `histFill < 8` 或 `wndHoles < 4` → 不判定；(d) 零损失稳态不变。床：L8/L4 的 down 必须 ≥ 0.98×
且 `down_holes_max` 不得再放大 10×；R4 维持现状（W4 不承诺修 B3）。falsifier：若 L8 下行仍 ≤ 0.95×，
说明抽水项不是瓶颈，下一步应查 parity 与内核排队交互（scheduler/shaper），而不是继续调控制律。

## W3 parity 行的渲染形状与便利 API 分离（已实施）

`WindowCodec.encode` 每次调用都对全部源做 null/长度校验并 `Array.zeroCreate` 新输出；`WindowTxStore.RenderParity`
（发送热路径）不分配、不校验，直接 `dst.Clear()` 后按 mask 位 `xorInto`。`WindowBridgeTests` 的
「window xor encode 更便宜」断言原先拿 `encode` 当靶子，于是测到的是便利封装的分摊与分配，而非 xor 本身：
基线（c5d5413）隔离跑三次稳定失败，window 3.8–4.0 M ticks 对 gf16 2.5–3.1 M ticks。

证伪与处置：在干净 HEAD worktree 复跑同样失败，确认与 W1/W2 无关，是既有断言测错对象。现新增
`WindowCodec.encodeInto (sources) (mask) (dst: Span<byte>)`——与发送路径同形（校验一次、清 dst、按位 xor），
`encode` 委托它并只保留分配；测试改测 `encodeInto` 到复用缓冲。改后该断言隔离跑五次全绿，且留有 ≥2× 余量。
结论：设计主张（稀疏 window 行远便宜于稠密 gf16 行）成立；先前失败是测试形状错误，不是编解码器退化。

## R2 NewRepair 冻结与 window 修复路径正交（口径一致性）

`NewRepair` 默认关闭（`--new-repair 0`）的冻结依据是仓库准则：替代状态机须有机制说明、单测及有效矩阵支持才切换。它冻结的对象是修复调度器选择——main 的 span `OnNack` + 1.05 × minRTT 等待 + Karn（flag 关）对 opt-in 的 per-step / evidence / tail-timer 调度器（flag 开）。

正交性：window 模式由 `useWindowCodec`（`--codec window`）决定，与 `newRepair` 是不同开关。window 修复走 `windowRepairs` / `WindowRepairDispatch`，不读 `newRepair`；legacy `repairs` / BOOSTER 形状走 `newRepair` 的调度器。W1 在 windowMode 分支内新增 bitmap 触发路径，不复制、不修改 `newRepair` 的调度语义，故不违反该冻结。反之，把 W1 实现成“打开 newRepair”是错误读法：`evidenceRepair` 仅在 `newRepair` 开启且 server 侧生效，且其 BOOSTER 形状在 window codec 下不可渲染。

## O1 成熟化运维与发布契约（0.3.0）

状态：0.3.0 成熟化基线确立。本条只记录运维与发布契约，不改变线格式、协商语义与既有退出码契约。

- **版本溯源（零反射）**：根目录 `VERSION` 为唯一版本源；构建期由 MSBuild 生成 `BuildVersion.Full` 字面量（`tbtun <SemVer>+<git-sha>[.dirty]`），`--version` 直接输出该字面量，禁止用程序集属性反射定位版本（NativeAOT trim 敏感）。无 git 或浅克隆场景回退 `unknown`，CI 须 `fetch-depth: 0`。
- **配置优先级与严格校验**：生效配置优先级为 `CLI 显式参数 > --config 文件 > --profile 预设 > 代码默认值`。`--config` 支持 `key = value` / `key value`、`#` 注释与布尔值 `true/false/1/0`，不支持嵌套 `config`；`--profile` 仅 `default|production|low-mem`（`production` 固化 kernel + window + 16 MiB clamp 的生产形状，`low-mem` 为 K4 的显式低内存档位）。角色级未知参数（含拼错与已移除开关）一律按用法错误拒绝（退出码 2、单行无堆栈）。`--check` 完成全部校验后打印一行摘要并退出 0，不绑端口、不启动运行态。
- **优雅退出**：`--shutdown-drain-ms`（100..60000；服务端默认 5000、客户端默认 2000）统一有界排空时长，替代硬编码；客户端退出发布者等待有界化，禁止无界挂死。
- **可观测契约**：`--stats-file` JSONL 自 0.3.0（schema=1）每行含 `schema`、`build`、`ts`、`role`、`tag`、`line`；只能增量追加字段，不得改动既有外壳键名与 8 MiB 单代轮转语义。启动保留 `server on` / `client listening` 就绪锚点，并新增一行 `startup` 摘要（版本/role/profile/carrier/codec/window-clamp）。
- **发布基线**：单一配方 `scripts/publish.sh` 为 README 与 CI 的共同事实源；双架构（linux-x64 / linux-arm64）NativeAOT 产物附 sha256 校验和，tag 发布须校验 tag 与 `VERSION` 一致。生产默认仍为内核 TCP 监听 + window codec + async（K1/M1），改动默认值须同时给出机制说明、单测与官方矩阵有效样本（见 `AGENTS.md`）。
