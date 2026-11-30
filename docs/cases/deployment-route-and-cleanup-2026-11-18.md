# 部署侧审计：路由规则、systemd 单元、临时文件与代码同步

日期：2026-11-18
范围：本机 <isp>（境内客户端机）与 <node>（`<server>`，服务端）。
对应 TODO：P2-12、P2-13；P2-10 的对比方法见文末。

## 1. 路由绕过规则（P2-12）

### 现状

本机 `ip rule show` 的相关项：

```
<pref>:	from all to <server> lookup main
8900:	from all uidrange 954-954 lookup main
```

`ip route get <server>`：

```
<server> via 172.24.0.1 dev <iface> src 172.24.14.184 uid 0
```

承载地址确实从 `<iface>` 出，没有进本地代理的 2022 表。

<node> 的 `ip rule` 只有 `15: from <server> lookup main`，没有 <pref>；
服务端不需要客户端那套绕过规则。

### 幂等性实测

用另一个优先级做重复添加，避免动到 <pref>：

```
ip rule add pref <pref> to <server> lookup main   # rc=0
ip rule add pref <pref> to <server> lookup main   # rc=2, RTNETLINK answers: File exists
ip rule del  pref <pref>                            # rc=0
ip rule del  pref <pref>                            # rc=2, RTNETLINK answers: No such file or directory
```

结论：`ip rule add` 本身**不幂等**，重复执行会返回非零。单元里的
`ExecStartPre=-/bin/sh -c "/sbin/ip rule del pref <pref>; /sbin/ip rule add pref <pref> ..."`
依靠 `-` 前缀忽略失败，因此服务重启是安全的；删除失败（规则本来就不存在）也不会阻止 `add`。

一个已知副作用：`ip rule del pref <pref>` 会删掉任何同优先级的规则，不只本服务加的那条。
本机只有这一条 <pref>，可以接受；多实例部署时需要改成带 `to <server>/32` 的精确删除。

### 重启后的持久性

- 系统重启：systemd 启动 `tbtun-node.service` 时会重跑 `ExecStartPre`，但错误可以被忽略，须实查规则及路由。
- 本地代理重启：不影响 tbtun 的规则，因为规则不归本地代理管。
- 只重启 `proxy.service` 后应复查 `ip rule show | grep <pref>` 与 `ip route get <server>`。

未在本机执行整机重启（会中断当前隧道与其它使用者），因此“重启后仍指向 `<iface>`”
目前只有上面两条机制性证据，没有重启实测。

后续审计发现，专用代理单元在当前引导中可以重启，但配置在 `tmpfs`，未查到开机生成者。详见[专用代理的开机前置条件](production-fastcom-2026-11-19.md#专用代理的开机前置条件)。

## 2. systemd 单元

### 本机（<isp>，客户端）

`/etc/systemd/system/tbtun-node.service`：

```
ExecStartPre=-/bin/sh -c "/sbin/ip rule del pref <pref>; /sbin/ip rule add pref <pref> to <server>/32 lookup main"
ExecStart=/usr/local/bin/tbtun client --server <server>:<port> --listen 127.0.0.1:18443 --psk-file <psk-file> --paths 256
Restart=always
LimitNOFILE=1048576
```

### <node>（服务端）

`/etc/systemd/system/tbtun-node.service` 加 drop-in `stats.conf`：

```
ExecStart=/usr/local/bin/tbtun server --listen 0.0.0.0:<port> --target 127.0.0.1:18443 --psk-file <psk-file> --max-paths 256 --stats-s 1
```

没有 `ExecStartPre`，也没有 ip rule 依赖。`systemctl list-unit-files` 显示
`tbtun-node.service enabled`。

## 3. 临时文件与备份（P2-13）

### `<run-config>`、`.pid`、`.log`（本机）

**仍在使用，不能删除。**

```
/run/<node-hnd>-tbt4.pid  -> 4058250
4058250 /opt/proxy/本地代理 -f <run-config> -d /run
```

`<run-config>` 是另一份本地代理配置：`mixed-port: 17893`，代理 `<node-hnd>-tbt4` 指向
`127.0.0.1:18443` 的 外部代理后端协议（`network: tcp`、`tls: false`、`<proxy>.enabled: true`）。
它和 systemd 的 `proxy.service` 并存。需要运维确认这是否是有意的第二实例；
在确认之前不要删除这三个 `/run` 文件。

### `/opt/proxy/config.yaml.bak-<proxy>1`（本机）

存在，12220 字节，mtime 2026-11-17 17:20；同目录还有 `config.yaml.bak-<node-hnd>-tbt4`
（11919 字节，17:10）。建议把 `config.yaml.bak-<proxy>1` 保留到 **2026-12-18**，
作为 外部代理后端复用层 `max-connections: 1` / `min-streams: 1` 调整的回滚点；到期后再评估。

### <node> 上的同名文件

<node> 上不存在 `/run/<node-hnd>-tbt4.*`，也不存在 `/opt/proxy/config.yaml.bak-<proxy>1`。
上面的路径都属于本机 <isp>，不要按名字去 <node> 找。

## 4. <node> 与本机代码差异

| 项 | 本机 <isp> | <node> |
|---|---|---|
| HEAD | `1cf420e` + 未提交改动 | `1cf420e` + 未提交改动 |
| `src/Tbt.Async` | 存在 | **不存在** |
| 未跟踪的 `AsyncMode.fs`、`docs/async-rewrite/` | 存在 | 不存在 |

<node> 的 `git status --porcelain`（第一次审计）显示 10 个修改文件：
`FlowBridge.fs`、`PathLink.fs`、`SessionCarrier.fs`、`SocketTuning.fs`、
`Client.fs`、`Server.fs`、`Decoder.fs`、`Gf16.fs`、`ParityHold.fs`、`RxHalf.fs`。

结论：**异步模式尚未部署到 <node>**。`TBTUN_ASYNC_MODE` 在 <node> 上不会生效，
因为二进制里没有 `Tbt.Async`。要在 <node> 上验证 P2-10 或异步模式，必须先同步
`src/Tbt.Async`、`src/Tbt.Cli/AsyncMode.fs`、`AsyncPaths.fs` 与 fsproj 的引用，
并重新发布二进制。同步前要保留 <node> 现有的 10 个修改文件，不能直接覆盖。

### 2026-11-19 更新：源码树与运行二进制已分离

上段的“异步模式尚未部署到 <node>”只对源码树成立，对运行实例已不成立：

| 项 | 本机 <isp> | <node> |
|---|---|---|
| 源码 HEAD | `0568804` | `1cf420e` + 10 个未提交改动 |
| `src/Tbt.Async` | 存在 | **不存在** |
| 运行二进制 SHA-256 | `c882b2ba…` | `c882b2ba…`（相同） |
| 异步日志字段 | 有 | 有（6 小时窗口 808 行） |

部署走 `dotnet publish` 产物，不依赖 <node> 源码树；二进制内已编译 `Tbt.Async`，
异步在 <node> 上实际生效。源码树未同步只影响“在 <node> 上重新编译”，不影响运行。
若要在 <node> 上改代码重编，仍需先同步 `src/Tbt.Async`、`src/Tbt.Cli/AsyncMode.fs`、
`AsyncPaths.fs` 与 fsproj 引用，并保留现有 10 个修改文件。

## 5. P2-10 的 SSE2 对比方法

`Gf16.mulAddInto` 的分派顺序是：SSSE3/NEON → 表查；`Sse2.IsSupported` → `sse2MulAdd`；
否则标量。<node> 的 QEMU CPU 只有 SSE2，所以走 `sse2MulAdd`。

不要以 `DOTNET_EnableHWIntrinsic=0` 代替 SSE2 专项对照。JIT 下它会同时关闭密码、编解码等路径的硬件指令；NativeAOT 下也不能靠它切换已编译的分支。
使用同一源码与工具链在隔离产物中只切换 GF(16) 的 SSE2 运算，核实实际分支；保持 `--max-paths 256`、同一上行目标与负载，交错运行。记录 `async_svc_us_max`、吞吐与 `recovered / frames_in`；异步模式下不使用主循环的累计 `csvc_us` 作为延迟。
历史四路测试床数据仅是全硬件指令对照；<node> 的同条件上行对照未验收。不需要为验证而覆盖 <node> 现有源码或切换生产服务。
