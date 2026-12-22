# Android 发布签名

普通版 0.14.10 和 Lite 0.1.3 的线上 APK 使用同一张签名证书。两个包名和更新渠道保持独立。项目在 `src/FurtherAgent.Android/FurtherAgent.Android.csproj` 的 `FurtherAgentSignerSha256` 中保存公开证书指纹。该指纹用于核对身份，签名时仍需原始私钥。

## 在原打包电脑核对

在仓库根目录运行以下命令，只检查密钥库，不生成 APK，也不上传文件。

```powershell
./scripts/Publish-Android.ps1 -CheckSigningOnly
```

脚本使用 JDK 21 的 keytool，可通过 `JAVA_HOME` 或 `-JavaSdkDirectory` 指定 JDK 目录。未指定时也会检查项目的 `artifacts/android-tools/jdk21`。密钥库必须已存在，条目类型为 `PrivateKeyEntry`，且叶证书 SHA-256 与项目记录一致。

在 Windows 上构建 Android 普通版或 Lite 的 Release 包时，按以下顺序选择签名。选中的密钥不匹配时停止，避免误用其他签名。

1. 显式指定的 `FURTHERAGENT_ANDROID_KEYSTORE` 和对应口令。
2. FurtherAgent 专用副本 `%LOCALAPPDATA%\FurtherAgent-Signing\debug.keystore`。
3. 原打包机的 `%LOCALAPPDATA%\Xamarin\Mono for Android\debug.keystore`。

核验通过后，请妥善保留原件，在仓库以外的私密目录做加密备份。不要把密钥库、私钥或口令提交到 Git、发进聊天或放进公开更新目录。只在家里电脑发布时，其他电脑无需持有私钥。

## 指定原密钥库或换电脑

如需从另一台 Windows 电脑签名，通过受保护的私有渠道移交原始 Xamarin 密钥库，将副本保存到上述专用目录，限制目录访问权限，再执行签名检查。原始副本沿用 SDK 的默认别名 `androiddebugkey` 和口令，无需覆盖其他项目共用的 Xamarin 文件。Debug 构建保持原设置。

如果使用自定义路径、别名或口令，在目标机的发布进程中配置下列环境变量。不要将口令写进脚本或命令行历史。

| 变量 | 用途 |
| --- | --- |
| `FURTHERAGENT_ANDROID_KEYSTORE` | 仓库外的原密钥库绝对路径 |
| `FURTHERAGENT_ANDROID_KEY_ALIAS` | 密钥别名，默认 `androiddebugkey` |
| `FURTHERAGENT_ANDROID_STORE_PASSWORD` | 指定密钥库时使用的库口令 |
| `FURTHERAGENT_ANDROID_KEY_PASSWORD` | 私钥口令与库口令不同时设置 |

核对通过后沿用原打包命令，普通版运行 `./scripts/Publish-Android.ps1`，Lite 加 `-Lite`。提供 Android SDK 和 JDK 21 路径。项目还会用 Android SDK 的 apksigner 校验 Release APK，证书不符时停止交付。纯编译和 Debug 开发不要求这把私钥。

如果发现不匹配，先找原打包机或备份，不要重建密钥库、修改预期指纹、卸载手机应用或清空数据。Android 覆盖更新会核对现装应用和更新包的签名。已经装过其他签名的手机，需要先核实该设备原来的安装来源和数据迁移需求。
