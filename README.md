# tyt下载 (tyt-downloader)

类似迅雷的 Windows 本地下载工具。**无账号、无云端哈希审查、纯本地下载。**

## 引擎（说清楚，不换名糊弄）

- **BT/磁力引擎：官方 rqbit 9.1.0 Windows 二进制**（Apache-2.0），随包内置在 `rqbit\` 文件夹，
  程序通过本机 127.0.0.1 随机端口 + basic auth 的 HTTP API 驱动它。
  uTP、DHT（IPv4/IPv6）、PEX、本地发现、UPnP 端口映射都是 rqbit 自己的实现。
  许可证在安装目录 `rqbit\LICENSE`，源码：https://github.com/ikatson/rqbit
- **直链引擎：官方 aria2 1.37.0 Windows 二进制**（GPL-2.0-or-later），随包内置在 `aria2\` 文件夹，
  管 http/https/ftp/metalink。许可证在安装目录 `aria2\COPYING`，源码：https://github.com/aria2/aria2
- 界面是自己写的 C# WinForms（.NET 8），架构参考 Motrix（MIT）的任务模型。
  Gopeed（GPL-3.0）只作协议参考，没有抄它的代码。
- **不打包任何迅雷 DLL/SDK。**「发送到迅雷」只是拉起你本机已装的迅雷，
  发送过去的任务受迅雷审查与账号规则；本程序自己的下载不受审查。

## v2 修复：种子没速度

v1 实机反馈种子能下下来但没速度，查到三个真问题，v2 都修了：

1. **防火墙没放行**（主因）：v1 从没给程序/引擎加 Windows 防火墙入站规则，
   别人连不进来。v2 首次下磁力会提示一次管理员确认放行，设置页可看状态/重试；
   拒绝放行会明确提示速度受影响，不静默。
2. **BT 内核换 rqbit**：aria2 没有 uTP、DHT6 还被关了。rqbit 支持 uTP、IPv6 双栈、
   PEX、300 peers（极速档）、大批公共 tracker 自动附加。
3. aria2 极速档 `bt-request-peer-speed-limit=0` 误设已修正，DHT6 已打开。

旧版（v1）没下完的 BT 任务升级后自动迁移到 rqbit 继续下载，半成品文件保留并重新校验分片；
迁移失败的任务继续在旧引擎下载，不会消失。

## 加速（真加速，但没有云端加速）

**没有迅雷的服务器加速/离线下载**，速度取决于源站和做种者；没人做种的磁力依然没速度。
极速模式默认开（设置里可切均衡）：

- HTTP：16 连接分段（aria2 官方上限）、同一文件多 URI 并行多源、备用链接、
  GitHub 镜像与原链接并行下载、http pipelining、disk-cache、慢连接淘汰与重试调优。
- BT/磁力：25 个内置公共 tracker 自动附加（可一键从 ngosang/trackerslist 更新）、
  DHT、PEX、本地发现、uTP、极速档 300 peers、web seed、顺序下载（BT 内核默认顺序）、
  UPnP/NAT-PMP 端口映射、防火墙入站放行。
- 每个任务右键有「⚡ 加速」和「发送到迅雷」。

## 支持的链接

磁力、.torrent 文件、http/https/ftp、metalink（.meta4/.metalink）、
thunder:// / qqdl:// / flashget://（自动解码成 http）。

**暂不支持**：ed2k、m3u8 分片合并——粘贴这类链接界面会明确提示，不会静默失败。

## 功能

新建任务（粘贴/拖放/剪贴板提示）、全部/下载中/已完成分类、暂停/继续/删除
（可选同时删文件）、打开文件/所在目录、复制链接、种子文件列表勾选下载、
断点续传与重启恢复（双引擎各自持久化）、保存目录/同时下载数/连接数/限速/
做种比例与时间/手动代理（默认直连，绝不改系统代理）/
磁力与 .torrent 文件关联、GitHub 镜像加速开关、防火墙放行状态、发送到迅雷。
日志（东八区）写在 `%APPDATA%\tyt-downloader\logs\download.log`，界面可一键复制，
BT 任务会定期记录 peers/做种/速度采样方便回传定位。
卸载只删程序文件，不删下载文件和任务数据。

## 构建

GitHub Actions（Windows）：拉取官方 aria2 + rqbit 并校验 SHA-256 → 发布自包含 exe →
Inno Setup 打安装包 → 安装后真启动自测（本地限速 HTTP 加速对比、rqbit 本地做种
磁力下载/文件选择/暂停继续、旧任务迁移续下、公开 Debian 种子探活 peers、
重启恢复、无残留进程、界面截图）→ 全过才发 Release。
