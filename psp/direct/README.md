# PSP 6.60 / 6.61（任意机型 + ARK）：「经由互联网连接」改接和手柄关 Nagle 插件

`premo_direct.prx` 关掉远程遥控手柄连接的 Nagle（每次按下 / 松开立即发出，局域网也有用），并把原生菜单的「经由互联网连接」接到私人网络的流程、单播到指定地址。每处改动前逐字节核对；6.61 的 `premo_plugin.prx` 在所有改动点上和 6.60 PSP Go 的相同，认不出的映像跳过并写进 `status.txt`。实机只在 PSP Go 6.60 上验证过。插件自己找所在目录：有 `ef0:/seplugins/premo_direct/premo_direct.prx` 就用 `ef0:`（PSP Go 主机内存），否则用 `ms0:`（记忆棒，任意机型，含 PSP Go 的 M2）。只要关 Nagle：PspRemoteHost「手柄」页「PSP 插件」→「安装或更新 PSP 插件…」。不含索尼固件，不刷 flash，不改 cIPL，不处理 PSN 账号或密码。两种用法：

- **在外面玩（推荐）**：同目录放 `wan.txt`、`premo_wan.prx`、`roots.pem`，目标是 PSP 自己身上的 WAN 桥接模块（先用 `127.0.0.1`，桥接模块自检后可能改成 PSP 自己的 Wi-Fi 地址），经 Tailscale Funnel 连回家。设置见 `docs/09-wan.md`；PspRemoteHost 设置窗口的「经由互联网」页会把这些文件写好。
- **局域网直连**（下面的步骤）：没有 `wan.txt` 时读 `host.txt`，直连同一 Wi-Fi 里的电脑。不要将 9293 映射到公网。

1. 先用现有配对程序配好 Windows 主机，确认原来的「经由私人网络连接」能出画面，再退出远程遥控。记下电脑接入此网络的 IPv4，不是路由器地址。
2. 把包里的 `seplugins/premo_direct/` 复制到 PSP 存储的同名位置（PSP Go 主机内存或记忆棒）。把 `host.example.txt` 另存为同目录的 `host.txt`（不要变成 `.txt.txt`），把示例替换成电脑的实际 IPv4。只写一行数字和点，不加端口，不用 UTF-8 BOM。本版支持 `10.x.x.x`、`172.16–31.x.x`、`192.168.x.x`。
3. 在 ARK 已使用的 `PLUGINS.TXT` **追加**一行，不要覆盖原文件，也不要启用在 GAME / always：

   `vsh, ef0:/seplugins/premo_direct/premo_direct.prx, on`

   文件放在记忆棒上时写 `vsh, ms0:/seplugins/premo_direct/premo_direct.prx, on`。

4. 重启 VSH，打开「远程遥控 → 经由互联网连接」，选择能到达电脑的 Wi-Fi。无需输入 PSN 账号。`status.txt` 的 `Direct route installed` 仅表示菜单改接已装入，不表示已连通。目标是看到 Windows 桌面第一帧，并能用 PSP 按键操作。
5. 验证选择项独立：退出后，把 `host.txt` 暂改为你确认未分配的同子网 IPv4，重启 VSH。点「经由互联网连接」应无法找到主机；退出后点「经由私人网络连接」应仍能通过广播放出画面。测试后改回电脑地址，重启 VSH。

若出现 PSN 登录页，不要登录；若死机、黑屏或超时，记录你点的选项、屏幕提示或错误码、电脑日志中同一时刻是否看到搜索和会话，以及 `seplugins/premo_direct/status.txt` 的内容。不需要发送 PSN 账号、配对密钥或整份配置。

回退：在 ARK 插件管理器禁用该插件，或把追加行末尾的 `on` 改为 `off`，再重启 VSH。插件仅修改本次载入的 PREMO 内存。若 XMB 启动受影响，使用 ARK Recovery 禁用该插件。

从源码构建：`tools/build-psp.ps1`（在 WSL 的 pspdev 里编译，产物在 `build/psp/seplugins/premo_direct/`）。插件只针对 6.60 / 6.61 已核对的调用点；固件或调用指令不符时不改写。
