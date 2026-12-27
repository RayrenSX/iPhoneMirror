# iPhone 系统音频的 Windows 播放链路

QuickTime `EAT!` 包通常携带 48 kHz、双声道、16-bit signed little-endian、交错 PCM。
当前测试夹具中的每包为 1024 个音频帧（4096 字节，约 21.33 ms）；实际设备可能按
协商格式使用不同的包大小，接收端以 `ASBD` 和样本描述为准。

USB 当前生产路径：

```text
USB EAT! / CMSampleBuffer sdat
  -> 有界 PCM 环形缓冲（USB 线程只做短拷贝）
  -> 独立 MMCSS "Pro Audio" 线程
  -> IAudioClient3 shared/event-driven
  -> 默认 Windows 多媒体播放设备
```

若默认设备不直接接受 PCM16/48 kHz/双声道，代码会重新创建 `IAudioClient`，使用
`AUTOCONVERTPCM | SRC_DEFAULT_QUALITY` 让 Windows 音频引擎完成采样率、声道和
PCM/float 转换。音频失败不会终止 USB 或视频会话。

已配对无线 CoreDevice 投屏收到的 AAC-ELD 由配套解码器转换为 48 kHz 双声道 PCM，
经独立于视频的本地管道送入同一播放和输出链路。音频不可用时，画面可继续播放。

AirPlay 屏幕镜像、AirPlay 音乐和视频应用投屏也进入同一套本地播放/输出抽象。无线宿主
将 PCM 送至主程序，主程序校验采样率、声道和位深后写入有界队列。自动缓冲模式下，
[无线接收器](../src/Core/src/Capture/WirelessReceiverHub.cpp)为纯音频会话使用较深的网络抖动缓冲。
若音频先于镜像画面到达，首帧后的下一包音频会触发切换，改用低延迟播放缓冲。
视频应用投屏的录制和推流音频来自媒体 URL 本身的音轨，不会回采 Windows 扬声器或通知声。

录制和直播各自可选择电脑麦克风，默认关闭。启用后，FFmpeg 通过 DirectShow 采集麦克风，与来源 PCM 混音。此功能需要可用的音频管线，仅影响所选输出。

在 v1.8.5 中，「投屏声音输出」独立于音量和静音。选择 Windows 时可采集来源音轨。适用 USB 来源选择「仅手机」后，手机音轨不再供电脑录制或直播使用。选项位置见[使用指南](USER_GUIDE.md#声音)。AirPlay 的音频去向由手机控制。虚拟摄像头只发布视频。

音画同步与自动／低／正常／高播放缓冲在投屏声音分组调整并自动保存；同步通过按缓冲延迟预览实现。下文的缓冲实测是记录当时条件下的数据，不是所有档位的固定延迟。

自动低延迟模式的基础启动阈值为 3072 个音频帧，高水位为 4096 帧。[播放队列](../src/Core/src/Audio/WasapiRenderer.cpp)会根据最大音频包和端点缓冲调高阈值。以 48 kHz、每包 1024 帧、端点 1056 帧为例，启动时约需 3 包，填充端点后还剩约 42 ms 的抖动余量。积压超过高水位时会丢弃最旧的 PCM。

GUI 的播放开关只控制本地 WASAPI 增益，不关闭 QuickTime `HPA1/EAT!` 或 AirPlay 音频协商，
因此静音后可在同一 USB 会话中立即恢复。音量为 0–100% 线性 PCM16 增益；开关或
滑块变化会在一个端点缓冲区内渐变，减少突变爆音。

`main` 中 USB 投屏的「用设备音量键调节投屏音量（实验性）」默认关闭，按设备保存。开启且输出到 Windows 时，应用通过现有 USBMux 连接运行 `iUsbBridge.exe --observe-usb-volume <UDID>`。仅识别 SpringBoard 因当前路由不支持音量调节而拒绝的 ±0.0625 请求。桥接器在内存中筛选系统日志、按进程和事件编号去重，只向宿主发送就绪或加减事件。设备音量条可能不显示。应用只调整对应会话的 WASAPI 预览增益，保留静音状态。部分系统版本不发送兼容日志，可继续使用滑块。连接一台已信任的 USB 设备后，运行运行时测试程序的 `--usb-volume-live` 并按实体音量键可验证静音、滑块同步及关闭监听。

真机默认 USB 端点实测：`IAudioClient3`、480 帧 engine period、1056 帧 endpoint buffer；
98 秒 GUI 会话连续提交 4,704,096 个音频帧，持续播放欠载为 0。

媒体输出注意事项：

- 内建 MP4、RTMP、SRT 和 WHIP 输出在源音频可用时同步写入音频；MP4/RTMP/SRT 使用 AAC，
  WHIP 使用 Opus；
- 虚拟摄像头只发布视频，OBS 需要声音时请使用“应用程序音频捕获”选择 `iPhoneMirror.exe`；
- 静音本地播放不会移除输出管线中的源音频；输出是否带音频取决于源是否提供可解码音轨。

参考：

- [Microsoft low-latency audio](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/low-latency-audio)
- [IAudioClient3::InitializeSharedAudioStream](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient3-initializesharedaudiostream)
- [WASAPI rendering a stream](https://learn.microsoft.com/en-us/windows/win32/coreaudio/rendering-a-stream)
- [Audio client stream flags](https://learn.microsoft.com/en-us/windows/win32/coreaudio/audclnt-streamflags-xxx-constants)
