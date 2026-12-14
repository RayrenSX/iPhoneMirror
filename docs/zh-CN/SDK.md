# Python SDK 与 stdio MCP

[文档索引](../README.md) · [English SDK guide](../../sdk/python/README.md)

需要 Python 3.10 或更新版本。在 Mirract 中启用本地自动化 API，把地址和密钥传给 SDK 或 MCP 客户端。 [本地自动化 API](AUTOMATION.md)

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
