# FurtherAgent Lite

Lite 是独立的 Android 应用（包名 `top.fennecmomo.furtheragent.lite`），配合 Windows 上的 `codex-lite` 接入端使用。原版可同时安装。Lite 不接受普通桌面接入端的授权码。

## 首次使用

1. 在 Windows 安装 .NET 10 和 Codex CLI。把整个接入端目录保留在本地，双击 `Start-CodexLite.cmd`。脚本优先查找 PATH 下的 codex.exe，再查找 npm 的 Codex 安装目录。也可运行 `Start-CodexLite.cmd --start "D:\Tools\codex.exe"`。
2. 默认按提示独立登录，也可按下文复用本机登录。请勿把桌面登录文件复制到 Lite，旧副本在另一边续期后可能失效。保持该窗口运行，记录它显示的专用授权码。无需打开 Codex Desktop。
3. 安装 Lite APK，点「连接设备」，填入专用授权码。首次选择工作区，可选电脑上已有的项目目录，或输入电脑上的绝对路径。项目名来自本机 Codex 目录建议，未列出的目录可以手动输入。
4. 再次启动会按设备恢复已加入的工作区和上次选择。如果某个工作区不可用，可在右上角「设置 → 选择工作区」重新选择。设备暂时离线时，开启自动恢复的连接会继续重试。
5. 说话时按住麦克风，松手保留草稿，点发送才会发出。语音设置和设备配对需在 Lite 内单独完成。

## 切换和移除工作区

- 从 Lite 0.1.5 起，通过「设置 → 选择工作区」加入其他工作区。新加入的工作区会自动选中，重复选择会回到已有对话。每个工作区对应一段当前对话。
- 点顶部工作区名称展开列表，带 ✓ 的一行是当前工作区。点名称立即切换，点菜单外或按返回键收起。每台设备最多同时连接 10 个工作区。
- 应用保持运行且网络正常时，列表中其他会话仍会接收更新。切换保留阅读位置、文字草稿和待发附件。连接中断后，Lite 会恢复各自的订阅，不会重发消息。系统结束应用进程后需要重新同步，文字草稿保留，待发附件需要重新选择。
- 点工作区右侧的 ×，核对完整路径后确认移除。该工作区将从这台手机的列表中移除并停止接收提醒，电脑上的对话和运行中的任务不受影响。移除当前项会切到相邻项，移除最后一项后仍保持设备连接。之后可从「选择工作区」再次加入。

## 在 Windows 复用本机 Codex 登录

从接入端 0.18.10 起支持手动启用。仅适用于同一 Windows 用户、同一 NTFS 卷，且桌面 Codex 使用文件登录缓存。会话、设置、配对和文件目录仍各自独立。

1. 等待 Lite 任务结束，退出 Lite 接入端。确认桌面 Codex 已登录。若设置了 `CODEX_HOME`，接入端启动时也要指向该桌面配置目录。
2. 在 `%LOCALAPPDATA%\FurtherAgent\Lite` 中，若已有 `codex\auth.json` 且尚未启用共享，先将这份独立登录移到自己的非公开备份目录。只移动 Lite 的旧文件，不移动桌面登录。不要把登录文件、配对身份或备份放进仓库或更新包。
3. 在 `%LOCALAPPDATA%\FurtherAgent\Lite` 下新建名为 `use-desktop-login` 的空文件（无扩展名），启动接入端。在手机模型设置里检查账号限额，无需发消息。
4. 接入端通过硬链接让 CLI 读取同一个登录文件。桌面端更换文件后，打开或发送前会核对文件标识，空闲时重新打开原对话。不会中止正在执行的任务。若桌面退出登录或 Lite 侧另行替换了登录，接入端会提示检查登录，避免用旧文件覆盖任何一侧。

共享期间只在桌面 Codex 登录或退出。需要改回独立登录时，先停止接入端。确认是共享链接后，移除 Lite 侧的 `codex\auth.json` 链接、`codex\.desktop-login-id` 和 `use-desktop-login`，再启动脚本按提示登录。不要删除桌面 Codex 的文件。若双方文件标识不同，先分别保留并确认所需账号。

## 新建对话和故障恢复

- 在「设置 → 新建对话」确认后，只替换当前工作区的绑定。成功打开新对话后，未发送的文字会保留在输入框。附件与原对话绑定，需要先发送或移除。旧记录留在电脑上，Lite 内没有旧会话列表。
- 新建前请等待当前任务结束并处理审批。遇到额度限制或服务繁忙，可以直接新建对话，也可以稍后手动继续。点「继续任务」会开启新一轮，点「刷新状态」只更新会话内容。
- 其他设备仍然打开的旧对话会进入只读状态。可先复制草稿，再从「选择工作区」重新进入当前对话。发送结果未知时先核对最新记录，客户端不会自动重发。
- 从 Lite 0.1.3 起，执行失败时输入框上方会显示原因。点原因或「详情」查看处理建议。登录过期时请在电脑上重新登录相应的 Codex 账号，无需重新配对。历史错误会保留到下一轮，刷新和点通知都不会重发。
- 在系统设置中允许 Lite 通知并打开「会话结果提醒」。手机保持连接时，退到后台或查看其他工作区也能收到失败提醒，点开可回到相应对话。接入端 0.18.10 支持跨工作区提醒，旧版只可根据当前对话从执行中变为失败的状态判断。系统终止连接期间不保证收到通知。

## 运行边界

- Windows 端使用独立身份与附件目录。请保留 `%LOCALAPPDATA%\FurtherAgent\Lite`，其中 `codex\lite-sessions.json` 保存工作区映射。不要把此目录随程序分发。
- 每个打开的对话由接入端持有 CLI stdio 进程。切换工作区、退出手机应用不会主动停止电脑任务。接入端退出会结束这些子进程，请先等待任务完成。接入端最多保留 128 个会话实例，新建对话时会释放被替换的旧实例。
- 桌面与 Lite 各自保存会话、配置和配对信息。使用同一账号会共用额度，指向同一个目录时会改动同一批文件。
- 使用 FurtherAgent 内置中继和局域网连接。在右上角「设置 → 检查更新」使用 [Lite 更新清单](https://bridge.fennecmomo.top/files/updates/android-lite/latest.json)。下载中断后重新检查可尝试续传。首次允许安装后若回到首页，重新进入更新页点「继续安装」。应用会再次检查下载文件、包名、版本和签名。若提示签名不同，请用原签名重新打包，卸载会丢失本机连接和草稿。

## 构建

使用 PowerShell 7、.NET 10 SDK、MAUI Android、JDK 21 和 Android SDK。在仓库根目录执行以下命令，先设置 ANDROID_HOME 和 JAVA_HOME。

```powershell
./scripts/Publish-Android.ps1 -Lite
dotnet publish src/FurtherAgent.Host -c Release -o artifacts/lite-host
Copy-Item scripts/Start-CodexLite.cmd artifacts/lite-host
./artifacts/lite-host/Start-CodexLite.cmd --probe
dotnet run --project tests/FurtherAgent.SmokeTests -c Release -- --codex-lite-checks
```

CLI 检查需能定位 codex.exe，可设置 `FURTHERAGENT_CODEX_EXECUTABLE`。检查使用临时目录，不发起模型请求。Lite 与普通版共用[固定的发布签名](Android-Signing.md)，包名和更新清单保持独立。
