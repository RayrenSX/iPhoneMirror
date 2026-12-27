# Python SDK 与 stdio MCP

[文档索引](../README.md) · [English SDK guide](../../sdk/python/README.md)

需要 Python 3.10 或更新版本。[开发版扩展](#开发版扩展)对应 `main`，使用发布版时可先在运行中的应用上查看 `/api/v1/openapi.json`。在 Mirract 中启用本地自动化 API，把地址和密钥传给 SDK 或 MCP 客户端。 [本地自动化 API](AUTOMATION.md)

```powershell
python -m pip install -e ./sdk/python
# 同时使用 MCP 时
python -m pip install -e './sdk/python[mcp]'
$env:IPHONEMIRROR_API_URL = 'http://127.0.0.1:17890'
$env:IPHONEMIRROR_API_KEY = '<从开发者工具复制>'
```

```python
from iphonemirror import Client

client = Client(timeout=420)
print(client.devices())
phone = client.device("从设备列表复制目标 ID")
phone.prepare()
phone.open_window()
image = phone.screenshot()
with open("phone.png", "wb") as output:
    output.write(image.png)
```

有线或无线触控需要设备信任、绑定、开发者模式和匹配的 DDI。输入前通过 `with phone:` 获取独占租约并在退出时自动释放。只截图可直接调用 `screenshot()`。操作超时后先查状态，避免重复执行。

多台设备可用 `client.acquire_controls(device_ids, seconds=60)` 并行获取租约。返回值按设备 ID 对应已获租约的 `Device` 或该设备的 `MirrorError`。对获取成功的设备，在使用完毕后调用 `release()`。
如果 `release()` 遇到限流或连接中断，可以再次调用它完成释放。释放未确认时，SDK 会暂缓这个对象上的新输入。
用 `result = phone.wait_for_text("确认", timeout=10)` 等待画面中的唯一匹配。先检查 `result["matched"]`，再读取归一化坐标和几何版本。MCP 工具 `wait_for_text(device_id, text, timeout=10)` 使用同一逻辑。超时返回最后一次结果，等待期间几何版本变化会报错。该操作需要 `screen.capture`，不会点击。

只需要保存图片时，用 `phone.screenshot_png()` 一次请求直接取得 PNG 字节。

多台设备已在投屏时，用 `client.screenshots(device_ids)` 并行取图。结果按设备 ID 返回 `Screenshot` 或 `MirrorError`，某台设备失败时仍可使用其他设备的图片。新版 API 在同一个响应里返回 PNG 和几何版本。根据图片点击时，传入 `phone.tap(x, y, geometry_version=shot.geometry["version"])`，过期几何会在派发前被拒绝。

在 MCP 客户端以 stdio 启动 `iphonemirror-mcp` 或 `python -m iphonemirror.mcp_server`，并传入上面的环境变量。设备枚举、控制所有权、截图、输入和设备管理仍受桌面应用的权限及租约约束。

## 开发版扩展

请使用同一构建的客户端、桥接器和 SDK。仓库内的 stdio MCP 提供 85 个工具。更新后重启 MCP 服务并重新读取工具列表。下面沿用上文的 `phone`，先读取画面，再按设备能力进行双指放大。

```python
state = phone.snapshot(include_image=False)
print(state["ocr"]["text"])
g = state["geometry"]
if state["device"]["capabilities"]["touchBatch"]:
    with phone:
        phone.pinch(g["width"]/2, g["height"]/2, min(g["width"], g["height"])/8,
                    scale=1.5, geometry_version=g["version"])
```

新手势使用截图像素。原有 MCP 的 `tap` 和 `swipe` 仍使用 0 到 1 的比例。调用 `long_press`、`double_tap`、`scroll`、`swipe_back`、`pinch`、`rotate`、`touch_path` 可直接派发手势。按住时使用 `touch_down`、`touch_move`、`touch_up` 或 `touch_batch`，批量返回的 `touchIds` 与动作顺序一致。

- 在租约内使用 `phone.hotkey(["CMD", "C"])`、`key_down`、`key_up`、`shortcut("control_center")` 和 `release_all()`。MCP 中系统快捷操作名为 `press_shortcut`。使用 `close_app`、`restart_app` 按 Bundle ID 操作应用。
- 使用 `read_clipboard()` 读文本，`read_clipboard_image()` 读 PNG 字节。租约内可用 `write_clipboard(text)`、`write_clipboard_image(data)` 写入。MCP 写入图片使用 Base64。
- `ocr_full()`、`ocr_region(x, y, width, height)` 和 `orientation()` 不需要租约。`client.events()` 订阅投屏会话，`client.events(devices=True)` 订阅设备变化，用完关闭迭代器。MCP 的 `wait_for_event` 每次等待一个事件。
- `client.events(timeout=10)` 的总等待时间为 10 秒，收到心跳不会延长等待。长按、滑动、滚动、路径、缩放和旋转手势执行期间会自动续用原租约。续租失败时请先检查设备状态，SDK 不会重放手势。
- 在租约外使用 `start_capture()`、`stop_capture()`、`stop_control()`、`start_recording()`、`stop_recording()`。用 `recording_status()` 查看是否待保存。

```python
with phone:
    phone.upload_file("local.txt", "report.txt")
    prior = phone.stat_file("report.txt")
    phone.move_file("report.txt", "archive.txt", prior)
```

其他文件方法有 `shared_document_apps()`、`file_roots()`、`make_directory`、`set_file_time`、`delete_file`。共享文档在 Python 中传 `root="documents", bundleId="com.example.app"`，在 MCP 中传 `root="documents"` 和 `scope={"bundleId":"com.example.app"}`。权限和覆盖条件见[中文 API 说明](AUTOMATION.md#设备文件)。
