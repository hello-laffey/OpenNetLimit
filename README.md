# OpenNetLimit · 个人版

基于 [SysAdminDoc/OpenNetLimit](https://github.com/SysAdminDoc/OpenNetLimit) 的 [Windows 自用分支](https://github.com/hello-laffey/OpenNetLimit)，保留简体中文 WPF 界面、后台服务、SQLite 历史和 `onl` 命令行。不是上游官方发行包。

## 先选运行方式

| 方式 | 适合 | 行为 |
| --- | --- | --- |
| 仅监控 `-MonitorOnly` | 先查清谁在上传 | 使用 Windows ETW 统计 TCP/UDP 流量，支持历史和告警。不加载 WinDivert，不拦截，不执行限速、阻断或配额。ETW 启动失败会提示，不会切换到驱动。 |
| 完整模式（不传参数） | 需要限制或阻断应用 | 使用 WinDivert 驱动，支持按路径、进程和服务设置上下行限制，以及配额、规则组和定时规则。部分安全策略或反作弊软件可能不允许该驱动。 |

两种方式都需要管理员安装服务。**与原版共用服务名和 `%ProgramData%\OpenNetLimit`，不要并行运行。** 第一次升级会迁移 SQLite 表，旧版本无法继续写入新表。已有用户请先停服务，备份整个数据目录；降级要恢复备份。`onl backup` 不是数据库备份。

### 从 ZIP 开始

解压到可信目录。首次运行 `OpenNetLimit.UI.exe` 时可以在向导里勾选「仅监控」再点「安装服务」。也可直接用管理员 PowerShell 在解压后的程序目录执行以下命令之一：

```powershell
.\Install-Service.ps1 -MonitorOnly   # 推荐先观察
# 或 .\Install-Service.ps1           # 完整模式，会加载驱动
```

手动安装后启动 `OpenNetLimit.UI.exe`。设置内可选择简体中文。修改规则、告警和服务设置需要以管理员身份运行界面。切换模式时重新运行相应的安装命令；服务环境变量 `OPENNETLIMIT_MONITOR_ONLY=1` 也会强制仅监控。用 `.\onl.exe status` 查看 `monitorOnly` 和 `running`。移除服务用 `.\Uninstall-Service.ps1`。

## 找出异常上传

1. 在「历史」选择时间范围，按上传量排序。排名默认不截断，按完整程序路径分开统计。日期按 UTC 计算，能查询的最早时间取决于保留策略。
2. 查看路径、文件是否还在、厂商和签名。旧记录和无法获取路径的进程无法反查来源，单独统计。文件缺失可能是移动或卸载；签名状态是**当前本地文件**的离线检查，不代表历史版本，也不是安全结论。
3. 在完整模式下可从历史列表按路径设限，避免误限其它目录里的同名程序。路径未知时先核实程序位置。
4. 在「告警」添加上传阈值。新建默认要求持续 30 秒，按路径合并同一应用多个进程的速率。每 5 秒采样，低于阈值或长时间缺样会重新计时。设为 0 保留原有单进程、首次达标即提醒的行为。重复间隔用于避免频繁提示，告警不会自动阻断。

ETW 和驱动的计数口径不同，事件丢失、VPN、回环及本地网络会影响结果；这些数据不用于运营商计费对账。

## 本地通信与联网

- 界面及默认 CLI 走本机 Windows 命名管道。REST **默认关闭**，显式打开后仍只接受本机回环请求。开启前请阅读 [本机 API 说明](docs/automation-api.md)。
- 无在线更新、VirusTotal、在线 GeoIP、Webhook 插件、远程管理、自动关机或宣传截图模式。需要国家信息时自行提供本地 `%ProgramData%\OpenNetLimit\dbip-country-lite.mmdb`，或给服务设置 `OPENNETLIMIT_GEOIP_DB` 指向本地库，重启服务后生效。
- 线路延迟检测会对外发送探测包，仅在主动执行 `onl pc-limit check` 或启用线路跟随时使用。签名检查不在线查询吊销信息。

## 从源码构建

Windows x64，使用 `global.json` 指定的 .NET 10 SDK。以下命令从仓库根目录运行：

```powershell
dotnet restore OpenNetLimit.sln --locked-mode
dotnet test tests\OpenNetLimit.Tests\OpenNetLimit.Tests.csproj -c Release --no-restore
.\scripts\build-release.ps1 -SkipSetup -OutputDir .\artifacts\personal
```

输出目录请使用新目录。ZIP 自带 .NET 运行时。去掉 `-SkipSetup` 另需 Inno Setup 7.1.1 或更新版本。驱动兼容性见 [部署说明](docs/enterprise-driver-deployment.md)。

[MIT 许可](LICENSE) · [第三方组件许可](THIRD-PARTY-NOTICES.txt)
