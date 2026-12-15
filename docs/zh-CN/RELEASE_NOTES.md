# Mirract 发布说明

[文档索引](../README.md) · [English release notes](../en/RELEASE_NOTES.md)

已为兼容的测试版提供[独立补帧组件 1.0.0-test1](../releases/frames-v1.0.0-test1.zh-CN.md)，主程序版本未变。

## [1.8.6-pre1 预览版](../releases/v1.8.6-pre1.zh-CN.md)

[下载与校验文件](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre1) · [选择反控方式](../USER_GUIDE.md#选择反控方式)

### 版本说明

**Mirract 1.8.6-pre1** 是 Windows x64 预览版。希望使用稳定版的用户可继续使用 1.8.5。试用便携版时，请把整个 ZIP 解压到单独的文件夹。

### 新增

- 开启反控后，可点击支持的机身边框按键调节音量、静音或锁屏。将鼠标悬停在按键上可预览操作。
- iOS 和 iPadOS 27 及以上的已绑定设备可分别选择反控方式。有线与无线共用选择。在「设置 → 反控」点击标题旁的感叹号对比四种方式，连接期间更改后可点击「重新连接反控」应用。
- 可自定义底部状态栏显示的统计项目。

### 调整

- 手动开启有线或无线反控时，每台设备合计最多显示三次准备提示。取消也计一次，重启后保留次数。设备信任和权限检查仍然有效。

### 修复

- iPad 和 iPhone Duo 内外屏旋转后，机身音量键按上方或右侧加音量、下方或左侧减音量排列。其他 iPhone 保留原有键位。
- iPad 有线或无线反控时，「显示 Dock」快捷键从屏幕底部短滑调出程序坞。所有 iPhone，包括 Duo，都会忽略这个快捷键。
- 去掉反控方式选择器的多余边线，改善旋转和折叠时的画面识别。无线接收设置应用失败时恢复先前配置。

## 稳定通道

- [Mirract 1.8.5 正式版](../releases/v1.8.5.zh-CN.md)
- [下载 Windows x64 安装包、便携版与校验文件](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.5)
- [升级说明](../USER_GUIDE.md#自动更新)
- [版本历史](../releases/README.md)

## 试用新功能

- [USB 自动投屏和电池状态](../USER_GUIDE.md#usb-自动操作与设备状态)
- [用 Safari 双向传输文件](../USER_GUIDE.md#用-safari-双向传输)
- [创建文字识别与滑动工作流](../USER_GUIDE.md#创建第一个工作流)
- [截图、复制图片与识别文字](../USER_GUIDE.md#截图与复制画面文字)
- [WASD 摇杆与鼠标视角](../KEYBOARD_MAPPING.md#wasd-摇杆与鼠标视角)
