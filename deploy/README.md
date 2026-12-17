# 部署与运维模板

本目录提供两类运维件：`tbtun` 本体的标准 systemd 单元与配置示例，
以及针对「外部代理后端」停读故障的兜底看门狗。所有具体端口、地址、
带宽与偏好值都是部署现场的参数，仓库内一律使用占位符，禁止提交任何
真实主机名、公网地址、生产端口或凭据。

## tbtun 单元模板（生产基线：kernel TCP 监听）

| 文件 | 用途 |
|---|---|
| `tbtun-server@.service` | 服务端单元（kernel TCP 监听；`%i` 为实例名） |
| `tbtun-server-tun@.service` | 服务端 TUN 实验单元（隔离测试床专用，非生产默认） |
| `tbtun-client@.service` | 客户端单元（本地标准 TCP 代理入口） |
| `tbtun-server.conf.example` | 服务端 `--config` 示例（`profile = production`） |
| `tbtun-client.conf.example` | 客户端 `--config` 示例（`profile = production`） |

安装（服务端示例，客户端同理）：

```sh
sudo install -d /etc/tbtun
sudo install -m644 deploy/tbtun-server@.service /etc/systemd/system/
sudo install -m600 deploy/tbtun-server.conf.example /etc/tbtun/server-<name>.conf
# 编辑 /etc/tbtun/server-<name>.conf：填入 psk-file、target（本机外部代理
# 后端的回环入口）、listen/listen-ports 等真值；私钥文件 chmod 600。
sudo systemctl daemon-reload
sudo systemctl enable --now tbtun-server@<name>.service
```

配置与校验：

- 全部参数走 `--config` 文件（`key = value` 每行一项，`#` 注释）；
  显式命令行参数覆盖配置文件，配置文件覆盖 `--profile` 预设，
  `--profile production` 即生产形状（kernel 载体、window 编码、
  16 MiB window-clamp、`max-paths 64`；客户端 bundle 路径数仍在配置中显式给出）。
- 启动前先自检，不绑定任何端口、不打开 TUN：
  `tbtun server --config /etc/tbtun/server-<name>.conf --check`
  （客户端同理：`tbtun client --config /etc/tbtun/client-<name>.conf --check`）。
- 未知选项、越界值与互斥组合统一以退出码 2 报错（单行、无堆栈）；
  正常排空退出码为 0。`--version` 输出构建版本与提交短哈希，
  升级脚本（`scripts/fleet/tbt-upgrade-host.sh`）在替换前后都会打印它。
- 优雅停机：`SIGTERM` 后在 `--shutdown-drain-ms`（服务端默认 5000 ms、
  客户端默认 2000 ms）内排空，单元的 `TimeoutStopSec`（15 s / 10 s）
  留有充足余量；长时间无路径时客户端保留监听并优先重连同一会话。
- 若本机存在会捕获载体套接字的本地 TUN 型代理，在客户端
  `/etc/tbtun/client-<name>.env` 中设置 `TBTUN_SO_MARK=0x1`
  （或配置 `--mark 0x1`），并运行 `scripts/fleet/tbt-carrier-bypass.sh`
  安装 fwmark 旁路规则（需先导出未被占用的 `PREF`）。

## 外部代理后端看门狗

外部代理后端（运行在本机回环入口上的标准 TCP 代理）可能在持续大流量
约数十分钟后停止读取 tbtun 送来的数据：进程还活着、回环入口仍在监听，
但 `Recv-Q` 涨到 MB 级，tbtun 侧 `Send-Q` 同步积压，控制面仍可能正常，
大流量却归零。`Restart=always` 不会触发，因为进程没有退出。

看门狗脚本 `proxy-watchdog.sh` 每 60 秒被 timer 触发一次，检查本地
代理入口端口（由 `PROXY_WATCHDOG_PORT` 指定，必须在单元 drop-in 中
设置，它是部署现场参数、仓库不预置真值）上已建立套接字的队列：
任一方向积压超过 `PROXY_WATCHDOG_BYTES`（默认 4194304，即 4 MiB）
且一个采样间隔内无任何字节进展，才 `systemctl restart` 对应后端单元
并写 syslog（`logger -t proxy-watchdog`）。两次重启至少间隔 120 秒。

| 文件 | 用途 |
|---|---|
| `proxy-watchdog.sh` | 检查并重启脚本 |
| `proxy-watchdog@.service` | 模板 oneshot，`%i` 是后端单元名 |
| `proxy-watchdog@.timer` | 模板 timer，开机 90 秒后首次，此后每 60 秒 |

安装：

```sh
sudo install -d /usr/local/libexec
sudo install -m755 deploy/proxy-watchdog.sh /usr/local/libexec/proxy-watchdog.sh
sudo install -m644 deploy/proxy-watchdog@.service /etc/systemd/system/
sudo install -m644 deploy/proxy-watchdog@.timer /etc/systemd/system/
# 在后端单元的 drop-in 中设置入口端口（示例为占位符，替换为现场真值）：
sudo install -d /etc/systemd/system/proxy-watchdog@<backend-unit>.service.d
printf '[Service]\nEnvironment=PROXY_WATCHDOG_PORT=<entry-port>\n' \
  | sudo tee /etc/systemd/system/proxy-watchdog@<backend-unit>.service.d/10-port.conf
sudo systemctl daemon-reload
sudo systemctl enable --now proxy-watchdog@<backend-unit>.timer
systemctl list-timers 'proxy-watchdog*' --no-pager
```

手动验证：

```sh
# 立即跑一次检查（有积压时才会重启后端）
sudo systemctl start proxy-watchdog@<backend-unit>.service
# 看门狗日志
journalctl -t proxy-watchdog --no-pager | tail
```

阈值调整：环境变量 `PROXY_WATCHDOG_BYTES` 可覆盖默认值。默认 4 MiB
是有依据的下限：一次几十 MiB 的正常上传会让入口队列自然积压到
6–11 MB，阈值低于这个量级就会把健康传输误判成卡死（256 KiB 曾造成
这种误判，重启又把链路推进高 RTT 窗口）。真卡死时观测到的积压是
3–20 MB。改 `/etc/systemd/system/proxy-watchdog@.service`：

```ini
Environment=PROXY_WATCHDOG_BYTES=8388608
```

然后 `systemctl daemon-reload`。

注意：看门狗只是自动恢复，不是根本修复。根本修复在外部代理后端侧：
限制单连接缓冲、升级版本，或给入口加读超时。在这些完成前，不要用
“控制面正常”判断链路可用。阈值不要为了“更灵敏”而调小：正常大流量
上传的队列深度会高于任何小阈值。
