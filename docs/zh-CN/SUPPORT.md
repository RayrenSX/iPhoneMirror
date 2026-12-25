# 问题反馈

[文档索引](../README.md) · [English support](../../SUPPORT.md)

先按实际使用方式查看[常见问题](../USER_GUIDE.md#常见问题)。记录「关于」页显示的软件名和完整版本号，并注明使用安装包、便携 ZIP 还是本地构建。若升级到最新公开版后仍复现，请说明。 [公开版本](https://github.com/RayrenSX/iPhoneMirror/releases)

- USB 投屏先核对数据线、手机信任和驱动管理器检查结果。
- AirPlay 请说明采用原始接收端还是 UxPlay。确认同一局域网与防火墙规则。
- USB 或无线触控反控需要 iOS／iPadOS 17.4 及以上、开发者模式、匹配 DDI 和实际 HID 服务。实验性 CoreDevice 视频投屏的 iOS／iPadOS 27 条件单独计算。
- 文件或 IPA 问题请注明是在设备管理、Windows 资源管理器还是签名安装窗口出现，并写清操作和目标目录类型。

## 提交问题

使用 [GitHub Issues](https://github.com/RayrenSX/iPhoneMirror/issues/new/choose) 的缺陷报告或使用咨询表单。提交完整软件版本、Windows 版本和架构、设备型号与系统版本、连接及反控方式、复现步骤、预期和实际结果、发生时间与时区。

通过「关于 → 诊断」查看主程序日志。驱动界面日志位于 `%LOCALAPPDATA%\iPhoneMirror.Driver\Logs\driver-ui.log`。只附相关时间段，并先移除设备标识、用户路径、配对记录、账号、密钥及私人画面。

若 Windows 拒绝启动驱动操作，请保持防护开启，核对同一时段的安全软件记录。仅需提供 `driver-ui.log` 中对应的 `elevated_process_start` 和 `elevated_process_start_failed` 事件的时间、`kind`、`process`、`win32_error`、`reason` 和 `elapsed_ms`（如有）。请勿上传命令行、编码脚本或设备标识。仅凭启动被拒无法判断具体原因。

有线投屏报 `-2102` 时，请说明激活后等待了多久，并摘录 `capture.log` 中 `usb_reenumeration` 的 `target_ready`、`config`、`active_config` 和 `active_config_known`（如有）。若 `active_config_known=false`，表示未能读取当前配置。

安全漏洞请使用 GitHub 的私人报告入口。 [私密漏洞报告](https://github.com/RayrenSX/iPhoneMirror/security/advisories/new)
