# Mirract 官网

简体中文为默认首页，另外提供繁體中文、English 和日本語。每种语言都有可直接访问的静态页面，下载入口指向项目的 GitHub Releases。

## 本地预览

在仓库根目录使用 Node.js 20 或更新版本生成站点。用 Python 启动本地预览服务。

```powershell
node website/build.mjs
python -m http.server 4173 --bind 127.0.0.1 --directory outputs/iPhoneMirror-main/website
```

在浏览器打开 [本地预览](http://127.0.0.1:4173/)。

## 部署到自有域名

将命令中的示例地址替换为实际访问地址后重新生成。构建会加入各语言的 canonical 和 hreflang 链接以及社交分享信息。

```powershell
node website/build.mjs --origin https://example.com
```

将 `outputs/iPhoneMirror-main/website` 中的内容发布到静态托管服务的站点根目录。保留所有子目录，包括各语言的 `docs/` 和 `support/`，并启用目录下 `index.html` 的访问。将已购买的域名绑定到该站点，按托管服务提供的记录配置 DNS 并启用 HTTPS。可用 `--out` 指定其他输出目录。

## 更新内容

首页文案位于 `content.mjs`，文档与赞赏页的四种译文位于 `handbook.mjs`。首页使用用户指南里的实机截图 `docs/images/user-guide/mirract-usb-live.png`，四种语言共用同一张原图。
