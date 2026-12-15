# FurtherAgent Lite

Lite 是独立的 Android 应用（包名 `top.fennecmomo.furtheragent.lite`），配合 Windows 上的 `codex-lite` 接入端使用。原版可同时安装。Lite 不接受普通桌面接入端的授权码。

## 首次使用

1. 在 Windows 安装 .NET 10 和 Codex CLI。把整个接入端目录保留在本地，双击 `Start-CodexLite.cmd`。脚本优先查找 PATH 下的 codex.exe，再查找 npm 的 Codex 安装目录。也可运行 `Start-CodexLite.cmd --start "D:\Tools\codex.exe"`。
2. 首次按提示登录，可以使用桌面端同一个 ChatGPT 账号。Lite 有自己的登录目录，不复制桌面登录凭据。保持该窗口运行，记录它显示的专用授权码。无需打开 Codex Desktop。
3. 安装 Lite APK，点「连接设备」，填入专用授权码。首次选择工作区，可选电脑上已有的项目目录，或输入电脑上的绝对路径。项目名来自本机 Codex 目录建议，未列出的目录可以手动输入。
4. 再次启动会尝试恢复上次选择。右上角「设置」可切换工作区、调整模型和思考强度、清理缓存或新建对话。新建会替换该工作区当前的绑定，旧记录仍在电脑上，应用中没有历史会话列表。
5. 说话时按住麦克风，松手保留草稿，点发送才会发出。语音设置和设备配对需在 Lite 内单独完成。

## 运行边界

- Windows 端使用独立身份与附件目录。请保留 `%LOCALAPPDATA%\FurtherAgent\Lite`，其中 `codex\lite-sessions.json` 保存工作区映射。不要把此目录随程序分发。
- 每个打开的对话由接入端持有 CLI stdio 进程。切换工作区、退出手机应用不会主动停止电脑任务。接入端退出会结束这些子进程，请先等待任务完成。重启后按已保存的 ID 恢复对话，不自动重发消息。当前版本接入端会保留已打开的会话实例至退出，最多 128 个。
- 桌面与 Lite 各自保存会话、配置、登录状态和配对信息。使用同一账号会共用额度，指向同一个目录时会改动同一批文件。
- 使用 FurtherAgent 内置中继和局域网连接。在右上角「设置 → 检查更新」使用 [Lite 更新清单](https://bridge.fennecmomo.top/files/updates/android-lite/latest.json)。首次授权安装后，若 Android 重启了应用，请再进一次检查更新。请勿填入普通版清单。

## 构建

使用 PowerShell 7、.NET 10 SDK、MAUI Android、JDK 21 和 Android SDK。在仓库根目录执行以下命令，先设置 ANDROID_HOME 和 JAVA_HOME。

```powershell
./scripts/Publish-Android.ps1 -Lite
dotnet publish src/FurtherAgent.Host -c Release -o artifacts/lite-host
Copy-Item scripts/Start-CodexLite.cmd artifacts/lite-host
./artifacts/lite-host/Start-CodexLite.cmd --probe
dotnet run --project tests/FurtherAgent.SmokeTests -c Release -- --codex-lite-checks
```

CLI 检查需能定位 codex.exe，可设置 `FURTHERAGENT_CODEX_EXECUTABLE`。检查使用临时目录，不发起模型请求。APK 默认使用打包机的 Android 开发签名。
