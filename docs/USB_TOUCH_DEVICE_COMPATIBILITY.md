# 设备兼容性

本页保留早期设备/服务探测记录，不是按 iOS 大版本提供的兼容承诺。
后续恢复实测见[有线恢复复审](WIRED_RECOVERY_REAUDIT.md)；不同记录的设备、DDI 和桥接版本不能互相替代。

## 当前使用条件

USB／无线触控最低要求 iOS／iPadOS 17.4、开发者模式、匹配 DDI 与实际服务验证；普通 USB/AirPlay 投屏和蓝牙反控分别判断。实验性 CoreDevice 投屏需要 iOS／iPadOS 27+，启动画面后会向设备请求系统音频。USB／无线触控仍以设备实际服务验证为准。

下表及“实测设备”保留早期记录；其中“未测试”指该次探测，并非整个项目从未测试该系统。当前设备管理与 CoreDevice 视频边界见[设备管理说明](DEV_DEVICE_HUB.zh-CN.md)。

## iOS 版本兼容性矩阵

| iOS 版本 | 触控 (UniversalHID) | Indigo 按钮 | media stream gate | 说明 |
|----------|---------------------|-------------|-------------------|------|
| iOS < 17.0 | ❌ 未测试 | ❌ 未测试 | ❌ 未测试 | CoreDevice 服务可能不可用 |
| iOS 17.0–17.3.x | USB CoreDeviceProxy 路径不可用 | ⚠️ 未实测 | ⚠️ 未实测 | 保留 USB/AirPlay 投屏与蓝牙反控路径。已信任的 USB 文件共享可走普通 Lockdown |
| iOS 17.4–17.7.x | ⚠️ 需验证 `257` | ⚠️ 未实测 | ⚠️ 未实测 | 可尝试 CoreDeviceProxy，触控以设备实际服务探测为准 |
| iOS 18.x | ⚠️ 需验证 `257` | ⚠️ 未在本桥完整验证 | 可能返回 9021 | 仅在 direct/mediastream 路径验证到 mainTouchscreen 后启用 |
| iOS 26.x | ⚠️ 需验证 `257` | ⚠️ 未测试 | 可能返回 9021 | 不作版本级兼容承诺；DDI 版本和设备实际服务表决定结果 |
| iOS 27.x+ | 无线直连实测见下表 | Home 键已验证 | 默认直连与 Indigo 均不启动屏幕流。选择屏幕流授权可能导致相机黑屏。 | 按设备及开发者镜像检查 HID 服务 |

## 实测设备

iOS 17 的 USB 隧道差异见 [pymobiledevice3 的 iOS 17+ 隧道指南](https://doronz88.github.io/pymobiledevice3/master/guides/ios17-tunnels/)。原生 CoreDevice 画面和 USB/AirPlay 画面使用不同的媒体路径。

| 设备 | iOS 版本 | 结果 |
|------|----------|------|
| iPhone 13 mini (iPhone13,1) | 18.7.8 | 历史测试记录显示单指滑动可用；需以当前桥和当前 DDI 复验 |
| iPhone18,1 | 26.6.1 | 早期探测日志仅枚举到 `Services=[]`；该记录不能代表后续 DDI 刷新或当前桥的结果 |
| iPhone 17（iPhone18,3） | 27.2.1 | 2026-12-14 使用 Windows 打包版桥接器单独开启无线反控，`authMode=direct`。下滑打开系统搜索、隐藏和恢复屏幕键盘、粘贴后再全选复制中英文、相机内双指缩放均通过。相机取景正常，连接前、反控期间及断开后查询到的屏幕流会话数均为 0。此次未同时启动 AirPlay。 |
| iPhone 17（iPhone18,3） | 27.2.1 | 2026-12-14 在同一设备上依次无线连接自动、多指直连、单指触控、屏幕流授权，再切回自动。实际通道依次为 `direct`、`direct`、`indigo`、`mediastream`、`direct`，连接期间屏幕流会话数依次为 0、0、0、1、0，每次退出后均为 0。此次只验证通道和释放情况，未计时验证自动熄屏。 |

## 9021 错误详情

```
CoreDevice error 9021
Domain: com.apple.dt.CoreDeviceError
NSLocalizedDescription: "Remote control requires iOS 27.0 or later on this device."
```

- 触发条件: `DisplayService.start_video_stream()` (feature `com.apple.coredevice.feature.startmediastream`)
- 影响: `9021` 只反映媒体流认证失败。触控还取决于 Universal HID 是否提供所选显示屏的触摸面。
- 程序行为: 尝试 direct Universal HID，验证触摸面和 HID 通道后发出 `ready`。触摸面不可用时可刷新旧 DDI 并重试。

## 折叠屏反控

优先读取设备报告的活动屏。iPhone Duo 的 DDI 缺少活动状态或屏幕尺寸时，桥接器用该设备的投屏比例区分外屏（1398×2034）和内屏（1878×2670），忽略正方形和不明确的比例。播放视频时重连反控会沿用同一投屏会话中最近确认的屏幕尺寸。USB 和无线连接都支持切屏。Indigo 将显示屏编号写入触控事件的 `target`。Universal HID 优先按 `uniqueId` 匹配 `displayUUID`。仅在显示屏一侧缺少 UUID 或两个 HID 触摸面都没有 UUID，且 HID 同时公布 257 和 258 时，才按外屏 257 和内屏 258 匹配。明确冲突的 UUID 不会被覆盖。

切屏时先释放旧触点。直连与 Indigo 在原连接中更新目标，屏幕流授权模式重新建立对应屏幕的会话。诊断日志中的 `touch_display` 记录选屏依据和显示屏编号，`touch_surface selected` 记录 Universal HID 的触摸面编号。

用户态隧道直接在 PyTCP 上接收认证流。日志记录接收方式、显示屏编号和 HID 触摸面编号。`input_verified` 表示当前 HID 连接确认了传输，用于判断链路状态。

主窗口和独立窗口收到 Duo 新画面尺寸时会立即通知反控。切屏前发起的状态查询如果稍后才返回，将保留刚刚确认的屏幕尺寸。反控启动或恢复时，会在第一批触控之前同步当前投屏会话最近确认的屏幕。切换页面或语言时重用的统计信息不会改变触控目标。

日志中的 `touch_surface selected` 表示选中的触控面，`input_verified` 表示输入后通道有响应，无法据此判断手机上的应用是否执行了手势。

iPhone Duo 的有线反控会在已有蓝牙绑定且 HID 描述符版本已确认时预热 BLE。订阅就绪后，Home、多任务以及适用的 Globe 组合键可走同一台手机的 BLE。触控、打字、音量和锁屏仍走 USB。Duo 内屏的方向校正使用 SpringBoard 方向，单次手势期间保持坐标变换稳定。

## 早期功能探测记录（iOS 18.x）

| 功能 | 状态 | 路径 |
|------|------|------|
| USB 设备发现 | ✅ | usbmuxd → Lockdown |
| CoreDeviceProxy 隧道 | ✅ | RemotePairing TCP (userspace) |
| RSD 握手 | ✅ | HTTP/2 + RemoteXPC |
| HID surface 枚举 | ✅ | `list_connected_services` 后必须存在 257 |
| 触控 (tap/swipe) | ⚠️ | 仅在 UniversalHIDService 实际发布 257 时启用 |
| Home 按钮 | ✅ | IndigoHIDService.send_button |
| 音量按钮 | ✅ | IndigoHIDService.send_button |
| 截图 | ✅ | ScreenCaptureService |
| Indigo digitizer | ❌ | messageType 未知，设备终止连接 |
| DTX dtservicehub | ❌ | 连接被终止 |

## 结论

`9021` 是媒体流认证结果。桥接器在 `9021` 后尝试 direct Universal HID，并在所选显示屏的触摸面通过验证后允许反控。早期 iOS 26.6.1 日志没有该服务。判断实际可用性时需记录设备、DDI、桥接版本及真实输入结果。
