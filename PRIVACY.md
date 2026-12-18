# Privacy and network activity / 隐私与联网说明

## What stays on this PC

This helper has no analytics, cloud sync or automatic GitHub update check. Monitor mode reads the local Mullvad CLI, relay inventory, interface counters and activity signals. These can include process names and SSH session counters. It does not start speed tests or send ICMP in the background while monitoring.

The per-user installation stores settings, a network context identifier, relay names, providers, timestamps, transfer samples, errors and pending recovery information under `%LOCALAPPDATA%\MullvadSpeed\Data`. Treat the directory as sensitive. Local JSON files are not encrypted by this project. A pending recovery record can contain an exit address and relay constraints. Uninstall retains data unless you request removal.

## When the helper sends traffic

| Operation | Destination | Purpose |
| --- | --- | --- |
| Resolve test and verification hosts | Cloudflare DNS over HTTPS, `cloudflare-dns.com` via `1.1.1.1` | IPv4 address lookups |
| Validate exit, including a user-requested recovery check | `ipv4.am.i.mullvad.net` | Check VPN exit against the current connection |
| Measure throughput | `speed.cloudflare.com`, `lil1-rbx.speedtest.network.ovh.net` | HTTPS downloads, plus synthetic upload data to Cloudflare during applicable deep tests |
| Measure optional latency | `1.1.1.1` | IPv4 ICMP echo when Ping weight is positive |

The helper checks the tunnel and binds its measurement traffic to the corresponding local address. ICMP also requires route checks. Failure to verify the tunnel must not trigger an unbound retry. Test services can observe traffic metadata, including the source address they see and the time and size of requests. The official VPN client and operating system have their own network behavior.

Switching uses the official Mullvad CLI. Serial comparisons can disrupt connected applications. A recovery attempt can fail. Check the official client before resuming sensitive activity. Do not assume uninterrupted transfers or guaranteed recovery. Live routing and failure handling require a separate authorized test.

## 本机数据与使用风险

安全监控模式只读取本机状态，不触发测速或 Ping。助手不提供遥测、云同步或 GitHub 自动更新。配置、网络环境标识、历史成绩、错误和待恢复记录保存在当前用户的本地数据目录。请按敏感信息保管，卸载时默认保留。

上表列出了助手在出口核验、解析域名和测速时使用的服务。「只读核验恢复记录」不改节点，但可能联网核对实际出口。外部服务能看到请求到达时的来源地址、时间和流量。测速上传使用生成的数据，不读取个人文件。

固定节点只更改助手本地规则。解除固定后，原先开启的全自动计划可能恢复。实际切换可能多次打断连接，恢复也可能失败。如有未核验的恢复记录，请先核对官方客户端的连接和保护状态。

## Before sharing files / 分享文件前

Only share reviewed source files and artificial test fixtures. Never include real settings, recovery records, diagnostic logs, personal screenshots, account numbers, private keys, API tokens, local build artifacts or Git credentials. Inspect both file contents and commit metadata.

请勿提交本机数据目录、诊断日志、真实界面截图、账号、密钥或凭据。演示界面只使用离线生成的虚构节点和历史数据。
