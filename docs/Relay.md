# FurtherAgent Linux 中继包

这个包是中继服务 `FurtherAgent.Server`，不是 Hermes 接入端 `FurtherAgent.Host`。
Linux x64 自包含发布，包含 .NET / ASP.NET Core 运行时；不要求服务器安装 .NET 10。
从 Windows 和接入端 0.18.9、Android 0.14.11、Lite 0.1.2 起，内置中继使用 `https://furtheragent.fennecmomo.top` 和 WSS。升级时保留原固定 IP 对应的身份、配对和局域网信任记录。HTTPS 不可用时不会自动退回明文。中继的 HTTP 入口可能仍在服务旧客户端，更新两端后再考虑调整服务器入口。

上线时分别检查 `/health`、WebSocket 配对和只读打开会话。配对与留言接口应直接返回结果，客户端不会跟随重定向。使用 HTTPS 时中继仍然可见转发内容。

## 本机临时启动验证

先校验收到包的 SHA256，解压到新目录，不覆盖已有服务。解压后执行：

```bash
chmod +x FurtherAgent.Server
./FurtherAgent.Server --urls http://127.0.0.1:47320
```

启动前检查 47320 是否被占用；如被占用，停止本轮验证并报告，不终止其他进程。
另一个终端调用：

```bash
curl --fail --silent --show-error http://127.0.0.1:47320/health
```

预期返回 `status: ok`、`mode: relay`。`softwareVersion` 显示当前中继程序版本。
结束临时验证时，对自己启动的前台进程使用 Ctrl+C / SIGTERM。
这个步骤只验证中继启动，不连接 Hermes，不执行 Agent，不修改系统服务或公网路由。

## HTTPS 入口

需要确定专用 HTTPS 域名及现有反向代理/隧道的管理方式，再添加指向本机 47320 的路由。
代理应支持 WebSocket Upgrade，保持长连接，空闲超时大于心跳间隔（建议至少 75 秒）。
客户端使用受信任的证书，不通过关闭证书校验来绕过错误。只暴露中继入口，Hermes 8642 继续保持回环。

当前中继拒绝含 Origin 的 WebSocket 请求，面向 FurtherAgent 桌面/接入端客户端，不是浏览器控制面。
若反向代理或访问控制层要求浏览器登录，现有客户端不会完成这个登录流程；路由配置需与原生客户端相容。
当前限流按 TCP 对端地址计数；反向代理后可能聚合为同一地址，不据此声称生产级多租户限流。

HTTPS 健康检查成功只证明普通 HTTP 路由可达；还要让接入端和 WPF 实际配对，验证 /host、/join、/control 的 WebSocket 长连接。

部署完成后：

- HTTPS 入口供新版客户端和接入端使用，使用相同域名的旧版也可继续连接。
- `HERMES_API_URL` 是接入端访问 Hermes 的本机 API 地址，通常为 `http://127.0.0.1:8642`。Hermes API key 只用于这一段。

## 公网 HTTP IP 直连

旧版本可能直接访问公网固定 IP，此时配对和中继转发使用明文。新部署只需将受信任的 HTTPS 入口转发到回环监听，无需开放公网 HTTP 端口。保留现有运行用户和 `FURTHERAGENT_MAILBOX_ROOT`，继续使用原留言数据目录。

迁移时沿用已有的 `FURTHERAGENT_IDENTITY_FILE` 或默认身份，逐步升级接入端与客户端。用原配对码连接，加载一次只读会话列表并检查留言状态。确认所有使用方都已迁移后，再安排收回原公网 HTTP 入口。

## 可选持久服务

完成临时启动和网络路径验证后，可使用包内 `furtheragent-relay.service` 用户服务模板。
模板程序目录是 `~/.local/share/furtheragent-relay`，与 Hermes 接入端目录分开。
安装服务及设置登录外常驻应按实际服务器的用户服务管理方式处理，不修改 Hermes 服务。

中继重启会清空内存中的在线登记、会话和连接票据。使用固定身份的 B 重新登记后，A 可继续使用原授权码。中继重启只涉及中继进程，Hermes 接入端有任务运行时应避免重启接入端本身。

中继拥有转发内容的可见性，当前尚无端到端加密；授权码是控制凭据，不应公开发布。
