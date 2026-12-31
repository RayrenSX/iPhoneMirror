# Mirract 发布说明

[文档索引](../README.md) · [English release notes](../en/RELEASE_NOTES.md)

## [1.8.6-pre4 预览版](../releases/v1.8.6-pre4.zh-CN.md)

[下载与校验文件](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre4)

### 版本说明

**Mirract 1.8.6-pre4** 是 Windows x64 预览版，稳定通道仍为 1.8.5。

### 新增

- 一个开关即可启停反控。在「设置 → 反控」选择默认方式与备用顺序。断线后先重连，再依次尝试同一设备剩余的已绑定方式。蓝牙不支持触控键位映射。
- 在右侧栏新建键盘映射方案。点选画面即可添加提示，设置按键后触发手势，清空按键可保留提示。锁定视角后可分别配置鼠标左右键点击位置。
- 支持在兼容的有线、无线反控下使用电脑输入法。工作流可搜索应用并选择「文件」。预览音量与静音按设备保存。
- 扩展本地自动化 API、Python SDK 与 MCP 工具。改进 DLSS 刷新率匹配，新增默认关闭的第三方代理导入实验选项。

### 修复

- 自动反控等待画面和资源可用，同一部手机不会重复连接。手动停止后本次投屏不再自动重启。关闭自动连接会取消进行中的自动连接，保留已经建立的连接。
- 更新开发者镜像至 27C47，修复 iOS 17.6 有线触控问题。改进 USB 恢复、AirPlay 纯音频播放、独立窗口、模拟定位输入及多语言文案。

[1.8.6-pre3](../releases/v1.8.6-pre3.zh-CN.md) · [1.8.6-pre2](../releases/v1.8.6-pre2.zh-CN.md) · [1.8.6-pre1](../releases/v1.8.6-pre1.zh-CN.md)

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
