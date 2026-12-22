# Mirract 发布说明

[文档索引](../README.md) · [English release notes](../en/RELEASE_NOTES.md)

## [1.8.6-pre3 预览版](../releases/v1.8.6-pre3.zh-CN.md)

[下载与校验文件](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre3)

### 版本说明

**Mirract 1.8.6-pre3** 是 Windows x64 预览版，稳定通道仍为 1.8.5。

### 新增

- 在「设置 → 投屏」开启 GPU 补帧，点击「一键下载补帧组件」，一次安装 RIFE 4.22 Lite、RIFE 4.26、NVIDIA DLSS 和 AMD FSR 3.1。独立组件包约 84.31 MiB，更新主程序后可继续使用。
- 自动模式使用 RIFE Lite。可选择显卡、自定义目标帧率或设置倍率。DLSS 和 FSR 为实验性功能，支持的显卡上固定为 2 倍。补帧只作用于本地预览，可能增加延迟。
- 底部状态栏分别显示输入帧率和预览帧率。

### 修复

- RIFE 补帧使用缩放预览画面时，保留真实端点的完整分辨率细节，静态文字和其他静止区域不再在清晰与模糊画面之间切换。

- 再次点击独立窗口按钮或按 Ctrl+Shift+P，即可返回主窗口，投屏不中断。未固定时可拖动画面移动窗口，开启反控或固定窗口时可按住 Alt 拖动。顶部中间仍留给手机操作。

[1.8.6-pre1](../releases/v1.8.6-pre1.zh-CN.md)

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
