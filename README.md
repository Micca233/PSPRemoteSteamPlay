This is AI slop toy, use by your own risk.

# PSPRemoteSteamPlay

[English](#english) | [中文](#中文)

## English

Play your PC's Steam games on a PSP, using the PSP's own built-in **Remote Play**.

A small Windows program pretends to be a PS3. The PSP connects to it like it would to a PS3, and you see and control your PC. The PSP needs no streaming app: its firmware decodes the video. You run a tiny pairing program on the PSP once, and that's all.

### What it does

- Streams your desktop or Steam Big Picture to the PSP (H.264 + AAC). If a game is already running when the PSP (re)connects, that game gets the focus instead of Big Picture.
- PSP buttons become a virtual DualShock 4 or Xbox 360 controller (ViGEmBus).
- Optional virtual monitor with the PSP's aspect ratio, so your own screens are left alone.
- Optional virtual speaker, so the sound plays only on the PSP.
- At home: "Via Private Network". Away (any PSP on 6.60 / 6.61 with ARK, through the plugin): "Via Internet".
- Chinese and English interface (**Other → Language**).

### You need

- PSP 1000/2000/3000 or PSP Go, firmware 6.60 / 6.61, custom firmware (runs homebrew).
- Windows 10/11 64-bit with Steam.
- 2.4 GHz Wi-Fi the PSP can join (WPA2 needs ARK's wpa2psp plugin).

### Quick start

1. Download the zip from [Releases](../../releases), unzip, run `PspRemoteHost.exe`. Accept the ViGEmBus and firewall prompts.
2. Connect the PSP by USB, click **Export PSP pairing files…** and pick the PSP's drive.
3. On the PSP: **Game → Memory Stick** (PSP Go: **System Storage**) → **PSP Remote Pair**, press ✕ until it says `VERIFY OK`.
4. On the PSP: **Remote Play → Via Private Network**, pick your home Wi-Fi.

Closing the window keeps the program in the tray; quit from the tray menu. Full guides (Chinese): [user guide](docs/07-user-guide.md), [public address / tunnel setup](docs/10-self-hosted.md).

### Playing away from home (any PSP on 6.60 / 6.61 + ARK)

Pick one way on the **Internet** page, then restart the PSP (or the VSH) and use **Remote Play → Via Internet**. No PSN account needed.

- **Tailscale Funnel** (easiest): install and sign in to Tailscale on the PC, connect the PSP by USB, click **One-click setup and import to PSP**. Traffic goes through Tailscale's relay, so expect ~0.15–0.2 s extra round trip.
- **Public address** (fastest, if your home has a real public IPv4): the card checks by itself whether this PC or your router is on a public address (or behind carrier NAT, where this cannot work), fills in the address, and can open the port on the router by UPnP. Click **Save and import to PSP** and allow the firewall prompt. A changing home IP needs re-import or a DDNS name.
- **TCP tunnel** (frp, SSH, tunnel services): forward a public TCP port, unchanged, to the PC's local port (default `19295`), fill in the tunnel's address and port, click **Save and import to PSP**.
  - [frp](https://github.com/fatedier/frp): `frps.toml` = `bindPort = 7000` + `auth.token`; PC `frpc.toml` with a `type = "tcp"` proxy `localIP = "127.0.0.1"`, `localPort = 19295`, `remotePort = 29293`. Decline the firewall prompt.
  - SSH: set `GatewayPorts clientspecified` on the server, then on the PC `ssh -N -R 0.0.0.0:29293:127.0.0.1:19295 user@server`.
  - Tunnel services: use a **TCP** tunnel to `127.0.0.1:19295`, never HTTP/HTTPS.
- In the last two modes the PC does its own TLS with a self-signed certificate the PSP pins, so nothing in between can read or fake the traffic. Check from another network with `Test-NetConnection <address> -Port <port>`. Never forward port 9293 itself.

### Troubleshooting

Run **Other → Run self-test** first. For a bug report, use **Other → Export diagnostics** (the pairing key is removed) and attach it to an issue. On the PSP, `seplugins/premo_direct/wan-status.txt` shows what the Via Internet plugin did.

### Building

- Host: `dotnet build host/PspRemote.sln -c Release` (.NET 8 SDK). Tests: set `PSPREMOTE_FFMPEG` to an ffmpeg with `ddagrab`/`libx264`, then `dotnet test host/PspRemote.sln -c Release`.
- PSP parts (pairing app, plugins): `tools/setup-wsl.ps1` once (WSL Ubuntu 24.04 + pspdev), then `tools/build-psp.ps1`.
- Release zip: `tools/package.ps1` (downloads ffmpeg, ViGEmBus, SudoVDA).

### Known limits

- Latency depends heavily on Wi-Fi and the route; the PSP's Wi-Fi is old and slow. If sound stutters, pick a buffered preset in the PSP's Remote Play settings. **Controller → PSP plugin → Install or update PSP plugin…** puts a small plugin on the PSP (any model, 6.60 / 6.61 + ARK) that turns off Nagle on the button connection, so presses are sent at once; importing for Via Internet installs it too. When installing, pick the PSP storage and whether it is PSP Go system storage (ef0) or a Memory Stick (ms0).
- Tested on real hardware: PSP Go 6.60 with ARK-5, up to the v0.3.2 features. Not yet tested: other models and 6.61, the public address and tunnel modes, the Nagle change and the game focus.
- Not affiliated with Sony or Valve.

## 中文

用 PSP 自带的**远程遥控**玩电脑上的 Steam 游戏。

电脑上运行一个小程序，冒充一台 PS3。PSP 像连 PS3 一样连上它，就能看到并操作电脑。PSP 上不用装串流软件，画面由系统固件解码；只需要运行一次配对小程序。

### 能做什么

- 把桌面或 Steam 大屏幕模式串流到 PSP（H.264 + AAC）。PSP 连上（或重连）时如果游戏已经在运行，就把游戏切到前台，不再打开大屏幕。
- PSP 的按键变成虚拟 DualShock 4 或 Xbox 360 手柄（ViGEmBus）。
- 可选虚拟显示器：比例和 PSP 屏幕一样，你自己的显示器不受影响。
- 可选虚拟扬声器：声音只在 PSP 上播放。
- 在家用「经由私人网络连接」；在外面（6.60 / 6.61 + ARK 的任意 PSP，靠插件）用「经由互联网连接」。
- 界面支持中文和英文（「其它 → 界面语言」）。

### 需要

- PSP 1000/2000/3000 或 PSP Go，系统 6.60 / 6.61，已装 CFW（能运行自制程序）。
- Windows 10/11 64 位，装有 Steam。
- PSP 能连上的 2.4 GHz Wi-Fi（WPA2 需要 ARK 自带的 wpa2psp 插件）。

### 快速开始

1. 从 [Releases](../../releases) 下载 zip，解压，运行 `PspRemoteHost.exe`，同意 ViGEmBus 和防火墙的提示。
2. PSP 用 USB 连电脑，点「导出 PSP 配对文件…」，选 PSP 的盘符。
3. PSP 上「游戏 → Memory Stick」（PSP Go 是「主机内存」）→ **PSP Remote Pair**，按 ✕，看到 `VERIFY OK`。
4. PSP 上「远程遥控 → 经由私人网络连接」，选家里的 Wi-Fi。

关掉窗口程序会留在托盘里；要退出用托盘菜单。详细说明：[使用说明](docs/07-user-guide.md)、[公网地址 / 内网穿透配置教程](docs/10-self-hosted.md)。

### 在外面玩（6.60 / 6.61 + ARK 的任意 PSP）

在「经由互联网」页选一种方式，然后重启 PSP（或重启 VSH），用「远程遥控 → 经由互联网连接」。不需要 PSN 账号。

- **Tailscale Funnel**（最省事）：电脑装好并登录 Tailscale，PSP 用 USB 连上，点「一键设置并导入到 PSP」。数据经 Tailscale 中继，一个来回多 0.15–0.2 秒左右。
- **公网地址**（最快，家里有真公网 IPv4 时）：卡片会自动检测这台电脑或路由器是不是公网地址（运营商 NAT 时用不了，会提示），自动填好地址，还能用 UPnP 在路由器上开端口。点「保存并导入到 PSP」，防火墙提示选放行。家里 IP 会变的话要重新导入，或者用 DDNS 域名。
- **内网穿透**（frp、SSH、穿透服务）：把一个公网 TCP 端口原样转发到电脑的本机端口（默认 `19295`），填穿透的地址和端口，点「保存并导入到 PSP」。
  - [frp](https://github.com/fatedier/frp)：`frps.toml` 写 `bindPort = 7000` 和 `auth.token`；电脑的 `frpc.toml` 配一个 `type = "tcp"` 的代理，`localIP = "127.0.0.1"`、`localPort = 19295`、`remotePort = 29293`。防火墙提示选取消。
  - SSH：服务器设 `GatewayPorts clientspecified`，电脑上运行 `ssh -N -R 0.0.0.0:29293:127.0.0.1:19295 用户名@服务器`。
  - 内网穿透服务：选 **TCP** 隧道到 `127.0.0.1:19295`，不要选 HTTP/HTTPS。
- 后两种方式由电脑自己加密，PSP 只认这台电脑的自签证书，中间谁也看不到、冒充不了。可以在另一个网络里用 `Test-NetConnection 地址 -Port 端口` 检查。不要把 9293 端口本身转发出去。

### 出问题

先点「其它 → 运行自检」。报告问题时用「其它 → 导出诊断包」（已去掉配对密钥），附在 Issue 里。PSP 上的 `seplugins/premo_direct/wan-status.txt` 记录了经由互联网插件做了什么。

### 构建

- 电脑端：`dotnet build host/PspRemote.sln -c Release`（.NET 8 SDK）。测试：把 `PSPREMOTE_FFMPEG` 指向带 `ddagrab`/`libx264` 的 ffmpeg，再 `dotnet test host/PspRemote.sln -c Release`。
- PSP 端（配对程序、插件）：先运行一次 `tools/setup-wsl.ps1`（WSL Ubuntu 24.04 + pspdev），再 `tools/build-psp.ps1`。
- 发布包：`tools/package.ps1`（会下载 ffmpeg、ViGEmBus、SudoVDA）。

### 已知限制

- 延迟很依赖 Wi-Fi 和线路，PSP 的无线网卡又老又慢。声音断续时，在 PSP 的远程遥控设定里选带缓冲的档。「手柄 → PSP 插件 → 安装或更新 PSP 插件…」会在 PSP 上装一个小插件（任意机型，6.60 / 6.61 + ARK），关掉按键连接的 Nagle，按键立即发出；经由互联网的导入也会装它。安装时要选 PSP 的存储，以及它是 PSP Go 主机内存（ef0）还是记忆棒（ms0）。
- 实机测过的：PSP Go 6.60 + ARK-5，到 v0.3.2 的功能。还没测的：其它机型和 6.61、公网地址和内网穿透方式、关 Nagle、游戏切前台。
- 与索尼、Valve 无关。

## Credits

- Protocol logic ported from [Open-RP](https://github.com/shoobyban/open-rp) (GPLv2+); PS3-side research from [PsOldRemotePlay](https://github.com/dsdmsa/PsOldRemotePlay).
- [SudoVDA](https://github.com/SudoMaker/SudoVDA) virtual display driver (from the [Apollo](https://github.com/ClassicOldSong/Apollo) installer), [ViGEmBus](https://github.com/nefarius/ViGEmBus), [FFmpeg](https://ffmpeg.org), [NAudio](https://github.com/naudio/NAudio), [Mbed TLS](https://github.com/Mbed-TLS/mbedtls), [pspdev](https://github.com/pspdev).

## License

[GPL-2.0-or-later](LICENSE). The protocol code is ported from Open-RP (GPLv2+), so the project must stay under the GPL. Bundled third-party parts (FFmpeg, ViGEmBus, SudoVDA, Mbed TLS, pspdev libraries) keep their own licenses.

[GPL-2.0-or-later](LICENSE)。协议部分移植自 GPLv2+ 的 Open-RP，所以整个项目必须保持 GPL。随附的第三方组件（FFmpeg、ViGEmBus、SudoVDA、Mbed TLS、pspdev 库）仍按各自的许可证。

[Changelog](docs/CHANGELOG.md)
