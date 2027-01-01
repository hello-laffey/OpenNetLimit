# 本机命令行和 REST

日常使用无需开启 REST。`onl` 默认通过 Windows 命名管道连接，读状态和历史可用普通权限，改动需要管理员权限。CLI 和服务使用同一个版本。运行 `onl help` 查看全部命令。

## 查询与导出

```powershell
.\onl.exe status
.\onl.exe stats top --days 7
.\onl.exe stats top --from 2026-01-01 --to 2026-01-31 --limit 20
.\onl.exe stats daily --path 'C:\Apps\sync.exe' --days 30 --csv > daily.csv
.\onl.exe stats hourly --process sync --hours 24
.\onl.exe history
```

- `top` 默认返回所有应用，按总量排序，`--limit` 手动限制条数。`--days 1` 使用当前 UTC 小时及之前 23 个小时。日期范围包含起止日期，按 UTC 自然日，不与 `--days` 混用。
- `daily` 和 `hourly` 可按路径或进程名称筛选。名称会包含各目录的同名程序。路径大小写不敏感；无法获取路径的历史项以空路径记录。
- `status` 中 `monitorOnly: true` 表示 ETW 模式。此时仍可设置历史保留和告警，不能控制限速、暂停、恢复或导入整套配置。

## 管理规则（完整模式）

```powershell
.\onl.exe rules list
.\onl.exe rules add --process sync --upload 2Mbps
.\onl.exe rules export > rules.json
.\onl.exe backup settings.json
```

按名称的规则会匹配同名程序。仅限制一个文件请在历史中核对完整路径后操作。`rules import` 默认追加，`--replace` 会替换全部规则。`backup` 不含流量历史。改动已生效但无法写盘时 CLI 返回退出码 2。

## 可选：开启本机 REST

**默认不监听。** 仅在有本机 HTTP 客户端时开启。启用后本机其他进程可以读取状态、流量、进程路径和规则等信息；写操作需要 API 密钥。不要通过代理、端口转发或隧道对外暴露。

```powershell
# 管理员 PowerShell。密钥仅显示一次，勿写入脚本或日志。
.\onl.exe api-key set --generate
.\onl.exe api on
Invoke-RestMethod 'http://127.0.0.1:47719/api/v1/status'
Invoke-RestMethod 'http://127.0.0.1:47719/api/v1/stats/top?days=7'
.\onl.exe api off
.\onl.exe api-key clear
```

开关跨重启保存。`OPENNETLIMIT_API_DISABLED=1` 在服务侧强制禁用。默认地址 `http://127.0.0.1:47719/`，仅允许回环。设置密钥不等于开启监听。HTTP 写操作通过 `X-OpenNetLimit-Key` 请求头提供密钥。CLI 仅在显式配置 `OPENNETLIMIT_API_KEY` 时才尝试本机 HTTP；`OPENNETLIMIT_API_URL` 可选择本机端口。不要把密钥保存在全局环境变量中。

## 常用端点

相对于 `/api/v1/`，请求体使用 UTF-8 JSON。速率为字节/秒，累计量为字节。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `status`、`snapshot` | 服务状态、当前流量快照 |
| GET | `stats/top` | `days` 或 `from`、`to`；可加 `limit` |
| GET | `stats/daily`、`stats/hourly` | 可加 `processName`、`processPath` 和 `format=csv`；日表可指定 `days` 或日期对，小时表指定 `hours` |
| GET / POST | `rules` | 读取或新增限速规则 |
| GET / POST | `alerts/rules` | 读取或新增告警。`thresholdBytesPerSecond` 为正整数；`sustainedSeconds` 为 0 至 86400，省略表示即时提醒；`cooldownSeconds` 为重复间隔 |
| GET | `alerts/events` | 最近触发的告警 |

未设密钥的写请求、非本机请求会被拒绝；仅监控模式下要求执行限速的请求返回 409。REST 关闭时请用命名管道 CLI 而不是轮询端口。
