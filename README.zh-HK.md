## 🚨 `mirract[.]app` 是冒牌網站，請勿下載！

該網站提供的 `Mirract.v1.8.5b.zip` 內含高度可疑的執行檔 **`Mirract.exe`**。**請勿執行該檔案或授予其管理員權限。**

`iphonemirror[.]cn` 亦與本項目無關，請勿從該網站下載軟件。

**[從 GitHub Releases 下載官方版本](https://github.com/RayrenSX/iPhoneMirror/releases)** · [官方網站 · mirract.cn](https://mirract.cn/)

---

<p align="center">
  <img src="src/App/Assets/mirract.png" width="96" alt="Mirract 圖示">
</p>

<h1 align="center">Mirract</h1>

<p align="center">
  <strong>在 Windows 上顯示 iPhone 或 iPad 的畫面，直接用電腦操作裝置。</strong><br>
  USB 及 AirPlay · 系統音訊 · 多部裝置 · 錄影及直播
</p>

<p align="center">
  <a href="docs/releases/README.md"><img src="https://img.shields.io/badge/version-1.8.5-2763CA" alt="1.8.5"></a>
  <a href="https://github.com/RayrenSX/iPhoneMirror/actions/workflows/windows-build.yml"><img src="https://img.shields.io/github/actions/workflow/status/RayrenSX/iPhoneMirror/windows-build.yml?branch=main&label=build" alt="Windows 編譯"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--only-3DA639.svg" alt="GPL-3.0-only"></a>
  <a href="https://qm.qq.com/q/3mQLkBm7gs"><img src="https://img.shields.io/badge/QQ-1050045279-12B7F5?logo=qq&amp;logoColor=white" alt="QQ 群組 1050045279"></a>
</p>

<p align="center">
  <a href="https://mirract.cn/">官方網站 · mirract.cn</a> · <a href="#下載">下載</a> · <a href="#快速入門">快速入門</a> · <a href="#反向控制方式及使用要求">反向控制要求</a> · <a href="#從源碼編譯">從源碼編譯</a> · <a href="docs/USER_GUIDE.md">使用指南（簡中）</a> · <a href="docs/zh-CN/DONATE.md">支持項目（簡中）</a>
</p>

<p align="center"><a href="README.en.md">English</a> · <a href="README.zh-CN.md">简体中文</a> · <strong>繁體中文（香港）</strong> · <a href="README.zh-TW.md">繁體中文（台灣）</a> · <a href="README.ja.md">日本語</a> · <a href="README.es.md">Español</a></p>

![Mirract 主視窗](docs/images/user-guide/mirract-main.jpg)

Mirract 是一款在 Windows 上使用的開源螢幕鏡像工具。你可以用 USB 連接線，亦可透過區域網絡使用 AirPlay，將 iPhone 或 iPad 的畫面和系統聲音傳送到電腦。連接後可用滑鼠及鍵盤控制裝置、開啟獨立視窗、錄影或直播。鏡像的影音內容由電腦直接處理，毋須經雲端轉送。

## 社群交流

歡迎加入 QQ 群組，與其他用戶分享使用心得、反映問題及提出功能建議。

[**QQ 群組 1050045279**](https://qm.qq.com/q/3mQLkBm7gs)

## 下載

**Windows 10 / 11 x64** · 暫不支援 Windows ARM64 · 已包括 .NET 執行階段及驅動程式管理員

| 版本 | 安裝版 | 可攜式版本 | 驗證 | 更新內容 |
| --- | :---: | :---: | :---: | :---: |
| **穩定版（推薦）**<br>[1.8.5](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.5) | **[下載 EXE](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/Mirract-Setup-v1.8.5-x64.exe)**<br>194.1 MiB | **[下載 ZIP](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/Mirract-v1.8.5-win-x64.zip)**<br>304.0 MiB | [SHA-256](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.5/SHA256SUMS.txt) | [版本說明](docs/releases/v1.8.5.zh-HK.md) |
| **預覽版**<br>[1.8.6-pre3](https://github.com/RayrenSX/iPhoneMirror/releases/tag/v1.8.6-pre3) | **[下載 EXE](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/Mirract-Setup-v1.8.6-pre3-x64.exe)**<br>194.4 MiB | **[下載 ZIP](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/Mirract-v1.8.6-pre3-win-x64.zip)**<br>304.5 MiB | [SHA-256](https://github.com/RayrenSX/iPhoneMirror/releases/download/v1.8.6-pre3/SHA256SUMS.txt) | [版本說明](docs/releases/v1.8.6-pre3.zh-HK.md) |

- **首次使用**建議下載穩定版 EXE。如選擇可攜式版本，請先解壓縮 ZIP 內的所有檔案，再執行 `iPhoneMirror.exe`。
- **預覽版**減少了 RIFE 補幀時靜態文字閃爍的情況，並改善取消啟動鏡像後恢復 USB 連接的流程。
- **[升級現有版本（簡中）](docs/USER_GUIDE.md#自动更新)** 時，請繼續使用原有的安裝版或可攜式版本，以保留設定及裝置設定檔。

[所有版本](https://github.com/RayrenSX/iPhoneMirror/releases) · [更新記錄（英文）](CHANGELOG.md)

> 下載後可按上表的 SHA-256 核對檔案。由於發行套件尚未採用商業程式碼簽署，Windows 或會顯示 SmartScreen 或「未知的發行者」警告。更新 iOS 可能影響 USB 及 AirPlay 的兼容性，請查閱相應的版本說明。

## 快速入門

以下步驟適用於 [Mirract 1.8.5](docs/releases/v1.8.5.zh-HK.md)。

### 首次啟動

首次開啟 Mirract 時，請按照「首次使用助手」的指示選擇偏好設定及連接方式、檢查驅動程式、綁定裝置並儲存顯示設定。如需反向控制，請一併完成所選控制方式的準備工作。如要完成之前略過的步驟，請先停止螢幕鏡像及反向控制，再按「設定 → 應用程式 → 首次使用助手 · 重新設定」。[首次設定說明（簡中）](docs/FIRST_RUN_SETUP.md)

### 使用 USB 連接線

1. 開啟 Mirract，用連接線接駁 iPhone 或 iPad，解鎖裝置，然後在「信任此電腦？」提示中點按「信任」。
2. 如未設定好驅動程式，請在左方選擇「驅動程式」，按照指示安裝所需的驅動程式及 Apple USB 支援。
3. 在「螢幕鏡像來源」選擇裝置，再按「開始螢幕鏡像」。

請使用隨附的驅動程式管理員安裝、修復或移除驅動程式。**切勿使用 Zadig 取代 Apple 父裝置的驅動程式。** [驅動程式及連接說明（簡中）](docs/USER_GUIDE.md#安装和管理有线驱动)

### 使用 AirPlay

1. 將電腦及 iPhone 或 iPad 連接至同一個區域網絡，並保持 Mirract 在運作中。
2. 在裝置上開啟「控制中心」，點按「螢幕鏡像」，然後選擇已設定的接收端。預設名稱為 `Mirract AirPlay`。

你可在「設定 → 投屏 → 無線 AirPlay」更改接收端名稱及畫質。如找不到接收端或連接後畫面全黑，請參閱[無線連接及防火牆說明（簡中）](docs/USER_GUIDE.md#airplay-无线投屏)。

## 反向控制方式及使用要求

螢幕鏡像與反向控制須分開設定。**只有 USB 及無線觸控反向控制須符合下列 iOS / iPadOS 17.4 版本要求。** 一般 USB 及 AirPlay 鏡像各有其兼容條件。

### USB 及無線觸控反向控制

- **系統要求**為 iOS / iPadOS 17.4 或以上版本。你亦須開啟開發者模式，準備與系統版本相符的開發者映像檔（DDI），並通過裝置的 HID 服務驗證。即使版本符合要求，個別型號及系統組合仍可能不兼容。
- **USB 有線控制**需先以連接線接駁裝置。解鎖裝置並信任這部電腦，然後按照程式指示完成設定。
- **無線控制**需先配對裝置，並確保裝置與電腦可在同一個區域網絡互相連線。首次配對或準備 DDI 時，可能要先接上 USB 連接線。在 AirPlay 選擇接收端不會自動完成反向控制配對。
- **鍵盤映射**只適用於上述兩種觸控方式，藍牙控制並不支援。[設定步驟及限制（簡中）](docs/USER_GUIDE.md#有线与无线反向控制) · [鍵盤映射（簡中）](docs/KEYBOARD_MAPPING.md)

### 藍牙控制

- **電腦**須使用 Windows 10 1809 或以上版本，藍牙配接器及驅動程式亦須支援 BLE 周邊裝置模式（Peripheral role）。一般藍牙連接功能未必支援此模式。
- **裝置**須支援輔助觸控的滑鼠及鍵盤輸入。在 iPhone 上前往「設定 → 輔助使用 → 觸控 → 輔助觸控」並開啟此功能，iPad 可略過這一步。接着按指示完成 HID 配對及裝置綁定。
- **使用範圍**包括滑鼠指標及鍵盤操作。藍牙控制不受上述 17.4 版本限制，毋須啟用開發者模式、準備 DDI、另裝 App 或越獄。此模式不支援真正的多點觸控或鍵盤映射。[藍牙設定及兼容條件（簡中）](docs/USER_GUIDE.md#蓝牙反向控制)

> **只適用於開發版**　在 `main` 透過有線或無線 Universal HID 反向控制時，可選擇[使用電腦輸入法](docs/KEYBOARD_MAPPING.md#游戏中临时使用电脑输入法)（簡中說明），並設定快捷鍵或滑鼠側鍵暫時切換。

## 主要功能

- **在電腦桌面使用手機**。播放系統聲音，設定獨立視窗的全螢幕、置頂及透明度。螢幕圓角會按裝置型號調整。
- **同時檢視多部裝置**。每部裝置各有獨立的連線及視窗。切換主預覽時，其他裝置可繼續鏡像顯示。
- **使用滑鼠及鍵盤**。藍牙、USB 及無線反向控制均可配合快捷鍵使用。USB 及無線觸控亦支援鍵盤映射。請先查閱[反向控制要求](#反向控制方式及使用要求)。
- **製作示範、錄影及直播**。擷取螢幕畫面、錄影或透過 RTMP / SRT / WHIP 串流。OBS 可擷取不含操作介面的獨立視窗。Windows 11 用戶亦可使用虛擬攝影機。[輸出指南（簡中）](docs/OBS_OUTPUT.md)
- **管理裝置及自動執行工作**。瀏覽 App 和檔案、使用開發者工具，或透過本機 HTTP API、Python SDK 及 MCP 接駁自動化指令碼。[裝置管理（簡中）](docs/DEV_DEVICE_HUB.zh-CN.md) · [自動化（簡中）](docs/zh-CN/SDK.md)

## 使用指南及支援

以下指南以簡體中文撰寫。

| 用途 | 參考文件 |
|---|---|
| 傳送檔案、識別文字或執行工作流程 | [選擇傳送方式](docs/USER_GUIDE.md#选择文件传输方式) · [螢幕截圖及文字識別](docs/USER_GUIDE.md#截图与复制画面文字) · [建立工作流程](docs/USER_GUIDE.md#创建第一个工作流) |
| 了解操作步驟、兼容條件及常見問題 | [使用指南](docs/USER_GUIDE.md) |
| 設定按鍵、錄影、串流及 OBS | [鍵盤映射](docs/KEYBOARD_MAPPING.md) · [媒體輸出](docs/OBS_OUTPUT.md) |
| 連接本機 API 或查閱技術資料 | [HTTP API](docs/zh-CN/AUTOMATION.md) · [文件索引](docs/README.md) |
| 處理連接失敗、畫面全黑或反向控制沒有反應的問題 | [常見問題](docs/USER_GUIDE.md#常见问题) · [問題報告指南](docs/zh-CN/SUPPORT.md) |

## 從源碼編譯

請在 **Windows 10 / 11 x64** 安裝以下工具。

- Visual Studio 2026 Build Tools 的 C++ 桌面開發元件，包括 MSVC、Windows SDK 及 CMake 3.25 或以上版本。
- .NET 10 SDK，版本及 `rollForward` 設定見 [`global.json`](global.json)。封裝反向控制橋接程式需要 Python 3.13 x64。
- MSYS2 UCRT64 及 GStreamer、libplist、OpenSSL 等相依套件。預設編譯的選用元件 UxPlay 會用到這些套件，完整清單見 [Windows 編譯工作流程](.github/workflows/windows-build.yml)。首次還原相依套件需要連接互聯網。

在 PowerShell 執行以下命令。

```powershell
git clone https://github.com/RayrenSX/iPhoneMirror.git
cd iPhoneMirror
./build.ps1 -Configuration Release
```

預設指令碼會編譯原生核心及 WPF 應用程式、封裝 Python 橋接程式、執行測試，並產生可獨立執行的版本。一般輸出的執行檔為 `outputs/iPhoneMirror/iPhoneMirror.exe`，請保留整個輸出資料夾。

如要編譯偵錯版本及執行測試，並略過獨立版本的發佈步驟，請執行以下命令。

```powershell
./build.ps1 -Configuration Debug -NoPublish
```

即使使用 `-NoPublish`，指令碼仍會準備原生相依元件及橋接程式。在本機執行 WPF 執行階段測試需要互動式桌面環境。其他參數、安裝程式封裝及個別功能測試見[開發及測試指南（簡中）](docs/DEVELOPMENT.md)。

## 項目架構

WPF 主程式管理裝置、工作階段及用戶介面，C++ 核心負責處理影音。反向控制透過獨立的輸入通道將操作傳回裝置。驅動程式由獨立的驅動程式管理員安裝及維護。

```mermaid
flowchart LR
    Device["iPhone / iPad"] -->|USB| Core["C++ 影音核心"]
    Device -->|AirPlay| Wireless["WirelessHost / UxPlayHost"]
    Wireless --> Core
    Core --> Output["預覽 / 聲音 / 錄影及直播"]
    App["WPF 主程式"] -->|工作階段及設定| Core
    App -->|滑鼠及鍵盤輸入| Control["BLE HID / iUsbBridge"]
    Control --> Device
```

| 模組 | 功能 |
|---|---|
| `src/App` | .NET / WPF 介面、多部裝置的工作階段、輸入路由、自動化 API 及更新 |
| `src/Core` | C++20 核心、USB / QuickTime、解碼、D3D11 渲染及 WASAPI 音訊 |
| `src/WirelessHost` / `src/UxPlayHost` | 接收 AirPlay / DLNA，提供 UxPlay 備用接收端，經 IPC 連接核心 |
| `tools/usb_touch_bridge.py` / `tools/iostouch` | 以 Python 實現 CoreDevice 反向控制、準備 DDI 並管理裝置，封裝為 `iUsbBridge.exe` |
| `src/DriverInstaller` / `src/VirtualCamera` | 獨立的驅動程式管理員及 Windows 11 虛擬攝影機元件 |
| `src/Shared` / `src/SharedUI` / `sdk/python` | 共用邏輯、用戶介面元件及 Python SDK / MCP |

通訊協定、程序之間的通訊及完整數據流程見[架構說明（簡中）](docs/ARCHITECTURE.md)。

## 參與項目

歡迎透過 [GitHub Issues](https://github.com/RayrenSX/iPhoneMirror/issues) 報告問題及提出建議，亦可加入 **QQ 群組 1050045279** 討論。請提供軟件版本、Windows 及 iOS / iPadOS 版本、連接方式和重現問題的步驟。分享記錄檔前，請先移除裝置識別碼及個人資料。

你可以協助改善文件、翻譯、報告裝置兼容情況或修正程式錯誤。提交程式碼前請閱讀[貢獻指南（簡中）](docs/zh-CN/CONTRIBUTING.md)。編譯環境及驗證方法見[開發及測試（簡中）](docs/DEVELOPMENT.md)，模組關係見[架構說明（簡中）](docs/ARCHITECTURE.md)。

如發現保安漏洞，請[私下報告](https://github.com/RayrenSX/iPhoneMirror/security/advisories/new)。

## 支持項目

Mirract 是免費開源軟件。歡迎自願捐款，支持日後的開發及維護。所有功能均可免費使用。

[微信支付及支付寶（簡中）](docs/zh-CN/DONATE.md#微信支付和支付宝) · [PayPal（簡中）](docs/zh-CN/DONATE.md#paypal)

亦感謝你在 GitHub 上給予星號、提供意見或參與開發。

## 社群移植版本

感謝社群開發者將 Mirract 移植至其他平台。以下版本由各自的作者獨立維護，功能、下載方式及兼容性請以各項目的說明為準。

| 平台 | 維護者 | 項目 |
|---|---|---|
| Linux | [@furruka](https://github.com/furruka) | [源碼](https://github.com/furruka/iPhoneMirror) · [移植說明](https://github.com/furruka/iPhoneMirror/blob/linux-port/docs/LINUX_PORT.md) |
| HarmonyOS（鴻蒙 PC） | [@zhangziqizZ](https://github.com/zhangziqizZ) / Bilibili @Fantasy_zzq | [源碼](https://github.com/zhangziqizZ/iPhoneMirror) · [移植說明](https://github.com/zhangziqizZ/iPhoneMirror/blob/main/docs/移植说明.md) |

## 授權及鳴謝

Mirract 自有程式碼按 [GPL-3.0-only](LICENSE) 授權。分發修改版時，請遵守 GPLv3 有關提供源碼、保留版權聲明及採用相同授權條款的規定。第三方元件沿用各自的授權條款，詳見[第三方聲明（簡中）](docs/zh-CN/THIRD_PARTY_NOTICES.md)。

感謝 [danielpaulus/quicktime_video_hack](https://github.com/danielpaulus/quicktime_video_hack) 及 [chotgpt/quicktime_video_hack_windows](https://github.com/chotgpt/quicktime_video_hack_windows) 提供通訊協定研究資料。

Apple、iPhone、iOS 及 QuickTime 均為 Apple Inc. 的商標。Mirract 與 Apple Inc. 並無從屬關係，亦未獲其贊助或認可。
