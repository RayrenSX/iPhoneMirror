# 本地自动化 API

[文档索引](../README.md) · [English API reference](../api/README.md)

本页包含开发版新增接口，请以运行中应用的 OpenAPI 文档为准。连续点击「关于」页的版本号五次打开「开发者工具」，在「自动化 API」中启用服务、选定端口并点击「应用」。默认端口为 `17890`，服务只监听 `127.0.0.1`。退出应用会停止服务。

## 访问接口

- 在浏览器打开 `http://127.0.0.1:17890/api/docs`，查看当前运行版本的接口说明。
- OpenAPI 地址为 `http://127.0.0.1:17890/api/v1/openapi.json`。
- 设备接口请求通过 `X-API-Key` 发送密钥。不要把密钥放入网址或公开日志。
- 用 `GET /api/v1/devices` 取得设备 ID。启用触控操作前，先完成设备信任、绑定和服务准备。

## 待机显示与锁屏界面

在已连接的 CoreDevice 设备上，使用 `device.read` 权限向 `POST /api/v1/devices/{id}/hub/standby_state` 发送 `{}`，读取 `standByVisible` 与 `lockScreenVisible`。这些值仅表示界面是否可见，不能判断是否已通过身份验证。15 秒无人读取后停止订阅。

## 投屏会话事件

使用 `X-API-Key` 请求头订阅 `GET /api/v1/events`。密钥需要 `device.read` 权限，无需取得控制租约。若当前版本的 OpenAPI 未列出此接口，可查询设备状态中的 `capturing` 字段。

将密钥放在本机环境变量 `MIRRACT_API_KEY` 中，在 PowerShell 运行以下命令。

```powershell
curl.exe -N -H "X-API-Key: $env:MIRRACT_API_KEY" http://127.0.0.1:17890/api/v1/events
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

## 等待画面文字

投屏期间，使用带有 `screen.capture` 权限的密钥调用 `POST /api/v1/devices/{id}/ocr`，请求体为 `{"text":"确认"}`。每次查询识别一帧。仅唯一匹配时 `matched` 为真，`x`、`y` 为归一化中心坐标。响应还包含 `geometryVersion`。此接口不会触发点击。

## Python 与 MCP

Python SDK 和 stdio MCP 都使用上述本机 API。程序只连接在桌面应用中已配置的设备。已签名 IPA 安装等设备操作还需要对应设备权限和就绪的反控通道。 [Python SDK 和 MCP 中文说明](SDK.md)
