# 文件快传（FileTransferDotNet）

基于 [MatrixSeven/file-transfer-go](https://github.com/MatrixSeven/file-transfer-go) 的 **.NET 10** 复刻版：输入房间码，在同一局域网或公网服务器上快速传文件、传文字、共享桌面画面与语音通话。

> ⚠️ 传输方式：**文件、桌面画面与语音走 WebRTC 点对点**，由 DTLS 提供端到端加密（文件走 DataChannel，媒体走 DTLS-SRTP）；
> **文字消息仍经服务器中转**。文件传输要求收发双方同时在线，严格 NAT 下可能需要自建 TURN 中继。
> 详见「[传输方式与安全边界](#传输方式与安全边界)」。

## 功能特性

- **文件传输（P2P）**：发送方选择文件后生成取件码，接收方输入取件码在线直连；文件经 WebRTC DataChannel 点对点传输，不落服务器磁盘，DTLS 端到端加密。接收方不在线时无法暂存，需双方同时在线。
- **文件夹发送**：选择整个文件夹后保留目录结构，接收端按目录展示并逐个保存。
- **文字传输**：房间内实时发送文本消息（SignalR）。
- **桌面共享**：通过 SignalR 交换 WebRTC 信令，浏览器之间 P2P 直连共享桌面画面；媒体走 DTLS-SRTP 端到端加密，无法直连时可配置 TURN 中继。
- **语音通话**：桌面共享页内置麦克风开关，语音与画面复用同一条 WebRTC 连接，同样端到端加密。
- **房间码机制**：6 位房间码，默认可配置有效期（默认 24 小时），空房间定时清理，房间总数有上限。
- **IPv4 / IPv6 / 域名**：默认双栈监听，IP、IPv6 地址或解析到本机的域名均可直接访问。
- **Cookie 登录鉴权**：页面、REST API、SignalR 共用一套登录态；未登录访问 API 返回 401。
- **基础防护**：登录与建房接口限流、路径校验防目录穿越、基础安全响应头。
- **带宽限速**：旧版 HTTP 上传/下载接口可分别限速（KB/s，0 表示不限），按单连接计算。
- **一键 HTTPS**：提供 Caddy 反向代理配置，自动签发/续期证书，WebSocket 与上传无需额外配置。

## 界面预览

| 首页（文件发送） | 接收文件 |
| --- | --- |
| <img src="docs/screenshots/home.png" width="640" alt="首页"> | <img src="docs/screenshots/receive.png" width="640" alt="接收文件"> |

| 文字传输 | 桌面共享 |
| --- | --- |
| <img src="docs/screenshots/send-text.png" width="640" alt="文字传输"> | <img src="docs/screenshots/desktop-share.png" width="640" alt="桌面共享"> |

| 文本接收 | API 文档页 |
| --- | --- |
| <img src="docs/screenshots/receive-text.png" width="640" alt="文本接收"> | <img src="docs/screenshots/api.png" width="640" alt="API 文档页"> |

| 登录页 | 移动端（390×844） |
| --- | --- |
| <img src="docs/screenshots/login.png" width="640" alt="登录页"> | <img src="docs/screenshots/home-mobile.png" width="220" alt="移动端首页"> |

## 技术栈

- .NET 10 / ASP.NET Core MVC
- SignalR（文字房间、WebRTC 信令）
- WebRTC（文件 DataChannel 直传、桌面共享与语音，DTLS 端到端加密）
- 无数据库，房间索引、文本消息、分片上传会话与目录标签以 JSON 落盘在 `state/`（进程重启后可恢复，按过期时间自动清理）；文件不再落盘（旧版 HTTP 接口兼容时除外）
- Swagger（仅开发环境，`/api-docs`）
- Docker / Docker Compose + Caddy

## 快速开始

前置条件：安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```bash
git clone https://github.com/xinxindiandeng/FileTransferDotNet.git
cd FileTransferDotNet/FileTransferDotNet
dotnet run
```

访问 <http://localhost:8080/Login>，默认账号 `admin`，密码 `change-me`。

**首次部署务必修改 `appsettings.json` 中的 `Auth:Username` / `Auth:Password`。** 若密码仍为默认值，启动日志会打印告警。

### 访问方式（IPv4 / IPv6 / 域名）

服务同时支持 IPv4、IPv6 与域名访问。修改 `BindAddress` 后重启生效，实际监听地址会打印在启动日志中。

#### 监听地址

| `BindAddress` | 监听范围 | 适用场景 |
| --- | --- | --- |
| `*`（默认） | 双栈，所有网卡上的 IPv4 + IPv6 | 直接对内/对外提供服务 |
| `0.0.0.0` | 同 `*`，双栈 | 习惯写 IPv4 通配地址的部署脚本 |
| `::` | 同 `*`，双栈 | 习惯写 IPv6 通配地址的部署脚本 |
| `127.0.0.1` | 仅本机 IPv4 回环 | 同机反向代理，只允许代理访问 |
| `::1` | 仅本机 IPv6 回环 | 仅 IPv6 本机代理 |
| `192.168.1.10` | 仅指定 IPv4 网卡 | 多网卡机器上只暴露内网 |
| `2001:db8::10` | 仅指定 IPv6 网卡 | 只走 IPv6 的专线/内网 |

- `*`、`0.0.0.0`、`::` 三者等价，统一按双栈处理：同一端口同时接受 IPv4 与 IPv6 连接，无法只监听"全部网卡的单一协议"。
- 指定具体网卡时只监听该地址。IPv6 地址直接写 `2001:db8::10` 即可，程序会自动补上 URL 所需的方括号。
- 修改位置：`appsettings.json` 的 `BindAddress`，或环境变量 `BindAddress`（环境变量优先）。

#### 访问地址

| 协议 / 场景 | 地址示例 | 说明 |
| --- | --- | --- |
| IPv4 | `http://192.168.1.10:8080` | 内网/公网 IPv4 直连 |
| IPv6 | `http://[2001:db8::10]:8080` | IPv6 字面量在 URL 中必须加方括号 |
| 域名（A） | `http://files.example.com:8080` | 域名的 A 记录指向服务器 IPv4 |
| 域名（AAAA） | `http://files.example.com:8080` | 域名的 AAAA 记录指向服务器 IPv6 |
| 本机 | `http://localhost:8080`、`http://[::1]:8080` | 本机调试 |

- 命令行访问 IPv6 也要带方括号，例如 `curl -g 'http://[::1]:8080/'`；PowerShell 中建议整体加引号，避免 `[]` 被当作通配符解析。
- 域名可同时配置 A 与 AAAA 记录，浏览器会优先尝试可用的协议；只配其中一种也能正常访问。
- 域名 + HTTPS 由反向代理终结证书，应用本身继续监听 HTTP，见下一节。

#### 域名 + HTTPS（推荐）

公网通过域名访问时建议使用 HTTPS，桌面共享、麦克风等浏览器能力在非 `localhost` 的 HTTP 页面下会被限制：

1. 域名的 A / AAAA 记录解析到服务器，防火墙放行 80/443（`AAAA` 记录还需放行 IPv6 的 80/443）。
2. `appsettings.json` 设置 `BindAddress: 127.0.0.1`、`Port: 8080`、`ReverseProxy:Enabled: true`，只让本机代理访问应用。
3. 用 `docker compose`（内置 Caddy，见下方 Docker 部署）或自建 Nginx/Caddy 反代 `http://127.0.0.1:8080`。
   - 反向代理必须转发 WebSocket 升级头，否则 SignalR（文件传输与桌面共享的信令）会失败。
   - Nginx 关键配置：

```nginx
location / {
    proxy_pass http://127.0.0.1:8080;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

- Caddy 默认已处理 WebSocket 与 `X-Forwarded-*`，配置见 `FileTransferDotNet/Caddyfile`。

#### 防火墙与 P2P 补充

- 直连访问需在防火墙/安全组放行应用端口（默认 TCP 8080），IPv4 与 IPv6 规则通常要分别配置。
- 文件与媒体走 WebRTC 点对点，不受 HTTP 端口限制，但双方需要能互相到达；对称 NAT 或严格防火墙下需在 `IceServers` 配置 TURN。
- 只开放 HTTP 公网端口会泄露登录 Cookie 与传输内容，生产环境请使用域名 + HTTPS。

### 配置覆盖

配置文件、环境变量均可覆盖，环境变量优先。例如：

```bash
# Linux / macOS
Port=9000 Auth__Password='your-strong-password' dotnet run

# Windows PowerShell
$env:Port = 9000
$env:Auth__Password = 'your-strong-password'
dotnet run
```

### 自检

```bash
dotnet run -- --self-test
```

会执行路径校验与限速流的自检，输出 `SafePath self-test passed.` 与 `ThrottledStream self-test passed.`。

## Docker 部署

```bash
cd FileTransferDotNet

# 仅应用（HTTP 8080）
docker build -t file-transfer-dotnet .
docker run -d -p 8080:8080 -e Auth__Password='your-strong-password' file-transfer-dotnet

# 应用 + Caddy（推荐，自动 HTTPS）
docker compose up -d --build
```

`docker compose` 默认以 `https://localhost` 提供服务，使用 Caddy 内部 CA 自签证书，浏览器首次访问会出现证书告警。
部署到公网域名时：

```bash
SITE_ADDRESS=files.example.com docker compose up -d --build
```

- 容器内应用默认双栈监听；`-p 8080:8080` 会把端口发布到宿主机所有地址。宿主机需要 IPv6 访问时，请确认 Docker 已启用 IPv6（`daemon.json` 的 `ipv6` / `fixed-cidr-v6`），否则 IPv6 连接到不了容器。
- 只想发布 IPv4 可用 `-p 0.0.0.0:8080:8080`，只想发布 IPv6 可用 `-p '[::]:8080:8080'`。

Caddy 会自动申请 Let's Encrypt 证书（需域名已解析到该服务器并开放 80/443）。证书数据保存在 `caddy-data` 卷中。

> 自签场景如需消除浏览器告警，可在宿主机管理员终端执行 `caddy trust` 将 Caddy 根证书装入系统信任库；`Caddyfile` 中已设置 `skip_install_trust`，避免容器内自动写系统证书库失败。

## 配置说明

主要配置位于 [appsettings.json](FileTransferDotNet/appsettings.json)。

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `Port` | `8080` | 监听端口，也可用环境变量 `Port`（或 `PORT`）覆盖 |
| `BindAddress` | `*` | 监听地址。`*` / `0.0.0.0` / `::` 均为双栈（IPv4+IPv6）；同机反向代理时建议改为 `127.0.0.1`。可选值详见[访问方式](#访问方式ipv4--ipv6--域名) |
| `Https:Enabled` | `false` | 是否直接以 HTTPS 监听整个服务；为 `true` 时 `Port` 失效，改用 `Https:Port` |
| `Https:Port` | `8443` | HTTPS 监听端口（公网常用 443） |
| `Https:CertPath` / `Https:CertPassword` | 空 | PFX 证书路径（相对路径按程序目录解析）与密码；留空时使用 ASP.NET Core 开发证书（需先 `dotnet dev-certs https`） |
| `ReverseProxy:Enabled` | `false` | 部署在 HTTPS 反向代理后设为 `true`，信任本机/内网的 `X-Forwarded-*` |
| `Auth:Enabled` | `true` | 是否要求登录；设为 `false` 时所有页面与接口匿名可访问（不建议） |
| `Auth:Username` / `Auth:Password` | `admin` / `change-me` | 登录账号，必须修改 |
| `FileUpload:MaxFileSizeMB` | `500` | 旧版 HTTP 上传接口的单文件上限；页面已改为 P2P，不再使用 |
| `FileUpload:MaxRequestTimeoutMinutes` | `30` | 旧版上传请求超时 |
| `FileUpload:BufferSizeKB` | `1024` | 旧版上传缓冲区大小 |
| `FileUpload:UploadsDirectory` | 空 | 旧版上传文件目录，留空使用默认 `uploads/` |
| `RoomSettings:RoomExpirationHours` | `24` | 房间有效期 |
| `RoomSettings:EmptyRoomCleanupMinutes` | `5` | 空房间清理间隔 |
| `RoomSettings:MaxRooms` | `500` | 房间数量上限，超出后建房返回 429 |
| `TransferSettings:DownloadLimitKBps` | `0` | 旧版 HTTP 下载接口限速（KB/s，0 不限） |
| `TransferSettings:UploadLimitKBps` | `0` | 旧版 HTTP 上传接口限速（KB/s，0 不限） |
| `TextRoomSettings:RoomExpirationHours` | `24` | 文字房间有效期 |
| `TextRoomSettings:MessageRetentionHours` | `24` | 文字消息保留时间 |
| `IceServers:Servers` | Google STUN | 文件传输、桌面共享/语音共用的 ICE 服务器；严格 NAT 需自建 TURN 才能连通 |

### 直接启用 HTTPS

不经过 Caddy/Nginx 时，打开配置即可让应用自己用 HTTPS 监听：

```jsonc
// appsettings.json
"Https": {
  "Enabled": true,
  "Port": 8443,
  "CertPath": "certs/site.pfx",   // 留空则使用开发证书
  "CertPassword": "pfx-password"
}
```

或用环境变量临时覆盖：

```powershell
$env:Https__Enabled = 'true'
$env:Https__Port = '8443'
dotnet run
```

启用后启动日志会打印 `https://...` 地址，[API 文档](FileTransferDotNet/Views/Home/Api.cshtml)中的示例也会自动显示 https。自签证书需在客户端信任，否则浏览器会拦截；公网部署仍推荐使用 Caddy 自动签发证书。

## 页面

除登录页外，所有页面都需要先登录。

| 路径 | 说明 |
| --- | --- |
| `/Login` | 登录页（匿名） |
| `/` | 首页 |
| `/Send`、`/Receive` | 发送 / 接收文件 |
| `/SendText`、`/ReceiveText` | 发送 / 接收文字 |
| `/DesktopShare` | 桌面共享 |
| `/Api` | 内置 API 文档页 |
| `/api-docs` | Swagger（仅开发环境） |

## API 概览

所有 `/api` 接口默认要求登录（Cookie `filetransfer.auth`）；未登录返回 `401`，而不是重定向到登录页。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `POST` | `/api/create-room` | 创建文件房间（限流 10 次/分钟/IP） |
| `GET` | `/api/room-info?code=` | 查询房间状态 |
| `GET` | `/api/webrtc-room-status?code=` | 房间状态（兼容旧前端） |
| `POST` | `/api/text/create-room` | 创建文字房间 |
| `GET` | `/api/text/room/check?code=` | 检查文字房间 |
| `GET` | `/api/config/file-upload` | 上传限制配置（旧接口） |
| `GET` | `/api/config/room` | 房间配置 |
| `GET` | `/api/config/ice-servers` | ICE 服务器配置 |

> 以下 `/api/files/*` 为旧版 HTTP 中转接口，页面已改为 P2P 直传，仅保留用于兼容旧脚本/客户端；
> 新流程不再上传文件到服务器，也不会写入 `uploads/`。

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| `POST` | `/api/files/upload` | 单请求上传（multipart，旧接口） |
| `POST` | `/api/files/start-chunk-upload` | 开始分片上传（旧接口） |
| `POST` | `/api/files/upload-chunk` | 上传单个分片（旧接口） |
| `GET` | `/api/files/upload-status?roomCode=&fileId=` | 查询分片上传进度（旧接口） |
| `DELETE` | `/api/files/cleanup-upload/{fileId}?roomCode=` | 放弃分片上传并清理临时文件（旧接口） |
| `GET` | `/api/files/list?roomCode=` | 房间内文件列表（旧接口） |
| `GET` | `/api/files/download/{fileId}` | 下载文件，支持 Range（旧接口） |
| `GET` | `/api/files/download-all?roomCode=` | 打包下载房间内全部文件（旧接口） |
| `DELETE` | `/api/files/delete/{fileId}?roomCode=` | 删除文件（旧接口） |

SignalR：

| 路径 | 用途 |
| --- | --- |
| `/textHub` | 文字房间：加入房间、发送消息、查询状态 |
| `/signalr/file-transfer` | 文件传输：加入房间、交换 WebRTC 信令 |
| `/signalr/desktop-share` | 桌面共享/语音：加入房间、交换 WebRTC 信令 |

## 传输方式与安全边界

| 数据 | 传输路径 | 是否 P2P | 加密情况 |
| --- | --- | --- | --- |
| 文件内容 | WebRTC DataChannel，能直连则 P2P 直连，否则经 TURN 中继 | 是 | DTLS 端到端加密，服务器与 TURN 无法读取文件内容 |
| 文字消息 | SignalR 经服务器中转 | 否 | 仅传输层：HTTPS 时链路加密，服务器可读明文 |
| 桌面画面、语音 | WebRTC，能直连则 P2P 直连，否则经 TURN 中继 | 通常是 | DTLS-SRTP 端到端加密，服务器与 TURN 无法读取媒体内容 |
| 房间码、WebRTC 信令 | SignalR 经服务器转发 | 否 | 无额外应用层加密，建议全程 HTTPS |

- **文件与媒体的端到端加密由 WebRTC 提供**（DataChannel 用 DTLS，媒体用 DTLS-SRTP），文件不经过服务器磁盘；但信令经过服务器，服务器仍能看到房间码、SDP 与 ICE 候选中携带的 IP 信息。
- **文字消息不是端到端加密**：文字经 SignalR 中转并落盘到服务器 `state/text`（重启后仍可补发，按保留期清理），服务器管理员可读取。
- **文件传输要求双方同时在线**：没有服务器暂存，接收方离线或中途离开时传输会中止，需要重新连接。
- **P2P 直连不保证成功**：双方处于对称 NAT 等严格网络时需在 `IceServers` 配置 TURN；中继模式下内容仍端到端加密，但流量会经过 TURN 服务器。
- **房间码即访问凭证**：知道房间码的登录用户即可尝试接入房间，请勿在不可信渠道传播房间码；同一角色只允许一个连接，避免被第三方顶替。
- **必须修改默认账号密码**，并建议通过 HTTPS 访问；直接以 HTTP 暴露公网会泄露登录 Cookie 与文件内容。
- 关闭鉴权（`Auth:Enabled=false`）仅适用于完全可信的内网环境。
- 登录接口限流 5 次/分钟/IP，建房 10 次/分钟/IP；如需更强防护，请在反向代理层再加一层限流/WAF。

## 项目结构

```text
FileTransferDotNet/            # 仓库根目录
├── README.md
├── LICENSE
├── .gitignore
├── docs/dev-notes/            # 历史开发总结（可能已过时，仅供追溯）
├── docs/screenshots/          # README「界面预览」用的页面截图
└── FileTransferDotNet/        # ASP.NET Core 项目
    ├── BackgroundServices/    # 旧版分片上传清理后台任务
    ├── Configuration/         # 上传等配置模型
    ├── Controllers/           # 页面与 REST API
    ├── Hubs/                  # SignalR Hub（文字 / 文件与桌面共享信令）
    ├── Infrastructure/        # 限速中间件、路径校验、限速流
    ├── Models/                # 请求/响应模型
    ├── Services/              # 房间、旧版文件/分片上传、文字消息服务
    ├── Views/                 # Razor 页面
    ├── wwwroot/               # 静态资源（CSS / JS / Bootstrap）
    ├── Program.cs             # 应用入口与管道
    ├── appsettings.json       # 默认配置
    ├── Caddyfile              # Caddy 反向代理配置
    ├── Dockerfile
    └── docker-compose.yml
```

## 许可证

[MIT](LICENSE)

## 致谢

- 原始项目：[MatrixSeven/file-transfer-go](https://github.com/MatrixSeven/file-transfer-go)
