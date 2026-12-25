# Mirract 官网

简体中文为默认首页，另外提供繁體中文、English 和日本語。主下载按钮指向 GitHub 最新稳定版，下载区另有所有版本的入口。

## 本地预览

在仓库根目录使用 Node.js 20 或更新版本生成站点。用 Python 启动本地预览服务。

```powershell
node website/build.mjs
python -m http.server 4173 --bind 127.0.0.1 --directory outputs/iPhoneMirror-main/website
```

在浏览器打开 [本地预览](http://127.0.0.1:4173/)。也可以在构建后直接打开 `outputs/iPhoneMirror-main/website/index.html`，本地文件模式下的页面导航需要启用 JavaScript。

## 部署到自有域名

将命令中的示例地址替换为实际访问地址后重新生成。构建会加入各语言的 canonical 和 hreflang 链接以及社交分享信息。

```powershell
node website/build.mjs --origin https://example.com
```

将 `outputs/iPhoneMirror-main/website` 中的内容发布到静态托管服务的站点根目录。保留所有子目录，包括各语言的 `docs/` 和 `support/`，并启用目录下 `index.html` 的访问。将已购买的域名绑定到该站点，按托管服务提供的记录配置 DNS 并启用 HTTPS。可用 `--out` 指定其他输出目录。

## 搜索引擎收录

正式站构建时指定 `--origin https://mirract.cn`。构建会生成根目录的 `robots.txt`、`sitemap.xml` 和各页面的 JSON-LD。页面中的 hreflang 指向同一栏目在其他语言下的版本。站点地图只列出正式网址，不使用构建日期作为内容更新时间。

用 `node --test tests/website_seo.test.mjs tests/website_region.test.mjs` 检查生成结果。预览请使用单独的输出目录，避免复用正式站文件。发布时保留站点已有的 IndexNow 密钥文件和站长验证文件。构建本身不发送请求。上线并验证公开页面后，仅向 IndexNow 提交新增、更新或删除的地址。

## 更新内容

首页文案位于 `content.mjs`，文档与赞赏页的四种译文位于 `handbook.mjs`。首页使用用户指南里的实机截图 `docs/images/user-guide/mirract-usb-live.png`，四种语言共用同一张原图。

## 按访问地区显示 Gitee

所有访客都能访问 GitHub。首页、使用指南和页脚在中国大陆额外提供 Gitee 入口。发行页包含 GitHub 原站及第三方镜像链接。不要把 Gitee 的 releases/tag 路径当作安装包下载地址。

浏览器仅在 HTTP(S) 页面请求同域的 `/cdn-cgi/trace`，只判断是否有独立一行 `loc=CN`。不依赖浏览器语言。直接打开本地文件、普通静态服务器未配置地区接口、请求失败或超过 2.5 秒时，保留默认 GitHub 入口。

部署时先检查该路径。如果站点代理已返回相应格式，无需额外配置。自建 Nginx 可用 GeoIP2 模块与本地国家库提供相同格式的最小响应。以下示例假设已安装模块和数据库，且 Nginx 能获取真实访客 IP。

```nginx
# http 块，根据实际路径调整
geoip2 /usr/share/GeoIP/GeoLite2-Country.mmdb {
    $visitor_country country iso_code;
}

# 对应站点的 server 块
location = /cdn-cgi/trace {
    default_type text/plain;
    add_header Cache-Control "private, no-store" always;
    return 200 "loc=$visitor_country\n";
}
```

该路径应绕过共享缓存。上线后分别从大陆和境外访问，确认地区响应与首页、指南、页脚入口一致。源码回归测试使用 `node --test tests/website_region.test.mjs`。
