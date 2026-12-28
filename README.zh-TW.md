## 🚨 `mirract[.]app` 是冒牌網站，請勿下載！

該網站提供的 `Mirract.v1.8.5b.zip` 內含高度可疑的執行檔 **`Mirract.exe`**。**請勿執行此檔案或授予其系統管理員權限。**

`iphonemirror[.]cn` 也與本專案無關，請勿從該網站下載軟體。

**[從 GitHub Releases 下載官方版本](https://github.com/RayrenSX/iPhoneMirror/releases)** · [官方網站 · mirract.cn](https://mirract.cn/)

---

<p align="center">
  <img src="src/App/Assets/mirract.png" width="96" alt="Mirract 圖示">
</p>

<h1 align="center">Mirract</h1>

<p align="center">
  <strong>在 Windows 上鏡像顯示並操作你的 iPhone 或 iPad。</strong><br>
  USB 與 AirPlay · 系統音訊 · 多部裝置 · 錄影與直播
</p>

<p align="center">
  <a href="docs/releases/README.md"><img src="https://img.shields.io/badge/version-1.8.5-2763CA" alt="1.8.5"></a>
  <a href="https://github.com/RayrenSX/iPhoneMirror/actions/workflows/windows-build.yml"><img src="https://img.shields.io/github/actions/workflow/status/RayrenSX/iPhoneMirror/windows-build.yml?branch=main&label=build" alt="Windows 組建"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--only-3DA639.svg" alt="GPL-3.0-only"></a>
  <a href="https://qm.qq.com/q/3mQLkBm7gs"><img src="https://img.shields.io/badge/QQ-1050045279-12B7F5?logo=qq&amp;logoColor=white" alt="QQ 群組 1050045279"></a>
</p>

<p align="center">
  <a href="https://mirract.cn/">官方網站 · mirract.cn</a> · <a href="#下載">下載</a> · <a href="#快速入門">快速入門</a> · <a href="#反向控制方式與使用條件">反向控制條件</a> · <a href="#從原始碼建置">從原始碼建置</a> · <a href="docs/USER_GUIDE.md">使用指南（簡中）</a> · <a href="docs/zh-CN/DONATE.md">支持專案（簡中）</a>
</p>

<p align="center"><a href="README.en.md">English</a> · <a href="README.zh-CN.md">简体中文</a> · <a href="README.zh-HK.md">繁體中文（香港）</a> · <strong>繁體中文（台灣）</strong> · <a href="README.ja.md">日本語</a> · <a href="README.es.md">Español</a></p>

![Mirract 主視窗](docs/images/user-guide/mirract-main.jpg)

Mirract 是一款開放原始碼的 Windows 螢幕鏡像工具。透過 USB 傳輸線或區域網路上的 AirPlay，就能在電腦上看到 iPhone 或 iPad 的畫面、聽到系統聲音。你也可以使用滑鼠與鍵盤操作裝置、開啟獨立視窗、錄影或直播。鏡像的影像與音訊都在本機處理，不經雲端轉送。

## 社群交流

歡迎加入 QQ 群組，分享使用心得、回報問題或提出功能建議。

[**QQ 群組 1050045279**](https://qm.qq.com/q/3mQLkBm7gs)

## 下載

**Windows 10 / 11 x64** · 目前不支援 Windows ARM64 · 內含 .NET 執行階段與驅動程式管理員

| 版本 | 安裝版 | 可攜式版本 | 驗證 | 更新內容 |
| --- | :---: | :---: | :---: | :---: |
| **穩定版（建議）**<br>[1.8.5](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.5) | **[下載 EXE](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/Mirract-Setup-v1.8.5-x64.exe)**<br>194.1 MiB | **[下載 ZIP](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/Mirract-v1.8.5-win-x64.zip)**<br>304.0 MiB | [SHA-256](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/SHA256SUMS.txt) | [版本說明](docs/releases/v1.8.5.zh-TW.md) |
| **預覽版**<br>[1.8.6-pre3](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre3) | **[下載 EXE](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/Mirract-Setup-v1.8.6-pre3-x64.exe)**<br>194.4 MiB | **[下載 ZIP](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/Mirract-v1.8.6-pre3-win-x64.zip)**<br>304.5 MiB | [SHA-256](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/SHA256SUMS.txt) | [版本說明](docs/releases/v1.8.6-pre3.zh-TW.md) |

- **首次安裝**建議下載穩定版 EXE。若使用可攜式版本，請將 ZIP 完整解壓縮，再執行 `iPhoneMirror.exe`。
- **預覽版**改善了 RIFE 補幀時靜態文字閃爍的問題，並改善取消啟動鏡像後的 USB 連線復原流程。
- **[更新現有版本（簡中）](docs/USER_GUIDE.md#自动更新)** 時，請沿用原本的安裝版或可攜式版本，以保留設定與裝置設定檔。

[所有版本](https://github.com/RayrenSX/iPhoneMirror/releases) · [更新記錄](CHANGELOG.zh-TW.md)

> 下載後可用表中的 SHA-256 核對檔案。由於發行套件尚未使用商用程式碼簽章，Windows 可能會顯示 SmartScreen 或「未知的發行者」警告。iOS 更新可能影響 USB 與 AirPlay 的相容性，請參閱所用版本的版本說明。

## 快速入門

以下步驟適用於 [Mirract 1.8.5](docs/releases/v1.8.5.zh-TW.md)。

### 首次啟動

開啟 Mirract，依照「首次使用助手」的指示選擇偏好設定與連線方式、檢查驅動程式、綁定裝置並儲存顯示設定。若要在電腦上操作裝置，請一併完成相應的反向控制設定。若要完成略過的步驟，請先停止螢幕鏡像與反向控制，再選取「設定 → 應用程式 → 首次使用助手 · 重新設定」。[首次設定說明（簡中）](docs/FIRST_RUN_SETUP.md)

### 使用 USB 傳輸線

1. 啟動 Mirract，以傳輸線連接 iPhone 或 iPad。解鎖裝置，出現「信任此電腦？」時點選「信任」。
2. 若尚未完成驅動程式設定，請在左側選取「驅動程式」，依指示安裝所需的驅動程式與 Apple USB 支援。
3. 在「螢幕鏡像來源」選取裝置，按一下「開始螢幕鏡像」。

請使用隨附的驅動程式管理員來安裝、修復或解除安裝驅動程式。**請勿使用 Zadig 取代 Apple 父裝置的驅動程式。** [驅動程式與連線說明（簡中）](docs/USER_GUIDE.md#安装和管理有线驱动)

### 使用 AirPlay

1. 讓電腦與 iPhone 或 iPad 連上同一個區域網路，並保持 Mirract 開啟。
2. 在裝置上開啟「控制中心」，點選「螢幕鏡像輸出」，再選取接收端。預設名稱為 `Mirract AirPlay`。

你可以在「設定 → 投影 → 無線 AirPlay」變更接收端名稱與畫質。若找不到接收端或連線後畫面全黑，請參閱[無線連線與防火牆說明（簡中）](docs/USER_GUIDE.md#airplay-无线投屏)。

## 反向控制方式與使用條件

螢幕鏡像與反向控制需要分別設定。**iOS / iPadOS 17.4 的最低版本限制只適用於 USB 與無線觸控反向控制。** 一般 USB 與 AirPlay 鏡像另有各自的相容性條件。

### USB 與無線觸控反向控制

- **系統需求**為 iOS / iPadOS 17.4 或更新版本。請開啟開發者模式，準備符合系統版本的開發者映像檔（DDI），並確認裝置通過 HID 服務驗證。實際相容性也取決於機型與系統版本的組合。
- **USB 有線控制**需要用傳輸線連接裝置。請解鎖裝置、信任這部電腦，再依程式指示完成設定。
- **無線控制**需要先配對裝置，並確認裝置與電腦能在同一個區域網路上互相連線。首次配對或準備 DDI 時可能需要接上 USB 傳輸線。選取 AirPlay 接收端不會自動完成反向控制配對。
- **鍵盤映射**僅適用於上述兩種觸控方式。藍牙控制不支援此功能。[設定步驟與限制（簡中）](docs/USER_GUIDE.md#有线与无线反向控制) · [鍵盤映射（簡中）](docs/KEYBOARD_MAPPING.md)

### 藍牙控制

- **電腦**須執行 Windows 10 1809 或更新版本。請確認藍牙介面卡與驅動程式支援 BLE 周邊裝置模式（Peripheral role）。一般藍牙連線功能無法保證支援此模式。
- **裝置**須支援輔助觸控的滑鼠與鍵盤輸入。在 iPhone 上前往「設定 → 輔助使用 → 觸控 → 輔助觸控」並開啟此功能，iPad 可略過這一步。接著依指示完成 HID 配對與裝置綁定。
- **適用範圍**為滑鼠指標與鍵盤操作。無需符合上述 17.4 版本限制、開啟開發者模式、準備 DDI、另裝 App 或越獄。藍牙控制不支援真正的多點觸控或鍵盤映射。[藍牙設定與相容性（簡中）](docs/USER_GUIDE.md#蓝牙反向控制)

> **僅限開發版**　`main` 支援在有線或無線 Universal HID 反向控制時[使用電腦輸入法](docs/KEYBOARD_MAPPING.md#游戏中临时使用电脑输入法)（簡中說明）。可自訂快速鍵或使用滑鼠側鍵暫時切換。

## 主要功能

- **在桌面上使用手機**。播放系統音訊，為獨立視窗設定全螢幕、最上層顯示與透明度。螢幕圓角會依機型調整。
- **同時查看多部裝置**。每部裝置都有獨立的工作階段與視窗。切換主預覽時，其他裝置可以繼續鏡像顯示。
- **使用滑鼠與鍵盤**。藍牙、USB 與無線反向控制都可搭配快速鍵。USB 與無線觸控方式另支援鍵盤映射。請先確認[反向控制條件](#反向控制方式與使用條件)。
- **製作簡報、錄影與直播**。擷取螢幕畫面、錄影，或透過 RTMP / SRT / WHIP 串流。OBS 可擷取不含操作介面的獨立視窗，Windows 11 另支援虛擬攝影機。[輸出指南（簡中）](docs/OBS_OUTPUT.md)
- **管理裝置與自動化工作**。瀏覽 App 和檔案、使用開發人員工具，或透過本機 HTTP API、Python SDK 與 MCP 執行指令碼。[裝置管理（簡中）](docs/DEV_DEVICE_HUB.zh-CN.md) · [自動化（簡中）](docs/zh-CN/SDK.md)

## 使用指南與協助

下列指南以簡體中文撰寫。

| 想完成的工作 | 參考文件 |
|---|---|
| 傳送檔案、辨識文字或執行工作流程 | [選擇傳輸方式](docs/USER_GUIDE.md#选择文件传输方式) · [螢幕截圖與文字辨識](docs/USER_GUIDE.md#截图与复制画面文字) · [建立工作流程](docs/USER_GUIDE.md#创建第一个工作流) |
| 瞭解完整操作步驟、相容性與常見問題 | [使用指南](docs/USER_GUIDE.md) |
| 設定按鍵、錄影、串流與 OBS | [鍵盤映射](docs/KEYBOARD_MAPPING.md) · [媒體輸出](docs/OBS_OUTPUT.md) |
| 串接本機 API 或查閱技術文件 | [HTTP API](docs/zh-CN/AUTOMATION.md) · [文件索引](docs/README.md) |
| 排除連線失敗、黑畫面或反向控制無回應的問題 | [常見問題](docs/USER_GUIDE.md#常见问题) · [問題回報指南](docs/zh-CN/SUPPORT.md) |

## 從原始碼建置

在 **Windows 10 / 11 x64** 上準備下列工具。

- Visual Studio 2026 Build Tools 的 C++ 桌面開發元件，包括 MSVC、Windows SDK 與 CMake 3.25 或更新版本。
- .NET 10 SDK，版本與 `rollForward` 設定請參閱 [`global.json`](global.json)。封裝反向控制橋接程式需使用 Python 3.13 x64。
- MSYS2 UCRT64、GStreamer、libplist、OpenSSL 等相依套件，供預設會建置的選用元件 UxPlay 使用。完整套件清單請參閱 [Windows 建置工作流程](.github/workflows/windows-build.yml)。首次還原相依套件需要網際網路連線。

在 PowerShell 中執行下列命令。

```powershell
git clone https://github.com/RayrenSX/iPhoneMirror.git
cd iPhoneMirror
./build.ps1 -Configuration Release
```

預設指令碼會編譯原生核心與 WPF 應用程式、封裝 Python 橋接程式、執行測試並產生獨立部署版本。一般建置的執行檔為 `outputs/iPhoneMirror/iPhoneMirror.exe`，請保留整個輸出資料夾。

若要進行偵錯建置與測試，並略過獨立部署版本的發行步驟，請執行下列命令。

```powershell
./build.ps1 -Configuration Debug -NoPublish
```

使用 `-NoPublish` 仍會準備原生相依元件與橋接程式。在本機執行 WPF 執行階段測試需要互動式桌面環境。其他參數、安裝程式封裝與個別功能測試請參閱[開發與測試指南（簡中）](docs/DEVELOPMENT.md)。

## 專案架構

WPF 主程式管理裝置、工作階段與使用者介面，C++ 核心處理影像與音訊。反向控制透過獨立的輸入通道將操作傳回裝置。驅動程式由獨立的驅動程式管理員負責安裝與維護。

```mermaid
flowchart LR
    Device["iPhone / iPad"] -->|USB| Core["C++ 影音核心"]
    Device -->|AirPlay| Wireless["WirelessHost / UxPlayHost"]
    Wireless --> Core
    Core --> Output["預覽 / 音訊 / 錄影與直播"]
    App["WPF 主程式"] -->|工作階段與設定| Core
    App -->|滑鼠與鍵盤輸入| Control["BLE HID / iUsbBridge"]
    Control --> Device
```

| 模組 | 功能 |
|---|---|
| `src/App` | .NET / WPF 介面、多部裝置的工作階段、輸入路由、自動化 API 與更新 |
| `src/Core` | C++20 核心、USB / QuickTime、解碼、D3D11 轉譯與 WASAPI 音訊 |
| `src/WirelessHost` / `src/UxPlayHost` | 接收 AirPlay / DLNA，提供 UxPlay 備用接收端，透過 IPC 連接核心 |
| `tools/usb_touch_bridge.py` / `tools/iostouch` | 以 Python 實作 CoreDevice 反向控制、準備 DDI 並管理裝置，封裝為 `iUsbBridge.exe` |
| `src/DriverInstaller` / `src/VirtualCamera` | 獨立的驅動程式管理員與 Windows 11 虛擬攝影機元件 |
| `src/Shared` / `src/SharedUI` / `sdk/python` | 共用邏輯、使用者介面元件與 Python SDK / MCP |

通訊協定、處理程序間的通訊及完整資料流程請參閱[架構說明（簡中）](docs/ARCHITECTURE.md)。

## 參與專案

歡迎透過 [GitHub Issues](https://github.com/RayrenSX/iPhoneMirror/issues) 回報問題或提出建議，也可以加入 **QQ 群組 1050045279** 討論。回報時請附上程式版本、Windows 與 iOS / iPadOS 版本、連線方式及重現步驟。分享記錄檔前，請先移除裝置識別碼與個人資訊。

你可以從改善文件、翻譯、回報裝置相容性或修正程式錯誤開始。提交程式碼前請閱讀[貢獻指南（簡中）](docs/zh-CN/CONTRIBUTING.md)。建置環境與驗證方式請參閱[開發與測試（簡中）](docs/DEVELOPMENT.md)，模組關係請參閱[架構說明（簡中）](docs/ARCHITECTURE.md)。

如發現安全性漏洞，請[私下通報](https://github.com/RayrenSX/iPhoneMirror/security/advisories/new)。

## 支持專案

Mirract 免費且開放原始碼。你可以自由贊助後續開發與維護，所有功能皆可免費使用。

[微信支付與支付寶（簡中）](docs/zh-CN/DONATE.md#微信支付和支付宝) · [PayPal（簡中）](docs/zh-CN/DONATE.md#paypal)

也感謝你在 GitHub 上給予星號、提供意見或參與開發。

## 社群移植版本

感謝社群開發者將 Mirract 移植到其他平台。以下版本由各自的作者獨立維護，功能、下載方式與相容性請以各專案的說明為準。

| 平台 | 維護者 | 專案 |
|---|---|---|
| Linux | [@furruka](https://github.com/furruka) | [原始碼](https://github.com/furruka/iPhoneMirror) · [移植說明](https://github.com/furruka/iPhoneMirror/blob/linux-port/docs/LINUX_PORT.md) |
| HarmonyOS（鴻蒙 PC） | [@zhangziqizZ](https://github.com/zhangziqizZ) / Bilibili @Fantasy_zzq | [原始碼](https://github.com/zhangziqizZ/iPhoneMirror) · [移植說明](https://github.com/zhangziqizZ/iPhoneMirror/blob/main/docs/移植说明.md) |

## 授權與致謝

Mirract 自有程式碼採用 [GPL-3.0-only](LICENSE) 授權。散布修改版時，請遵守 GPLv3 關於提供原始碼、保留著作權聲明及採用相同授權條款的規定。第三方元件各自適用其授權條款，詳見[第三方聲明（簡中）](docs/zh-CN/THIRD_PARTY_NOTICES.md)。

感謝 [danielpaulus/quicktime_video_hack](https://github.com/danielpaulus/quicktime_video_hack) 與 [chotgpt/quicktime_video_hack_windows](https://github.com/chotgpt/quicktime_video_hack_windows) 提供通訊協定研究資料。

Apple、iPhone、iOS 與 QuickTime 均為 Apple Inc. 的商標。Mirract 與 Apple Inc. 無隸屬關係，亦未獲其贊助或認可。
