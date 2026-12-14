# 经由互联网连接：自配置教程（自己的服务器 / 端口转发）

PSP Go 6.60 的「经由互联网连接」有两种把电脑接到公网的方式，在设置窗口「经由互联网」页里选：

| 方式 | 要什么 | 延迟 |
|---|---|---|
| **Tailscale Funnel**（默认，见 [使用说明](07-user-guide.md) 第 4b 节） | 电脑装 Tailscale，什么服务器都不用 | 要绕 Tailscale 的公共中继（离你最近的 Funnel 入口），一个来回通常 0.15 秒以上 |
| **自己的服务器 / 端口转发**（本文） | 家里宽带有公网 IPv4，或者一台云服务器，或者一个内网穿透服务的 TCP 隧道 | 取决于你选的服务器；离你（和家）近的服务器可以明显快于 Funnel |

本文讲第二种。

## 1. 原理

```
PSP Go ── TLS ──▶ 公网地址:公网端口 ──（原样转发 TCP）──▶ 电脑:本机端口（默认 19295）── PspRemoteHost 的网关
```

- 「转发」可以是：路由器端口转发、frp、SSH 反向隧道、内网穿透服务的 **TCP** 隧道。它只搬运字节。
- 加密由 PspRemoteHost 自己做。电脑第一次保存时生成自己的证书（`%APPDATA%\PSPRemoteSteamPlay\wan-gateway.pfx`），导入时写到 PSP 的 `seplugins\premo_direct\pc.pem`。**PSP 只认这张证书**，转发的服务器看不到内容，也冒充不了你的电脑。
- 证书之后还有 256 位的密钥（和 Funnel 方式同一把）；没有密钥的连接碰不到远程遥控服务。
- 所以不需要域名证书、不需要 HTTPS 隧道，也不需要在服务器上装任何本程序的东西。

## 2. 在程序里设置（所有方案都一样）

1. 先按下面任意一种方案，把一个公网 TCP 端口转发到这台电脑的 TCP 19295（或你在「本机端口」里填的端口）。
2. PSP Go 用 USB 连电脑（PSP 上「设定 → USB 连接」）。
3. 设置窗口 →「经由互联网」页 → 选「自己的服务器 / 端口转发」，填：
   - **公网地址**：PSP 要连的地址。域名（`psp.example.com`）或 IPv4（`203.0.113.7`），不带 `http://`，不带端口。
   - **公网端口**：服务器（或路由器）上对外开放、转发到电脑的那个端口。
   - **本机端口**：电脑上网关监听的端口，一般保持 19295。不能用 9293 和 19294（本程序自己在用）。
4. 点「保存并导入到 PSP」。程序会：生成证书（只生成一次）→ 在本机端口上打开网关 → 问你要不要在 Windows 防火墙里放行本机端口 → 把地址、端口、密钥、证书和插件写进 PSP。
   - 防火墙：**路由器端口转发要放行**（连接从外面直接进到电脑）；frp、SSH 隧道、内网穿透客户端都在这台电脑上连 `127.0.0.1:19295`，**不用放行**。
5. PSP 退出 USB，重启 VSH，在外面的 Wi-Fi 下选「远程遥控 → 经由互联网连接」。

换回 Funnel：在同一页选「Tailscale Funnel」，点「只导入到 PSP」（或「一键设置」）。导入时会删掉 PSP 上的 `pc.pem`，否则 PSP 不认 Funnel 的证书。

## 3. 方案 A：家里宽带有公网 IPv4

先确认真的有公网 IPv4：路由器状态页里的 WAN 口 IPv4 和 <https://ip.sb> 显示的地址**一样**才是。`100.64.x.x`–`100.127.x.x`、`10.x`、`172.16–31.x`、`192.168.x` 都不是（运营商 NAT），这时用方案 B–D。

1. 给电脑固定一个局域网地址（路由器里「DHCP 静态分配」）。
2. 路由器「端口转发 / 虚拟服务器」：外部端口选一个不常见的（例如 29293，有的运营商封 80、443、8080），协议 TCP，内部地址填电脑的局域网 IP，内部端口 19295。
3. 公网 IP 会变的话，在路由器里开 DDNS（花生壳、DnsPod、Cloudflare 都行），程序里的「公网地址」填 DDNS 域名。
4. 程序里：公网地址 = 公网 IP 或 DDNS 域名，公网端口 = 29293，本机端口 = 19295；问防火墙时选「确定」。

注意：在家里同一个 Wi-Fi 下测试时，很多路由器不支持「从内网访问自己的公网 IP」（NAT 回环），会连不上；到外面（例如手机热点）测。在家本来也应该用「经由私人网络连接」。

## 4. 方案 B：云服务器 + frp（推荐给有服务器的人）

服务器选离你常去的地方和家都近的（国内同一个运营商、同一个区域最好）。带宽：远程遥控视频约 0.5–1 Mbps，加声音和开销，服务器上下行各留 2 Mbps 足够。

frp 从 <https://github.com/fatedier/frp/releases> 下载（服务器下 linux 版，电脑下 windows 版，两边版本一致，下面是 0.52 以后的 TOML 格式）。

**服务器** `frps.toml`：

```toml
bindPort = 7000
auth.token = "换成一个长的随机字符串"
```

运行 `./frps -c frps.toml`（长期用就做成 systemd 服务）。云服务器的安全组 / 防火墙放行 TCP 7000 和下面的 29293。

**电脑** `frpc.toml`（和 `frpc.exe` 放在一起）：

```toml
serverAddr = "你的服务器 IP 或域名"
serverPort = 7000
auth.token = "和服务器上一样"

[[proxies]]
name = "psp-remote"
type = "tcp"            # 必须是 tcp，不要用 http / https
localIP = "127.0.0.1"
localPort = 19295
remotePort = 29293
```

运行 `frpc.exe -c frpc.toml`，看到 `start proxy success` 即可。要开机自启，可以用任务计划程序在登录时运行它。

程序里：公网地址 = 服务器 IP 或域名，公网端口 = 29293，本机端口 = 19295；问防火墙时选「取消」。

## 5. 方案 C：SSH 反向隧道（服务器上只有 sshd）

1. 服务器 `/etc/ssh/sshd_config` 里设 `GatewayPorts clientspecified`，重启 sshd；安全组放行 TCP 29293。
2. 电脑上（Windows 自带 OpenSSH 客户端）运行，保持窗口开着：

   ```
   ssh -N -o ServerAliveInterval=30 -o ExitOnForwardFailure=yes -R 0.0.0.0:29293:127.0.0.1:19295 用户名@服务器
   ```

   建议用密钥登录。掉线后要重新运行（或用 autossh / 任务计划程序重启）。
3. 程序里同方案 B：公网地址 = 服务器，公网端口 = 29293，本机端口 = 19295；防火墙选「取消」。

## 6. 方案 D：内网穿透服务（没有服务器）

国内不少内网穿透服务提供 TCP 隧道，节点就在国内，通常比 Funnel 快。在它的控制台里：

- 隧道类型选 **TCP**（不要选 HTTP / HTTPS / 网站）。
- 本地地址 `127.0.0.1`，本地端口 `19295`。
- 按它的说明在电脑上运行它的客户端。
- 它会给你一个「域名或 IP + 端口」，分别填进程序的公网地址和公网端口；防火墙选「取消」。

免费档常有限速，低于 1 Mbps 时画面会卡、会自动降画质。

## 7. 检查

- 在**另一个网络**（手机热点上的另一台电脑）的 PowerShell 里：`Test-NetConnection 公网地址 -Port 公网端口`，`TcpTestSucceeded : True` 说明转发通到了电脑。这次测试会在电脑日志里留下一行 `wan: refused … closed before sending anything`，属正常。
- 电脑日志里应有：`wan: gateway on 0.0.0.0:19295 with its own TLS for 公网地址:公网端口 (certificate …)`。
- 设置窗口「经由互联网」页显示「电脑端网关：在 TCP 19295 上监听，证书指纹 …」。
- PSP 连过之后，`seplugins\premo_direct\wan-status.txt` 第三行是 `server: 公网地址 port 公网端口 -> … (the PC's own certificate)`，最近事件里有 `trusting only the PC's own certificate (pc.pem)`。

## 8. 排错

| 现象（`wan-status.txt` 或电脑日志） | 原因与处理 |
|---|---|
| `cannot reach 地址 port 端口` | 转发没通：服务器的安全组 / 防火墙没放行，frpc / ssh 没在运行，路由器转发填错，或这个 Wi-Fi 拦截了这个端口（换一个端口试） |
| `DNS: no address for …` | 域名没解析到；先用 IP 试 |
| `certificate rejected (…)` | PSP 上的 `pc.pem` 不是这台电脑现在的证书（删过 `wan-gateway.pfx`，或换了电脑）：重新「保存并导入到 PSP」 |
| 电脑日志 `closed before sending anything` 很多，PSP 上 `TLS handshake: …` | 转发的东西不是原样 TCP（例如选成了 HTTP 隧道），或者中间有东西在改数据 |
| `stream refused by the PC …` | PSP 上的密钥不是这台电脑的：重新导入 |
| 电脑日志 `cannot listen on 0.0.0.0:19295` | 本机端口被别的程序占了：换一个本机端口，转发目标也跟着改 |
| 能搜到、画面很卡 | 服务器带宽或路线不好；换近的服务器，或在「画面」页把码率上限调低 |

## 9. 安全

- 公网上暴露的是一个 TLS 端口。没有这台电脑的证书就冒充不了它；没有 256 位密钥就碰不到远程遥控服务；远程遥控自己还有配对密钥。
- 不要把 9293（远程遥控服务本身）转发到公网。
- 换证书：删掉 `%APPDATA%\PSPRemoteSteamPlay\wan-gateway.pfx`，重新「保存并导入到 PSP」。换密钥：删掉 `wan-gateway.key`，重新导入（Funnel 方式的 PSP 也要重新导入）。
- 不用了：在路由器 / 服务器上关掉转发，停掉 frpc / ssh，并删除防火墙规则：管理员命令行 `netsh advfirewall firewall delete rule name=PSPRemoteSteamPlay-WAN`。
