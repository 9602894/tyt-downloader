# tyt下载 (tyt-downloader)

类似迅雷的 Windows 本地下载工具。**无账号、无云端哈希审查、纯本地下载。**

## 引擎（说清楚，不换名糊弄）

- 下载引擎是**官方 aria2 1.37.0 Windows 二进制**（GPL-2.0-or-later），随包内置在 `aria2\` 文件夹，
  程序通过本机 127.0.0.1 随机端口 + 随机 secret 的 JSON-RPC 驱动它。
  aria2 许可证在安装目录 `aria2\COPYING`，源码：https://github.com/aria2/aria2
- 界面是自己写的 C# WinForms（.NET 8），架构参考 Motrix（MIT，aria2 外壳）的任务模型。
  Gopeed（GPL-3.0）只作协议参考，没有抄它的代码。

## 加速（真加速，但没有云端加速）

**没有迅雷的服务器加速/离线下载**，速度取决于源站和做种者；没人做种的磁力依然没速度。
能拉满的都拉满了，极速模式默认开（设置里可切均衡）：

- HTTP：16 连接分段（aria2 官方上限）、同一文件多 URI 并行多源、备用链接、
  GitHub 镜像与原链接并行下载、http pipelining、disk-cache、慢连接淘汰与重试调优。
- BT/磁力：25 个内置公共 tracker 自动附加（可一键从 ngosang/trackerslist 更新）、
  DHT、PEX、本地发现、极速档 200 peers、web seed、顺序下载/首尾块优先、
  UPnP/NAT-PMP 端口映射自动尝试（状态在设置页显示，失败不影响下载）。
- 每个任务右键有「⚡ 加速」：应用极速参数＋刷新 tracker＋继续任务。

## 支持的链接

磁力、.torrent 文件、http/https/ftp、metalink（.meta4/.metalink）、
thunder:// / qqdl:// / flashget://（自动解码成 http）。

**暂不支持**：ed2k、m3u8 分片合并——粘贴这类链接界面会明确提示，不会静默失败。

## 功能

新建任务（粘贴/拖放/剪贴板提示）、全部/下载中/已完成分类、暂停/继续/删除
（可选同时删文件）、打开文件/所在目录、复制链接、种子文件列表勾选下载、
断点续传与重启恢复（aria2 session）、保存目录/同时下载数/连接数/限速/
做种比例与时间/顺序下载/手动代理（默认直连，绝不改系统代理）/
磁力与 .torrent 文件关联、GitHub 镜像加速开关。
日志（东八区）写在 `%APPDATA%\tyt-downloader\logs\download.log`，界面可一键复制。
卸载只删程序文件，不删下载文件和任务数据。

## 构建

GitHub Actions（Windows）：拉取官方 aria2 并校验 SHA-256 → 发布自包含 exe →
Inno Setup 打安装包 → 安装后真启动自测（本地限速 HTTP 加速对比、本地 tracker
做种磁力下载、文件选择、重启恢复、无残留进程、界面截图）→ 全过才发 Release。
