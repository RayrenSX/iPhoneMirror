# iUsbBridge.exe 调用文档

本页描述 Mirract 随附的 `iUsbBridge.exe`。独立桥接器的构建来源见[开发指南](DEVELOPMENT.md#桥接器构建来源)。该输入桥接进程通过 Apple
usbmuxd 建立 CoreDevice 隧道，再向 Universal HID 服务发送触控和键盘报告。
程序本身不提供交互式命令行输入；启动后通过标准输入接收二进制长度前缀的
JSON 消息，通过标准输出发送 JSON Lines 状态事件。

## USB 电池状态

单独运行 `iUsbBridge.exe --usb-health`，向标准输入写入一行 `{"udid":"设备标识"}`。程序只读取指定的已信任 USB 设备，投屏时使用对应的本地 usbmux 通道。不会发起配对。标准输出为一行 JSON，随后进程退出。

```json
{"event":"usb_health","percent":67,"charging":true,"celsius":null}
```

电量按百分比表示，温度单位为摄氏度。设备未提供的字段为 `null`。连接失败或设备不匹配时三个读数均为空，调用方应显示不可用并清除旧读数。

## 1. 基本位置

```text
dist/iUsbBridge.exe
```

上述路径相对仓库根目录；发布包中的 EXE 位于应用目录的 `tools/iUsbBridge.exe`。它必须与
`iUsbBridge.runtime.json` 和 `_internal` 一起部署，不能只复制单个 EXE。
发布目录中的对应路径为 `tools/iUsbBridge.runtime.json` 与 `tools/_internal/`。
构建来源和依赖版本见[开发指南](DEVELOPMENT.md#桥接器构建来源)。

查看参数：

```powershell
.\dist\iUsbBridge.exe --help
```

## 2. 启动参数

```text
iUsbBridge.exe [--usb | --wireless] [--udid UDID] [--rate-hz HZ] [--ddi-dir DIRECTORY]
iUsbBridge.exe --enable-wifi-sync --udid UDID
iUsbBridge.exe --device-action recover-wired-projection --usb --udid UDID
```

有线 QuickTime 写入报 `-116` 时，应用先释放投屏会话并恢复普通 USB，再调用
`recover-wired-projection`。它通过 pymobiledevice3 的 Instruments 进程控制确认并结束指定
设备的 `sharingd` 和 `mediaserverd`，由 iOS 重启这些进程。设备须已信任此电脑，且
Instruments 服务须可用。收到成功结果后，应用以原设置重试一次投屏。

普通 USB 下的 `capture_mux_device_absent` 仅表示改用 Apple usbmuxd。投屏会话释放后通常会出现这条提示，恢复操作仍会继续。
恢复失败时，`device_action_result` 的 `stage` 区分 USB 连接（`usb_connect`）和投屏服务恢复（`projection_recovery`）。
`code` 为 `projection_process_unverified` 时，无法唯一确认所需服务，未重启任何服务。
`projection_process_changed` 表示操作前进程身份发生变化，`projection_device_mismatch` 表示开发者隧道的设备不符。
`projection_timeout` 表示超时，结果可能不确定。其他错误使用 `usb_connect_failed` 或 `projection_recovery_failed`，具体原因见 `message`。

参数说明：

| 参数 | 说明 |
| --- | --- |
| `--usb` | 只选择 usbmuxd 的 `USB` 设备。默认值。 |
| `--wireless` | 优先连接 usbmuxd 的 `Network` 设备；若记录不存在，使用已完成配对的 RemotePairing mDNS 隧道，不会回退到 USB。 |
| `--input-mode` | `auto`（默认）优先直连 Universal HID，必要时使用 Indigo。`direct` 只使用直连，失败时不切换。`indigo` 固定单指触控。`mediastream` 使用 pre7 的屏幕流授权，可能导致相机黑屏。与 `--coredevice-projection` 互斥。 |
| `--coredevice-projection` | 仅在主动启动 CoreDevice 投屏时传入，允许为 Universal HID 打开屏幕授权流。 |
| `--udid` | 指定目标设备 UDID；不指定时使用该传输类型发现到的第一个设备。 |
| `--rate-hz` | 输入速率提示值，默认 `120`。它不会改变键盘报告格式。 |
| `--enable-wifi-sync` | 为指定 UDID 通过 USB 启用 Apple Wi-Fi 同步后退出；会改变设备设置，不启动通常的输入会话。必须同时提供 `--udid`。 |
| `--ddi-dir` | 本地 Personalized DDI 目录，必须包含 `Image.dmg`、`BuildManifest.plist`、`Image.trustcache`。应用会优先传入完整的随包目录；直接调用时也可通过 `IPHONE_MIRROR_DDI_DIR` 提供候选。无可用本地候选时再检查缓存并下载；不用于指定 Cryptex 镜像。 |

`--usb` 与 `--wireless` 互斥，必须最多指定一个。

### USB 模式

```powershell
.\dist\iUsbBridge.exe --usb
.\dist\iUsbBridge.exe --usb --udid "替换为目标设备UDID"
```

USB 模式要求 iPhone 通过数据线连接、已解锁并信任此电脑。

桥接器在后台准备替换用的 HID 连接，准备期间仍由原连接发送输入。如果已有触点、
键盘或系统按键按下，桥接器会保留原连接来完成释放。首次触控的传输确认在触点释放后进行。

在有线控制提示中点击“继续”后，若开发者模式尚未开启，桥接器会通过
`com.apple.amfi.lockdown` 的 `action=0` 请求显示设置中的“开发者模式”开关。
设备确认后发送 `user_action_required` 事件（`code=developer_mode_revealed`），
结束本次连接并释放 USB 资源，界面显示“等待在手机上开启开发者模式”，不记录为控制失败。
请在手机的
“设置 > 隐私与安全性 > 开发者模式”中手动开启、重启并确认，再回到窗口点击“重试”。
这一步只显示开关，不会自动开启模式或重启手机。已开启时继续正常准备 DDI。
请求被拒绝或超时分别返回 `developer_mode_reveal_failed` / `developer_mode_reveal_timeout`，
不会提示已成功显示；无线控制和只读配置检查不会发送此请求。

当前源码对 iOS 27 使用 Cryptex DDI 准备流程：通过目标手机的可信 USB 连接建立
CoreDevice/RSD 隧道，读取随包或缓存镜像，必要时从固定的上游提交下载 Cryptex 镜像，校验大小、SHA-256、
manifest 构建号和 payload digest，再请求 Apple 个性化签名并安装。桥接器按项目固定的构建号
校验 Cryptex，直接用校验过的文件内容生成安装参数。pymobiledevice3 的默认下载版本不参与判断。安装完成后关闭
准备隧道，重新建立控制会话，使 HID 服务列表刷新。已经安装的 Cryptex DDI 会保留；
缺少真实触控 surface 时仍会报错，不会仅凭安装成功报告反控可用。

标准 ZIP 与 Setup 内置固定版本的 Personalized 和 Cryptex DDI。Cryptex 优先校验并读取
`tools/ddi/Xcode_iOS_DDI_Cryptex`，无需先下载镜像；Apple 个性化签名仍需访问 Apple 服务。
内置文件缺失或损坏时，回退缓存 `%LOCALAPPDATA%\iPhoneMirror\DDI\Cryptex1` 和下载。
下载优先使用 `raw.githubusercontent.com`，连接或 HTTP
错误时回退到 GitHub API 的同一固定提交，仍执行全部校验。`--ddi-dir` 的三文件 PersonalizedDMG
目录适用于 Personalized 流程。iOS 27 优先准备 Cryptex；若发生镜像拒绝、镜像不兼容
或服务不可用，会在同一准备期限内尝试 pre2 的 Personalized 流程，并记录
`developer_image_cryptex_fallback` 及原错误码。设备锁定、信任、连接、网络、超时与安装
验证失败不会触发此回退。iOS 27 的已有镜像不会在恢复中被自动卸载；最终仍需真实 HID
检查通过。无线缺少 HID 时，优先通过已配对的 RSD 通道准备 DDI。iOS 27 使用 Cryptex，较早版本
使用设备公布的 Personalized 镜像服务。无线镜像服务不可用时，可通过同一台设备的可信 USB 连接准备镜像。
准备完成后桥接器会重新打开 RSD，并短暂重试读取 HID 服务清单，等待设备完成注册。

Personalized 下载首先解析上游 GitHub 提交与文件身份，再按独立的直连、代理和镜像策略
探测、下载及回退，校验 Git blob、大小、SHA-256 和 manifest。该策略不等同于应用更新的
测速设置。完整的随包 DDI 与 Apple USB 支持 MSI 是不同载荷，后者通常不随包提供。

### 无线模式

```powershell
.\dist\iUsbBridge.exe --wireless
.\dist\iUsbBridge.exe --wireless --udid "替换为目标设备UDID"
```

无线模式使用 Apple 的 usbmux `Network` 设备记录或 CoreDevice 的 RemotePairing
mDNS 隧道，不是 AirPlay，也不是直接连接某个固定 TCP 端口。首次使用通常需要：

1. 先通过 USB 连接并信任 iPhone，并成功启动一次 USB 反控。桥接器会在这个可信 USB 会话中准备 RemotePairing 记录。
2. 在 Apple Devices 或 iTunes 中启用“通过 Wi-Fi 同步此 iPhone”。
3. 让电脑和 iPhone 位于同一局域网，并保持 iPhone 解锁。
4. 保持 Apple Mobile Device Service 和 usbmuxd 正常运行；Windows 防火墙需要允许 Bonjour/mDNS（UDP 5353）。
5. 若设备以 `Network` 类型出现在 usbmuxd 中，桥接器可直接使用；否则会自动尝试已配对的 RemotePairing 服务。

可用 Python 检查设备类型：

```powershell
python -c "import asyncio; from pymobiledevice3.usbmux import list_devices; print(asyncio.run(list_devices()))"
```

如果没有 `Network` 设备，桥接器会尝试 RemotePairing 发现；缺少 RemotePairing
记录时会返回 `wireless_remote_pairing_required`，不会偷偷使用 USB 设备。

## 3. 启动事件

stdout 每行是一个 JSON 对象。常见事件如下：

```jsonl
{"event":"status","code":"connecting_device","message":"正在建立USB设备会话"}
{"event":"status","code":"initializing_touch","message":"正在初始化触控通道"}
{"event":"ready","protocol":2,"capabilities":["iphoneMirror.usb_touch.v2","iphoneMirror.usb_keyboard.v1"],"udid":"...","rateHz":120,"gateOpen":true,"authMode":"direct","transport":"usb"}
```

事件类型：

| `event` | 含义 |
| --- | --- |
| `status` | 连接、初始化或结束状态。 |
| `ready` | HID 会话已建立，可以发送输入帧。 |
| `warning` | 认证 gate、媒体流等非致命问题。 |
| `error` | 消息格式、连接或 HID 发送失败；进程通常随后退出。 |
| `clipboard_text` | 显式读取或可用的剪贴板监测返回文本，字段为 `text`。 |

完整反控在 `gateOpen=true` 且验证所选触摸面后发布 `ready`。`authMode` 为 `mediastream` 或 `direct`。
`direct` 表示使用独立验证的 Universal HID。USB 和 Wi-Fi 反控默认优先使用该通道，包括 iOS/iPadOS 27 及以上。桥接器检查设备发布的新版或旧版 Universal HID 服务、所选显示屏的触摸面和发送通道。验证成功即可使用多指触控和模拟粘贴。键盘显隐还需检查 `nativeKeyboardSupported`。指定 `--input-mode direct` 时，如果直连不可用，桥接器会报告失败，不会自动改用 Indigo。只有明确传入 `--input-mode mediastream` 或 `--coredevice-projection` 才允许通过屏幕流授权。前者仅适用于 iOS/iPadOS 27 及以上，较早或版本未知的设备仍直连 Universal HID。宿主应根据每次 `ready.authMode` 判断实际连接方式，授权返回 `9021` 时可能回退至 `direct`。

在 iOS/iPadOS 27 及以上，选择 `indigo` 或 `auto` 无法使用直连 HID 时，桥接器使用 Indigo。验证通过后发布 `gateOpen=true` 和 `authMode=indigo`，支持单指触控、屏幕边缘手势、系统按键和剪贴板读写。若 `ready.capabilities` 包含 `iphoneMirror.usb_keyboard.v1`，可以使用 `keyboard_batch` 转发完整按键集合。Indigo 按第 7 页发送发生变化的键，先按修饰键、最后释放修饰键。空集合释放直连按键。对于服务尚未注册的设备，桥接器保留开发者镜像准备和重新连接流程。

USB 和 Wi-Fi 控制在 `direct` 和 `mediastream` 两种认证模式下都每 150 秒尝试刷新 HID，
覆盖 Cryptex 的媒体认证路径。刷新沿用原有 CoreDevice/RSD 隧道、投屏 mux 和媒体认证，
不会重挂开发者镜像；按住触点、键盘或按钮时推迟主动刷新，继续保活与健康检查。
HID 实际失效时先就地重建并验证新的输入代次，不重放旧按下事件；失败后由原有
传输恢复流程重建连接。退出或取消时在关闭媒体认证前释放并关闭替换后的 HID。
日志沿用 `direct_hid_refresh_begin` / `direct_hid_refreshed` 等事件码，消息包含实际
`authMode`。

媒体认证启动后，必须在 10 秒内收到媒体数据才会报告可用。运行中媒体接收报错、
接收任务结束或连续 30 秒没有数据时，撤销 `gateOpen`、`ready` 和输入验证状态，
阻止继续发送输入；HID 的 PING 成功也不能覆盖媒体认证失败。有线控制通过原有
有限重试流程重建 CoreDevice/RSD、媒体认证和 HID，保留投屏 mux；新的媒体数据和
HID 检查均通过后才发布新代次的 `ready`。无线控制交由主程序重新发现连接。
媒体认证失败不会降级为一个未经验证的 direct 会话。

## 4. stdin 消息封装

每条消息必须按以下格式写入 stdin：

```text
4 字节 little-endian 无符号长度
长度字节的 UTF-8 JSON
```

长度只表示 JSON 字节数，不包含前面的 4 字节。当前 `MAX_FRAME_SIZE` 为
`4 * 1024 * 1024` 字节（4 MiB）；长度为 0 或超限会被拒绝。
stdout 始终按行读取，不能使用相同长度前缀解码。`ready.protocol=2` 与运行时清单
schema `1` 是两个独立版本，不能混用。

## 5. 触控帧

消息结构：

```json
{
  "schema": "iphoneMirror.touch.v2",
  "kind": "touch_batch",
  "seq": 1,
  "timestampNs": 1234567890,
  "points": [
    {"pointerId": 0, "action": "down", "normalizedX": 0.5, "normalizedY": 0.5}
  ]
}
```

约束：

- `seq` 必须是非负整数，建议每帧递增。
- `action` 为 `down`、`move` 或 `up`。
- `normalizedX`、`normalizedY` 必须在 `0.0` 到 `1.0` 之间。
- 每帧最多 5 个触点，`pointerId` 在同一帧内不能重复。
- 同一个 `pointerId` 的 `down`、`move`、`up` 会被映射到稳定的 0 到 4 号 HID slot。

## 6. 键盘帧

消息结构：

```json
{
  "schema": "iphoneMirror.touch.v2",
  "kind": "keyboard_batch",
  "seq": 2,
  "timestampNs": 1234567891,
  "usages": [4, 224]
}
```

`usages` 是“当前仍按住的全部按键”，不是增量事件：

- 按下 `A`：发送 `[4]`。
- 按住 `A` 再按左 Shift：发送 `[4, 225]`。
- 释放 `A`、仍按左 Shift：发送 `[225]`。
- 释放全部按键：发送 `[]`。

USB 和 Wi-Fi 反控在发布 `ready` 前注册一个标准键盘 HID service（usage page 1、usage 6），
发送全键释放报告并等待同一 HID 连接的 PING 响应，不再等到第一次输入才创建。部分 DDI
已经提供 service 512，但它的公开 usage 是 0/0，只能作为输入回退，不能让 iOS 把它计为
外接键盘。初始化不会发送字符或模拟粘贴。成功后记录 `keyboard_service_ready`，`message`
为实际 service ID。每个连接使用独立的键盘 ID；HID 重建时先注册并验证新键盘，再关闭旧连接，
避免定时更新期间丢失外接键盘状态。新连接失败或取消时保留原来的键盘；断开时清理
释放按键并移除所属 service。

键盘注册失败但 HID 连接仍能通过验证时记录 `keyboard_service_unavailable`，保留
可用的触控。存在系统 512 输入通道时使用该通道，等下一次 HID 重建再尝试外接键盘注册；
没有该通道时，首次真正输入可再次尝试注册。512 输入回退不会上报外接键盘已就绪。
注册超时、连接中断或取消会交给原有连接
恢复/清理流程，不会继续复用可能失步的 HID 连接。

`keyboard_service_ready` 现在表示设备端已确认外接键盘 service；软键盘是否隐藏、断开后是否
恢复，以及不同 App 的粘贴授权行为仍需分别实机验证。连接键盘本身不会授予所有 App 任意
读取剪贴板的权限。

常用 USB HID usage：

| 按键 | usage | 按键 | usage |
| --- | ---: | --- | ---: |
| `A` | `4` | `Z` | `29` |
| `1` | `30` | `0` | `39` |
| `Enter` | `40` | `Esc` | `41` |
| `Backspace` | `42` | `Tab` | `43` |
| `Space` | `44` | `Left Shift` | `225` |
| `Left Ctrl` | `224` | `Left Alt` | `226` |
| `Right Ctrl` | `228` | `Right Alt` | `230` |

键盘帧最多 30 个 usage，每个 usage 必须在 `0` 到 `239` 之间。桥接器在退出前
对已建立的键盘通道发送空列表，释放所有按键。

## 7. 系统按键与剪贴板

以下消息同样采用 `iphoneMirror.touch.v2` 封装，在收到并验证目标设备 `ready` 后发送。

| kind | 字段与语义 |
|---|---|
| `button_event` | `seq` 非负；`usagePage` / `usageCode` 为 0–65535；`state` 为 `down`、`up` 或 `canceled`，按下与释放应配对 |
| `paste_text` | `text` 为字符串；桥接器异步尝试向设备粘贴，实际可用性受设备服务限制 |
| `read_clipboard` | 请求设备文本，结果通过 `clipboard_text` 事件返回；失败可报告 `clipboard_read_failed` |

剪贴板是有超时的辅助功能，不能把未收到剪贴板结果当作 HID 已断开。
USB 与无线反控均以约 0.8 秒间隔后台读取设备文本，在当前 RSD 会话上串行执行，
每次 PULL/SET 使用独立剪贴板连接，避免同一连接重复请求被设备拒绝；读取失败时
退避至最长 8 秒，恢复后回到正常间隔，并记录
`clipboard_poll_failed` / `clipboard_poll_recovered`。反控恢复期间暂停轮询。
前台请求遇到剪贴板握手反复提前结束或被设备重置时，会尝试恢复该设备的剪贴板服务，再建立连接。等锁期间会话已更换时，取消旧会话的恢复。
握手仍失败时，带编号的请求返回 `CLIPBOARD_CONNECT_FAILED`，现有 HID 会话可继续使用。
支持 UTF-8、UTF-16 文本与 URL。优先读取主表示；若富文本的纯文本表示尚待解析，
则在同一读取超时内用新连接补读一次。仍未解析的文本按读取失败处理，不误报为空剪贴板。
主动粘贴排队后暂停新的轮询读取；等待连接锁最多 20 秒，覆盖一个正在执行的 8 秒轮询及其
清理；获取锁后另有 8 秒服务操作超时，覆盖设备端 Pasteboard daemon 唤醒较慢的情况，避免
读写必然超时。Windows→iOS 的
超时写入会在同一粘贴顺序锁内有界重试一次；超时后的 SET 可能已经到达设备，因此重试保持
幂等，并继续保留未确认写入的来源信息。自动重试仅限 SET，不重发可能已经生效的
Command+V 按键；Command 按下发送失败时也尝试释放。Windows 左右 Ctrl+V 均触发文本粘贴。
读取 Windows 文本时若剪贴板暂时被占用，在 UI 的 STA 线程上最多尝试 5 次；
等待期间切换设备、窗口失焦或键盘所有权变化会取消这次读取。
成功写入手机的 Windows 文本会更新轮询
基准，不再回传覆盖电脑上的新复制内容；写入前已开始的旧读取也会失效。
如果 SET 已发起但响应超时或取消，则保留未确认写入的来源信息：下次有效轮询若读到
相同文本，将其作为基准而不回传；若读到不同内容则正常同步，并清除待确认记录。
连接或排队失败、尚未发起 SET 时不抑制设备文本。无法区分未确认 SET 与期间在手机上
独立复制的同文内容，因此首次匹配保守按主机回传处理；之后观察到内容变化仍正常同步。
Windows 端跟随最后选中的控制设备，投屏窗口失焦后仍同步；其他设备的最新内容
按设备缓存。Windows 剪贴板被占用时按每组最多 5 次尝试，并在仍被占用时延迟后继续重试，
直到成功或该结果失效；首次连续失败只记录一次错误。重试期间如出现新的本地复制、
设备内容更新或桥接替换，则旧结果失效。空文本或非文本内容取消旧重试，不清空 Windows 剪贴板。
每次设备读取先发出带有 `readId` 的 `clipboard_read_started`，Windows 在此事件到达、
尚未排入 UI 队列时捕获剪贴板序号；`clipboard_text` 携带相同编号。慢速 PULL 期间或
UI 排队期间的新本地复制都会使旧结果失效。读取结束（包括内容未变、失败和取消）均发出
`clipboard_read_finished`，释放该编号的快照。主动读取与轮询串行发布，反向写入或会话
恢复期间的旧结果不发布；主动读取也遵循未确认 SET 的防回写规则。
旧桥接器没有编号时仍兼容按文本事件到达时间捕获序号。应用自身成功写入造成的序号变化会传递给仍有效的设备缓存及排队
事件，不会误使另一台设备的待同步内容失效；已被外部复制覆盖的旧结果不会因此恢复。
恢复期间客户端应暂停发送旧会话输入，重新验证 `ready` 后恢复路由。

## 8. Python 调用示例

以下示例启动 USB 模式，等待 `ready`，发送一次 `A`，再释放键盘并退出。

```python
import json
import struct
import subprocess
from pathlib import Path

exe = str(Path("dist/iUsbBridge.exe").resolve())  # 从仓库根目录运行
p = subprocess.Popen(
    [exe, "--usb"],
    stdin=subprocess.PIPE,
    stdout=subprocess.PIPE,
    text=False,
)

def send(message):
    raw = json.dumps(message, separators=(",", ":")).encode("utf-8")
    p.stdin.write(struct.pack("<I", len(raw)))
    p.stdin.write(raw)
    p.stdin.flush()

while True:
    line = p.stdout.readline()
    if not line:
        raise RuntimeError("bridge exited before ready; inspect stderr")
    event = json.loads(line)
    print(event)
    if (event.get("event") == "ready" and event.get("protocol") == 2
            and event.get("gateOpen") is True):
        break
    if event.get("event") == "error":
        raise RuntimeError(event)

send({"schema":"iphoneMirror.touch.v2", "kind":"keyboard_batch",
      "seq":1, "timestampNs":0, "usages":[4]})
send({"schema":"iphoneMirror.touch.v2", "kind":"keyboard_batch",
      "seq":2, "timestampNs":0, "usages":[]})

p.stdin.close()
p.wait(timeout=10)
```

将启动参数替换为 `"--wireless"` 即可使用无线模式；也可以同时加入
`"--udid", "设备UDID"`。

## 9. 常见错误

| 错误/现象 | 处理方式 |
| --- | --- |
| `没有 USB 设备` | 检查数据线、信任状态、Apple Mobile Device Service 和 usbmuxd。 |
| `wireless_remote_pairing_required` | 先通过可信 USB 启动一次 USB 反控，以创建 RemotePairing 记录。 |
| `wireless_device_not_discoverable` | 确认同一局域网、iPhone 已解锁，并允许 Windows 防火墙的 Bonjour/mDNS（UDP 5353）。 |
| `wireless_remote_pairing_failed` | RemotePairing 隧道握手失败；重新 USB 初始化后再检查局域网与防火墙。 |
| `developer_mode_required` | 在设备的“设置 > 隐私与安全性 > 开发者模式”中开启开发者模式并重启设备。 |
| `developer_image_download_failed` / `developer_image_download_timeout` | DDI 下载或 GitHub 元数据解析失败；检查 GitHub 网络、限流状态后重试。 |
| `developer_image_download_integrity_failed` / `developer_image_download_rate_limited` | 下载内容未通过完整性校验或线路被限流；稍后重试，或用 `--ddi-dir` 提供官方本地镜像。 |
| `developer_image_tss_failed` | DDI 已下载，但 Apple 个性化服务或设备挂载失败；保持设备解锁并检查 Apple 服务网络。 |
| `touch_surface_unavailable` | 设备 DDI 未提供 mainTouchscreen（257）；桥会自动刷新一次，仍失败时重启设备后重试。 |
| `remote_control_unsupported_ios` 或 `9021` | 媒体流被拒且 direct Universal HID 也不可用；检查 DDI 后重试或改用蓝牙反控。 |
| `unsupported touch message schema` | 检查 `schema`、`kind`、字段名和长度前缀。 |
| 按键卡住 | 发送 `keyboard_batch` 且 `usages: []`；关闭程序时桥接器也会尝试自动释放。 |

## 10. 与 Mirract 主程序的关系

Mirract 主程序通过同样的 stdin/stdout 协议启动 bridge。当前 USB 控制
路径传入 `--usb`；无线设备传入 `--wireless`。无线桥接会先检查所选 UDID 的
usbmux `Network` 记录，缺失时再通过相同 UDID 的 RemotePairing 记录发现设备。

有线投屏激活 QuickTime 配置后，Apple usbmuxd 可能暂时看不到手机。桥接器会尝试
接管该设备的 USBMux 接口，并在动态回环端口提供进程内兼容服务；视频仍走 C++ 核心。
释放时只关闭自己持有的接口与监听器，USB 配置恢复由投屏核心负责。
