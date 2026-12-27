# 本地化维护

主程序和驱动管理器支持简体中文、繁體中文（香港）、繁體中文（台灣）、English、日本語和 Español。在「设置 → 应用」选择语言，也可跟随系统。用户操作见[使用指南](USER_GUIDE.md)。

## 语言范围

- 主程序、驱动管理器、安装器和[推流验证页面](../tools/srs-lab/README.md)覆盖 `zh-CN`、`zh-HK`、`zh-TW`、`en-US`、`ja-JP`、`es-ES`。界面测试的语言列表见 [SupportedUiCultures](../src/SharedUI/Services/SupportedUiCultures.cs)。
- [项目网站](../website/README.md)使用简体中文、通用繁体中文、英语和日语。网站的 `zh-Hant` 与应用中独立维护的香港和台灣资源分开管理。
- [发布说明](releases/README.md)使用英文正文和四份译文。西班牙语界面目前显示英文更新说明。文件名和回退规则见[开发指南](DEVELOPMENT.md)。

## 修改入口

| 内容 | 位置 |
|---|---|
| 主程序 | `src/App/Localization/Strings.*.xaml` |
| 驱动管理器 | `src/DriverInstaller/Localization/Strings.*.xaml` |
| 安装器 | `installer/Languages` 及安装脚本的语言消息 |
| 启动失败、清理与测试网页 | 对应脚本和页面的现有语言表 |
| 台湾更新说明 | `CHANGELOG.zh-TW.md` |

新增或删除资源键时同步各语言；保留占位符、快捷键、文件过滤器、链接和换行含义。产品名、协议名、设备自报名称及原始系统错误保持原文。静态扫描未找到引用不代表资源无用，需检查动态拼接和运行时入口。

台灣譯文使用「設定、軟體、螢幕、滑鼠、資料夾、網路、資訊、音訊、裝置、記錄檔、解析度、快速鍵」等當地用語；香港與台灣字典獨立維護，不以簡繁字形轉換代替翻譯。新增頁面沿用現有動態資源與語言切換機制。

## 校验

从仓库根目录运行：

```powershell
./scripts/verify_localization.ps1
python -X utf8 scripts/audit_localization.py --summary
./scripts/verify_localization_surfaces.ps1
```

`verify_localization_surfaces.ps1` 还会测试清理工具和验证网页，准备 Inno Setup 并检查安装器语言文件。首次运行需要联网下载缺少的依赖。

需要逐键对照表时再生成，报告位于忽略的 `work/diagnostics/localization/LOCALIZATION-AUDIT.md`，不作为现行说明提交：

```powershell
python -X utf8 scripts/audit_localization.py --write-report --summary
```

静态校验覆盖资源完整性、格式和引用，不能证明翻译自然或页面可读。修改界面文字后，还需按[开发指南](DEVELOPMENT.md#测试入口与覆盖范围)执行相关运行时检查，在六种语言、浅深主题和长文本场景查看截断、重叠与键盘访问。
