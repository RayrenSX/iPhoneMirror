# iPad USB AirPlay 画面偏转 90° 的对照记录

2026-12-14 · [#109 原始反馈](https://github.com/RayrenSX/iPhoneMirror/issues/109) · [反馈人的脱敏日志和录屏](https://github.com/RayrenSX/iPhoneMirror/issues/109#issuecomment-7584528185)

## 同一横屏方向下的差异

下表对照系统方向换算为顺时针 3 个直角时的表现。三台设备都用了原生 USB AirPlay。解码器收到的视频帧有两种朝向，直接把系统方向当作像素旋转量会让其中一组多转 90°。

| 设备 | 证据 | 解码尺寸 | 当时的显示尺寸 | 正确的像素操作 |
|---|---|---|---|---|
| iPad mini 6（`iPad14,1`） | #109，1.8.5-pre7 日志和截图 | 2266×1488 | 1488×2266，侧转 | 保持横向 |
| iPad Pro 11 英寸 M4（`iPad16,3`） | 1.8.5 用户日志和截图 | 2420×1668 | 1668×2420，侧转 | 保持横向 |
| iPad Air 5（`iPad13,16`） | 1.8.5 正式版主窗口实测 | 1640×2360 | 2360×1640，正向 | 顺时针转 270° |

mini 和 Pro 的错误截图都把状态栏放在左侧、程序坞放在右侧。相对错误画面顺时针校正 90°，可以使文字正向、状态栏回到顶部、程序坞回到底部。#109 的多次旋转记录显示，方向值改变时，解码尺寸保持横向。Pro 原始日志只记录到同一侧横屏，另三个方向仍需实机复测。

## 修正范围

[1.8.5 已包含 mini 的修正](https://github.com/RayrenSX/iPhoneMirror/issues/109#issuecomment-7685695916)。第一版测试补丁将 `iPad16,3` 的 2420×1668 原生帧纳入[同一处理逻辑](../../src/Core/src/Capture/CaptureSession.cpp)。对这些横向帧，像素顺时针旋转的直角数为 `(设备方向 + 1) % 4`，外框仍使用原来的设备方向。演示模式由设备转好画面，保持原样。

[mini 6 原反馈人已确认](https://github.com/RayrenSX/iPhoneMirror/issues/109#issuecomment-7691831828)，1.8.5 正式版的有线 AirPlay 横屏主屏幕方向正常，状态栏和程序坞位置正确。

Pro 用户首次替换补丁后仍看到侧转画面，随后换目录重装、重新替换核心文件，并确认切换到有线 AirPlay，[反馈画面方向已恢复正常](https://github.com/RayrenSX/iPhoneMirror/issues/109#issuecomment-7692602862)。本次没有恢复后的日志，尚无法确认实际加载的核心版本、起效步骤或四个方向的表现。没有依据要求用户换盘重装。

第二版测试包 `1.8.5-ipad2` 增加核心版本和每次画面尺寸变化时的方向日志，同时对 `iPad16,3` 的等比缩放横向帧采用相同校正，允许短边与长边之比相对面板比例偏差最多 1%。缩放仍是待排查的情况。

Air 5 在正式版同一投屏会话中依次上报 `0 → 3 → 0 → 3 → 2 → 3`。解码尺寸始终为 1640×2360，输出随方向切换。最终横屏的主窗口截图显示状态栏、图标文字和程序坞均正向。其余方向的记录来自日志。

## 复测方法

完整退出托盘中的 Mirract，解压测试包到新目录，打开其中的 `iPhoneMirror.exe`。确认左上角显示 `v1.8.5-ipad2`。如出现正式版更新提示，关闭提示即可。检查本次 `capture.log` 中以下几项。

1. `im_initialize` 里的 `core_version=1.8.5-ipad2` 可确认实际加载的 DLL 版本。
2. 核对 `capture_run begin` 中的机型和 `usb_projection` 中的模式。只比较同一次投屏的记录。
3. 在原反馈的横屏方向，预期 `usb_geometry` 中同时有 `decoded=2420x1668`、`display=2420x1668`、`device_turns=3`、`canvas_offset_turns=1` 和 `rotation_turns=0`。若这些值均符合预期而主窗口仍侧转，保留同一时刻应用内截图和窗口截图，继续核查解码输出与预览显示。`canvas_offset_turns=-1` 表示无法计算原生画布偏移或该模式不适用。

取消独立窗口的手动旋转，用 USB AirPlay 在主屏幕依次停留竖屏、左右横屏、倒置竖屏和竖屏，每次约五秒。记录每次的 `usb_geometry` 和 `video_orientation`，同时核对文字和程序坞的位置。宽高正确也可能上下颠倒。再切到演示模式对照，检查画面是否被重复旋转。

[原生回归测试](../../src/Core/tests/CoreTests.cpp) 中的 `test_ipad_native_usb_orientation` 用带四角标记的模拟帧检查旋转、输出尺寸和外框方向。可用 `iPhoneMirror.Core.Tests.exe --usb-geometry-only` 单独运行。模拟测试不能替代受影响机型的实机验证。
