# 新版 Codex Desktop 的共享 App Server

主版需要连接正在执行原会话的 Codex 才能追加指令、停止任务和修改会话模型。新版 Windows 桌面可以与 FurtherAgent 接入端共用同一个本机 Codex App Server。已有可用实时管道的旧桌面可继续使用，旧管道仅支持空闲时修改模型。Lite 使用独立会话，无需这些设置。

## B 上首次启用

1. 在运行 Codex 的电脑 B 上将 FurtherAgent 更新至 0.18.11 或更新版本。Windows 控制端也更新至 0.18.11 或更新版本，手机普通版更新至 0.14.12 或更新版本。
2. 等原任务完成，从托盘退出普通方式启动的 Codex Desktop。FurtherAgent 可以保持运行。启动按钮不会关闭已有的 Codex 进程。
3. 在 B 的 FurtherAgent 打开「设置 → 共享本机 Agent」，选择「Codex 桌面」，点「启动实时 Codex」。待桌面打开后开启共享。已在共享的设备可保留原连接。
4. 在控制端重新打开原会话。空闲时点「发送」开始新一轮，执行中点「追加指令」将内容交给当前轮次。追加成功后会直接出现在对话中，模型在能接收指令时处理。需要终止当前任务时点「停止」，Mini 使用输入框旁的方形按钮。会话模型从后续轮次生效。

从 0.18.11 起，只有历史和原生队列可用时，主版保留历史查看，按可获取的执行记录显示状态，禁止发送、停止和修改模型。无法确认执行情况时显示「只读历史」。FurtherAgent 不会将新消息转去排队，也不会清空或重发旧队列内容。连接旧接入端时同样需要在 B 上启用实时接口。

## 用脚本启动

如需同时启动两个程序，等任务完成后，从托盘退出 Codex Desktop 和 FurtherAgent。用同一个 Windows 用户运行以下脚本，将路径换成已更新的 FurtherAgent 可执行文件。

```powershell
./scripts/Start-CodexSharedDesktop.ps1 -FurtherAgentExecutable 'D:/FurtherAgent/Client/FurtherAgent.Client.exe'
```

脚本使用当前 Microsoft Store 的 Codex Desktop。其他安装目录可以使用 `-CodexDesktopExecutable` 指向安装中的 `ChatGPT.exe`。脚本启动一个本机回环 App Server，让新启动的 Codex Desktop 与 FurtherAgent 继承同一个地址。保持原有 Codex 用户数据和 FurtherAgent 配对配置，在 FurtherAgent 窗口里按原方式开启共享。

已有后台启动方式的 B 也可以传入 `FurtherAgent.Host.exe`。脚本会以 Codex 模式启动后台接入端，并打印进程 ID 及包含配对信息的本机日志路径。使用自定义设备名或身份文件时，保持原有 `FURTHERAGENT_NAME` 和 `FURTHERAGENT_IDENTITY_FILE` 设置。

脚本默认监听 `127.0.0.1:47338`。端口被占用时，先确认是否已有共享 App Server。该入口供 B 本机的两个应用使用，请勿在路由器、防火墙或中继上开放此端口。

## 重启和退回普通方式

只重启 FurtherAgent 时，可以沿用原来的快捷方式。启动器在 `%LOCALAPPDATA%\FurtherAgent\CodexShared\desktop.json` 记录本机进程和端口。重新打开 Codex Desktop 时用「启动实时 Codex」或上述脚本，启动器会核对原服务进程、启动时间、用户会话、配置目录和回环端口，符合条件时复用原服务。

退回普通方式前，等任务完成并退出两个应用，再关闭与启动记录一致的共享 App Server。通过普通入口启动的 Codex Desktop 如未提供实时管道，FurtherAgent 将只提供历史查看。

已有经过认证的本机 WebSocket App Server 可以让 FurtherAgent 进程继承 `FURTHERAGENT_CODEX_APP_SERVER_WS_URL`。该服务需要令牌时，通过 `FURTHERAGENT_CODEX_APP_SERVER_TOKEN_FILE` 提供本机令牌文件。Codex Desktop 的普通本机 WebSocket 连接使用 `CODEX_APP_SERVER_WS_URL`，它与 FurtherAgent 应指向同一个服务。

共享方式使用 Codex App Server 的 WebSocket 协议。已用本机同版本运行时和隔离连接验证原会话复用、结束事件、历史分页、审批广播，以及中途加入后补收已有审批。Microsoft Store 图形界面的整套启动、环境继承及真实任务仍需在 B 上验收。[Codex App Server 协议](https://learn.chatgpt.com/docs/app-server#protocol)
