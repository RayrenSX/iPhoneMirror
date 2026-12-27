# 本地自动化 API

[文档索引](../README.md) · [English API reference](../api/README.md)

本页包含开发版新增接口，请以运行中应用的 OpenAPI 文档为准。连续点击「关于」页的版本号五次打开「开发者工具」，在「自动化 API」中启用服务、选定端口并点击「应用」。默认端口为 `17890`，服务只监听 `127.0.0.1`。退出应用会停止服务。

## 访问接口

[PowerShell 与 curl 请求示例](../api/curl-example.md) · [Python 请求示例](../api/python-example.py) · [Python SDK 与 MCP](SDK.md)

- 在浏览器打开 `http://127.0.0.1:17890/api/docs`，查看当前运行版本的接口说明。
- OpenAPI 地址为 `http://127.0.0.1:17890/api/v1/openapi.json`。
- 设备接口请求通过 `X-API-Key` 发送密钥。不要把密钥放入网址或公开日志。
- 用 `GET /api/v1/devices` 取得设备 ID。启用触控操作前，先完成设备信任、绑定和服务准备。

## 待机显示与锁屏界面

在已连接的 CoreDevice 设备上，使用 `device.read` 权限向 `POST /api/v1/devices/{id}/hub/standby_state` 发送 `{}`，读取 `standByVisible` 与 `lockScreenVisible`。这些值仅表示界面是否可见，不能判断是否已通过身份验证。15 秒无人读取后停止订阅。

## 投屏会话事件

使用 `X-API-Key` 请求头订阅 `GET /api/v1/events`。密钥需要 `device.read` 权限，无需取得控制租约。若当前版本的 OpenAPI 未列出此接口，可查询设备状态中的 `capturing` 字段。

将密钥放在 SDK 和请求示例共用的环境变量 `IPHONEMIRROR_API_KEY` 中，在 PowerShell 运行以下命令。

```powershell
curl.exe -N -H "X-API-Key: $env:IPHONEMIRROR_API_KEY" http://127.0.0.1:17890/api/v1/events
```

服务以 SSE（`text/event-stream`）持续发送事件。每条包含编号、事件名和 JSON 数据，时间使用 UTC。

| 事件 | 处理方式 |
|---|---|
| `capture.snapshot` | 每次连接先收到快照。用 `sessions` 替换本地列表，每项带有 `deviceId`、`sessionId` 和 `startedAt`。空数组表示当前没有投屏。快照时间为 `timestamp`。 |
| `capture.started` | 进入投屏状态时收到 `deviceId`、新的 `sessionId` 和 `timestamp`。需要立即截图时，请再检查截图能力，首帧可能仍在准备中。 |
| `capture.stopped` | 投屏结束、出错或会话被替换时收到相同的设备和会话 ID，以及结束时间 `timestamp`。 |

`deviceId` 对应设备列表中的 ID。每次重新开始投屏会生成新的 UUID 作为 `sessionId`。空闲时每 15 秒发送一次保活注释。最多可同时订阅 8 路，单路积压超过 64 条时会断开。重新连接后请按会话 ID 核对快照，服务不回放断线期间的历史事件。

## 截图与反控

截图需要正在运行的投屏及解码帧。截图请求预算可在自动化设置中调为每秒 1 至 30 次。返回的几何信息描述实际截图与输入坐标。

输入前为明确选择的设备申请独占控制租约，后续请求携带 `X-Control-Session`。退出时释放租约，或在应用内点击「收回设备控制」。若方向、尺寸或会话改变，先重新读取状态和几何信息。输入超时后先检查手机上的实际结果。

```powershell
$api = 'http://127.0.0.1:17890/api/v1'
$headers = @{ 'X-API-Key' = $env:IPHONEMIRROR_API_KEY }
(Invoke-RestMethod "$api/devices" -Headers $headers).devices
```

## 按住并连续拖动

确认设备状态中的 `capabilities.touchMove` 为 `true`。使用有 `device.control` 权限的密钥，向 `POST /api/v1/devices/{id}/control/acquire` 发送 `{"durationSeconds":30}`，将返回的 `sessionToken` 放入后续请求的 `X-Control-Session` 请求头，并继续携带 `X-API-Key`。

以下路径均以 `/api/v1/devices/{id}/input/` 开头。按顺序发送 POST 请求，每次收到 HTTP 202 后再发下一条。将示例中的 `returned-id` 替换为按下时返回的 `touchId`。

| 操作 | 路径末段 | JSON 请求体 |
|---|---|---|
| 按下 | `touch-down` | `{"x":500,"y":800}` |
| 移动，可重复调用 | `touch-move` | `{"touchId":"returned-id","x":510,"y":500}` |
| 在最后位置抬起 | `touch-up` | `{"touchId":"returned-id"}` |

`x`、`y` 是以截图左上角为原点的绝对像素坐标。可附带 `geometryVersion` 校验画面版本。坐标越界返回 422，触点留在原位。无效或过期的 `touchId` 返回 400。

按下后 10 秒没有成功移动会自动抬起。每次成功移动都会重新计时，控制租约仍需单独续期。租约到期或释放时也会抬起。结束时在 `finally` 中调用 `POST /api/v1/devices/{id}/control/release` 释放租约。

## 多指触控

通过 `GET /api/v1/devices/{id}/status` 读取 `capabilities.maxTouchPoints`。Universal HID 最多支持 5 指，Indigo 支持 1 指，0 表示当前无法使用绝对坐标触控。可连续调用 `touch-down`，每次都会得到独立的 `touchId`。使用对应的 ID 即可单独移动或抬起某一指。点击、滑动、按键或输入文字前，请先抬起所有手指。

当 `capabilities.touchBatch` 为 `true` 时，使用 `POST /api/v1/devices/{id}/input/touch-batch` 一次提交 1 至 5 个动作。下面的双指放大示例共发送三次请求，每行是一个请求体。沿用同一组 `X-API-Key` 和 `X-Control-Session`，每次收到 HTTP 202 后再发下一条。

```jsonl
{"touches":[{"action":"down","x":300,"y":500},{"action":"down","x":500,"y":500}]}
{"touches":[{"action":"move","touchId":"A","x":250,"y":500},{"action":"move","touchId":"B","x":550,"y":500}]}
{"touches":[{"action":"up","touchId":"A"},{"action":"up","touchId":"B"}]}
```

返回示例为 `{"status":"dispatched","touchIds":["A","B"]}`。用第一条响应中的实际 ID 替换后续请求中的 A 和 B。`touchIds` 与请求动作顺序一一对应，按下时生成新 ID，移动和抬起时返回传入的 ID。可在 `touches` 同级附带 `geometryVersion`，也可以在一批中混合不同动作。多指移动会一起发送，换指时底层先抬起再按下。

每个触点独立计算 10 秒空闲时间，未列出的手指保持原位，计时不变。租约结束时会释放全部触点。若发送失败且结果未知，服务会尝试抬起全部手指。

整批动作通过校验后才会发送。无效、过期或同一批内重复的 ID 返回 400，坐标越界或通道不支持批量操作返回 422，超过同时按住的触点上限返回 409。批量请求使用普通限流额度，遇到限流时仍可使用单指 `touch-up` 或 `control/release` 的独立释放额度。

## 按键、快捷操作和高级手势

下表为 `POST /api/v1/devices/{id}/input/` 下的路径。请求带上密钥和控制租约。所有坐标均用截图像素，操作派发成功返回 202，实际界面结果需要再观察。

| 路径末段 | JSON 示例 | 作用 |
|---|---|---|
| `key-down`、`key-up` | `{"key":"SHIFT"}` | 按住或松开指定键。按住期间使用 `key` 点按其他键后会恢复原按键状态。 |
| `hotkey` | `{"keys":["CMD","C"]}` | 同时按下 2 至 10 个不同键，最多 6 个普通键，另可加 CTRL、SHIFT、ALT、CMD。 |
| `shortcut` | `{"shortcut":"control_center"}` | 系统操作，需检查 `capabilities.shortcuts`。 |
| `release-all` | `{}` | 释放所有触点与按键，保留控制租约。 |
| `double-tap` | `{"x":300,"y":400}` | 双击。 |
| `swipe-back` | `{}` | 从左边缘向内滑动返回，取决于目标应用是否响应。 |
| `scroll` | `{"x":300,"y":600,"dy":-300}` | 手指从起点按 dx、dy 移动，负 dy 表示手指上移。 |
| `pinch` | `{"x":400,"y":500,"radius":100,"scale":1.5}` | 双指从中心左右各 100 像素处开始，比例大于 1 向外展开，介于 0 与 1 之间向内捏合。 |
| `rotate` | `{"x":400,"y":500,"radius":100,"degrees":90}` | 双指围绕中心旋转，正数顺时针，最多正反各 360 度。 |

键盘和快捷操作另需 `keyboard.input` 权限。支持的系统动作有 `home`、`app_switcher`、`control_center`、`notification_center`、`dock`（仅 iPad）、`lock`、`siri`、`volume_up`、`volume_down`。按新键前先抬起触点。触点仍按住时可用 `key-up` 松开已按下的键。发送系统快捷操作或文本前先松开按键。

缩放和旋转要求 `touchBatch` 为真。整条路径必须在画面内。可选的 `duration` 以秒为单位，范围为 0.05 至 10。滚动和边缘返回默认 0.24 秒，缩放和旋转默认 0.35 秒。

## 画面识别和应用控制

以下路径相对于 `/api/v1/devices/{id}/`。OCR 需要 `screen.capture` 权限和 Windows OCR 语言包，无需控制租约。返回的 `ocr.text` 为全文，`ocr.words` 中每个词含 `text`、`x`、`y`、`width`、`height`。即使裁剪识别，坐标也相对于完整截图。

| 方法和路径 | 用法 |
|---|---|
| GET `orientation` | 需 `device.read`。返回画面尺寸、版本和 `orientation`（portrait、landscape 或 unknown）。`orientationTurns` 为原生方向的四分之一圈数，无法确定时为 null。输入坐标不需要二次旋转。 |
| POST `ocr/full` | 发送 `{}` 识别整个画面。 |
| POST `ocr/region` | 发送 `{"x":0,"y":100,"width":500,"height":200}`，注意裁剪可能截断文字。 |
| POST `snapshot` | 另需 `device.read`。发送 `{}` 返回设备状态、几何版本、同一帧的 `imagePngBase64` 和 OCR。可用 `includeImage`、`includeOcr` 分别关闭。 |
| POST `apps/close`、`apps/restart` | 使用控制租约发送 `{"bundleId":"com.example.app"}`。可能丢失未保存内容。普通重启不启用 Metal HUD。 |
| GET、PUT `clipboard/image` | 需 `capabilities.clipboardImage`。读取需 `clipboard.read`，返回 PNG，无图片时返回 204。写入需 `clipboard.write`、`device.control` 和租约。直接发送 PNG 或 JPEG，指定对应的 Content-Type、Content-Length，最多 2,800,000 字节。写入时可能按 iOS 限制压缩。 |

## 投屏、录屏与设备事件

以下 POST 操作不需要请求体，需 `device.control` 和 `screen.capture` 权限，调用前先释放租约。

- `capture/start` 只启动投屏。要同时准备反控，请用 `prepare` 并传入 `{"enableControl":true}`。
- `capture/stop` 停止该设备的投屏及依赖它的输出。`control/stop` 关闭反控。`control/release` 仅归还控制权。
- `recording/start` 按客户端录制偏好开始录屏。`recording/stop` 停止并留待客户端保存。用有 `device.read` 权限的 GET `recording/status` 查看 `recording` 和 `pendingSave`。录制自动化过程时先开始录制，再申请控制，完成操作后先释放控制，再结束录制。

用 `device.read` 订阅 GET `/api/v1/events/devices`。首次收到 `device.snapshot`，后续事件包括 `device.added`、`device.connected`、`device.disconnected`、`device.removed`、`control.changed`、`geometry.changed`、`capture.changed`。移除事件返回 `deviceId`，其余变更返回设备对象。最多 4 路，每秒采样一次，可能漏掉短暂变化。要准确跟踪投屏会话开始和结束，请继续使用 `/api/v1/events`。

## 设备文件

以下操作用 POST 请求 `/api/v1/devices/{id}/files/` 下的路径。文件路径必须相对于设备根目录。默认 `root` 为 `media`。应用共享文档传 `"root":"documents"` 和 `bundleId`。应用容器 `container` 的可写性取决于 iOS。目录列表和分块读取继续使用 `hub/list_dir`、`hub/read_file`。

| 路径末段 | 请求 |
|---|---|
| `apps`、`roots` | `{}` 获取共享文档应用或探测可用根目录。根目录按返回的 `nextOffset` 继续，`limit` 为 1 至 4。 |
| `stat` | `{"path":"Reports/a.txt"}` 查询元数据。 |
| `mkdir` | `{"path":"Reports"}` 在已有父目录下新建目录。 |
| `write` | 正文为 `application/octet-stream`，需 Content-Length，最多 512 MiB。`X-File-Metadata` 请求头为 UTF-8 JSON 的 Base64，例如对 `{"path":"Reports/a.txt"}` 编码。省略 `expected` 时只能新建。 |
| `move` | 传入 `path`、`destination` 和 `expected`。可在同一根目录内移动或改名，目标必须不存在。 |
| `set-time` | 传入 `path`、`modifiedNs`（Unix 纳秒）和 `expected`。 |
| `delete` | 传入 `path` 和 `expected`，只删除单个普通文件或空目录。 |

读取需要 `device.read`。写入、改名和修改时间需要 `device.control`、`files.write` 和租约，删除需要 `device.control`、`files.delete` 和租约。覆盖、移动、改时间、删除前，把最近一次 `stat` 返回的完整对象作为 `expected` 传入。每次变更后重新查询。旧配置显式列出的权限保持不变，若返回 403，请核对 `AutomationApi.Permissions`。HTTP 不接受电脑上的源文件路径。

## 等待画面文字

投屏期间，使用带有 `screen.capture` 权限的密钥调用 `POST /api/v1/devices/{id}/ocr`，请求体为 `{"text":"确认"}`。每次查询识别一帧。仅唯一匹配时 `matched` 为真，`x`、`y` 为归一化中心坐标。响应还包含 `geometryVersion`。此接口不会触发点击。

## Python 与 MCP

Python SDK 和 stdio MCP 都使用上述本机 API。程序只连接在桌面应用中已配置的设备。已签名 IPA 安装等设备操作还需要对应设备权限和就绪的反控通道。 [Python SDK 和 MCP 中文说明](SDK.md)
