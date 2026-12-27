# Codex 主版的普通启动与可选共享入口

## 日常使用

从 Windows 接入端 0.18.13 起，照常打开官方 Codex 即可。已有后台接入端的电脑保留原配对和启动方式。使用窗口共享时，在 FurtherAgent 的「设置 → 共享本机 Agent」选择「Codex 桌面」，点「开启共享」。Lite 仍使用自己的 CLI 和会话目录。

| 原会话的情况 | 控制端可以做什么 |
| --- | --- |
| 空闲且没有其他进程占用 | 读历史、查看模型列表、发送和修改设置。浏览不会申请写入权。 |
| 当前任务由本机 FurtherAgent 接入端启动 | 在同一轮直接追加、停止、处理已接入的审批和问题，或修改会话模型。断开控制端不会终止运行中的任务。 |
| 普通桌面或其他 Codex 进程持有会话 | 跟读已保存的消息和执行状态。此时由原入口控制，远端不能直接发送、停止、审批或修改设置。 |
| 原进程释放会话 | 正在查看的控制端自动恢复操作，通常在下次同步时生效。原草稿仍需手动发送。 |

桌面可能继续持有已切走的会话。停留在别的页面、任务完成和释放会话是不同的事件。跟读依赖 Codex 保存进度，部分文字要等到一段输出完成后才能看到。接入端从不删除锁文件，不重放未确认消息，也不把消息转入 Codex 队列。

使用普通入口时，接入端在本机用同一用户的 Codex 运行时读取记录。只有显式操作需要时才恢复原 ID，任务和原生确认结束后退订并关闭自己的写入进程。即时卸载设置只作用于该进程，不修改用户的 Codex 配置。新建空会话在 FurtherAgent 中可重新选择。官方侧栏可能到发出第一条消息后才收录。

运行时优先使用已有的 `FURTHERAGENT_CODEX_EXECUTABLE`，再查找正在运行的桌面、当前用户的 Store 安装、其他可用 CLI 或 PATH。旧桌面提供的实时 IPC 仍可使用。只支持历史和队列的旧接入端仍需升级。

## 需要与桌面同时控制原会话时

1. 如果确实需要同时操作桌面持有的会话，可选用共享 App Server。建议运行 Codex 的电脑 B 使用 FurtherAgent 0.18.13 或更新版本。Windows 控制端至少使用 0.18.11，手机普通版至少使用 0.14.12。
2. 等原任务完成，从托盘退出普通方式启动的 Codex Desktop。FurtherAgent 可以保持运行。启动按钮不会关闭已有的 Codex 进程。
3. 在 B 的 FurtherAgent 打开「设置 → 共享本机 Agent」，选择「Codex 桌面」，点「启动实时 Codex（可选）」。待桌面打开后开启共享。已在共享的设备可保留原连接。
4. 在控制端重新打开原会话。空闲时点「发送」开始新一轮，执行中点「追加指令」将内容交给当前轮次。追加成功后会直接出现在对话中，模型在能接收指令时处理。需要终止当前任务时点「停止」，Mini 使用输入框旁的方形按钮。会话模型从后续轮次生效。

这个入口会改变桌面使用的后台。若 Skydive 或侧栏刷新异常，优先使用上面的普通启动方式。

## 用脚本启动

如需同时启动两个程序，等任务完成后，从托盘退出 Codex Desktop 和 FurtherAgent。用同一个 Windows 用户运行以下脚本，将路径换成已更新的 FurtherAgent 可执行文件。

```powershell
./scripts/Start-CodexSharedDesktop.ps1 -FurtherAgentExecutable 'D:/FurtherAgent/Client/FurtherAgent.Client.exe'
```

脚本使用当前 Microsoft Store 的 Codex Desktop。其他安装目录可以使用 `-CodexDesktopExecutable` 指向安装中的 `ChatGPT.exe`。脚本让新启动的 Codex Desktop 使用本机回环 App Server。FurtherAgent 核对启动记录后连接同一个服务。原有 Codex 用户数据和 FurtherAgent 配对配置保持不变。

已有后台启动方式的 B 也可以传入 `FurtherAgent.Host.exe`。脚本会以 Codex 模式启动后台接入端，并打印进程 ID 及包含配对信息的本机日志路径。使用自定义设备名或身份文件时，保持原有 `FURTHERAGENT_NAME` 和 `FURTHERAGENT_IDENTITY_FILE` 设置。

脚本默认监听 `127.0.0.1:47338`。端口被占用时，先确认是否已有共享 App Server。该入口供 B 本机的两个应用使用，请勿在路由器、防火墙或中继上开放此端口。

## 重启和退回普通方式

只重启 FurtherAgent 时，可以沿用原来的快捷方式。启动器在 `%LOCALAPPDATA%\FurtherAgent\CodexShared\desktop.json` 记录本机进程和端口。重新打开 Codex Desktop 时用「启动实时 Codex」或上述脚本，启动器会核对原服务进程、启动时间、用户会话、配置目录和回环端口，符合条件时复用原服务。

退回普通方式时，等桌面任务结束，退出专用入口启动的桌面，再从官方入口打开 Codex。新版接入端会放开已经没有人使用的空闲订阅，并在原共享桌面退出后重新检查连接方式。旧版脚本启动的后台可能仍需约一分钟才会释放最后的会话。若曾手工设置固定的共享服务地址，请先从接入端的启动配置中移除该覆盖并重启接入端。

已有经过认证的本机 WebSocket App Server 可以让 FurtherAgent 进程继承 `FURTHERAGENT_CODEX_APP_SERVER_WS_URL`。该服务需要令牌时，通过 `FURTHERAGENT_CODEX_APP_SERVER_TOKEN_FILE` 提供本机令牌文件。Codex Desktop 的普通本机 WebSocket 连接使用 `CODEX_APP_SERVER_WS_URL`，它与 FurtherAgent 应指向同一个服务。

共享方式使用 Codex App Server 的 WebSocket 协议。已用本机同版本运行时和隔离连接验证原会话复用、结束事件、历史分页、审批广播，以及中途加入后补收已有审批。Microsoft Store 图形界面的整套启动、环境继承及真实任务仍需在 B 上验收。[Codex App Server 协议](https://learn.chatgpt.com/docs/app-server#protocol)
