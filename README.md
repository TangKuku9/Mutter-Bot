<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="brand/logo-lockup-dark.svg" />
    <img src="brand/logo-lockup.svg" alt="Mutter" width="320" />
  </picture>
</p>

<p align="center"><em>会看气氛的 QQ 群聊智能助手</em></p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/Vue-3.5-4FC08D?logo=vuedotjs" alt="Vue 3" />
  <img src="https://img.shields.io/badge/Vite-6.0-646CFF?logo=vite" alt="Vite" />
  <img src="https://img.shields.io/badge/SQLite-EF%20Core-003B57?logo=sqlite" alt="SQLite" />
  <img src="https://img.shields.io/badge/QQ%20Bot-Official%20Gateway-12B7F5?logo=tencentqq" alt="QQ Bot" />
  <img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License" />
  <a href="CONTRIBUTING.md"><img src="https://img.shields.io/badge/PRs-Welcome-brightgreen.svg" alt="PRs Welcome" /></a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/readme/dashboard-dark.webp" />
    <img src="docs/images/readme/dashboard-light.webp" alt="Mutter 管理面板运行概览：累计消息、模型请求、任务队列与服务健康" width="100%" />
  </picture>
</p>
<p align="center"><sub>运行概览 · 消息、模型调用、队列与服务健康一屏掌握</sub></p>

Mutter 是一个基于 **.NET 10 LTS** 与 **QQ 官方机器人 API**（WebSocket Gateway 接入）构建的群聊智能助手与会话服务。自带富交互终端控制台（TUI）、Web 管理控制面板、多模态图文识别，以及创新的**群聊择机主动发言（Proactive）机制**。

> ⚠️ **声明**：本项目仅供学习交流与个人研究使用，运行与二次开发请严格遵守 [QQ 机器人平台规则](https://bot.q.qq.com/) 与相关法律法规。

---

## 目录

- [界面一览](#界面一览)
- [分支说明](#分支说明)
- [核心特性](#核心特性)
- [技术栈与架构](#技术栈与架构)
- [目录结构](#目录结构)
- [下载即用版本 (Releases)](#下载即用版本-releases)
  - [面板内一键更新](#面板内一键更新)
- [快速起步 (Quick Start)](#快速起步-quick-start)
  - [1. 准备环境与凭据](#1-准备环境与凭据)
  - [2. 配置说明](#2-配置说明)
  - [3. 构建与本地运行](#3-构建与本地运行)
- [管理面板开发 (Web Panel)](#管理面板开发-web-panel)
- [生产部署 (Linux & systemd)](#生产部署-linux--systemd)
- [自检工具与质量保证](#自检工具与质量保证)
- [贡献与安全](#贡献与安全)
- [品牌资产](#品牌资产)

---

## 界面一览

> 截图取自 Mutter 的真实管理面板，使用合成演示数据；不含生产群名、用户或密钥。

<!-- 生成脚本：web/scripts/panel-screenshots.mjs（npm run shots:readme）。 -->

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/images/readme/chat.webp" alt="聊天记录：消息、@、Bot 应答与择机接话按时间合并" width="100%" loading="lazy" />
      <p><b>聊天记录</b><br /><sub>消息、@、Bot 应答与择机接话按时间合并；决策理由就地展开。</sub></p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/images/readme/ai-probe-tile.webp" alt="联网搜索探测报告：逐项验证请求形状、带图能力与检索证据" width="100%" loading="lazy" />
      <p><b>联网搜索检测</b><br /><sub>逐一实测请求形状，只认网页结果或结构化引用；带图还要答对随机颜色。</sub></p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="docs/images/readme/ai-settings.webp" alt="AI 设置：服务商连接、模型目录、人设与上下文预算" width="100%" loading="lazy" />
      <p><b>AI 设置</b><br /><sub>服务商连接、模型目录、人设、上下文预算与联网检索集中管理。</sub></p>
    </td>
    <td width="50%" valign="top">
      <img src="docs/images/readme/memory.webp" alt="群记忆：自动学习条件、记忆条目与来源" width="100%" loading="lazy" />
      <p><b>群记忆</b><br /><sub>按新增、间隔或定时学习群内稳定偏好；条目与来源可查。</sub></p>
    </td>
  </tr>
</table>

### 择机发言与决策留痕

先观察再决定。静默时段、冷却、单群与全局配额共同把关；每一次接话与不接话都有记录。

<p align="center">
  <img src="docs/images/readme/proactive-overview.webp" alt="择机发言概览：今日接话、今日决策、参与群聊与静默时段" width="100%" loading="lazy" />
</p>
<p align="center"><sub>今日接话 14 次、AI 实际评估 41 次；待评估窗口、静默时段与群记忆注入次数一目了然。</sub></p>

<p align="center">
  <img src="docs/images/readme/proactive-logs.webp" alt="决策留痕：结论、依据、附图、群记忆、联网状态、模型与 Token" width="100%" loading="lazy" />
</p>
<p align="center"><sub>决策留痕保留结论与依据；附图、群记忆、联网状态、模型和 Token 都随记录可查。</sub></p>

---

## 分支说明

| 分支 | 定位 | 维护状态 | 接收 PR |
| --- | --- | --- | --- |
| `main` | 稳定主线，生产版本发布基线 | 维护中，仅维护者合并 | 仅极轻量文档修复 |
| `preview-features` | **新功能特性** 目标分支 | 维护中 | **✓ 接收** 新功能 PR |
| `preview-fixes` | **缺陷修复** 目标分支 | 维护中 | **✓ 接收** Bug 修复 PR |
| `xianxia` | 历史文字 RPG（修仙游戏）只读归档 | **永久冻结** | ✗ 不接受任何 PR |

开发分支从对应的目标分支切出（新功能从 `preview-features`，缺陷修复从 `preview-fixes`），不从 `main` 切。

> 贡献代码前请务必仔细阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。任何安全漏洞请通过 [SECURITY.md](SECURITY.md) 私密提交，请勿公开开启 Issue。

---

## 核心特性

### 1. 智能会话与上下文管理
- **QQ 机器人功能** 支持自动识别 @、逐群权限诊断、群公告问答、私聊流式回复、图文卡片与反馈统计。群管理和私聊管理页面均可打开「QQ 回复设置」。发布群指令面板和私聊菜单的步骤见 [QQ 功能与启用说明](docs/qq-features.md)。
- **多模型兼容**：支持 OpenAI 标准兼容接口，流式/单次生成响应。
- **群级与专属人设**：支持群聊独立提示词、个性化人设切换（`/char`）。
- **多模态图文识别**：群消息图片自动下载转存并送入视觉模型，内置 GIF 动图嗅探剥离与张数上限保护。
- **容错与修复机制**：内置 CJK 异常断行修复器与 JSON 结构化输出容错提取器。
- **独立搜索服务（预检索注入）**：可选接入 SearXNG / Tavily / 博查 / Brave / DeepSeek 搜索，也可用「自定义（JSON API）」按固定契约接入其他搜索端点；先检索再把资料注入对话，不依赖模型服务商内建搜索；任意 OpenAI 兼容端点（含中转站）都能联网，失败自动降级且不影响回复。配置见面板「AI 设置 → 独立搜索服务」，运行时边界见 [AI 与消息运行时](docs/ai-runtime.md)。
- **会话运行时**：同会话顺序执行、跨会话并行，使用有界队列与统一投递账本；模型调用通过 `IChatClient` 适配，设计与兼容边界见 [AI 与消息运行时](docs/ai-runtime.md)。
- **运行监控与面板体验**：实际模型请求记账、数据库汇总与短期缓存、任务处理过程、共用群记忆及配置编辑保护，详见 [性能与管理面板改进](docs/panel-improvements.md)。
- **[定时任务](docs/scheduled-tasks.md)**　按北京时间向指定群发送固定消息、AI 生成内容或联网检索结果，支持单次、每天、周一至周五和自选星期，可预览和查看运行记录。
- **自动群记忆**：可组合的新增记录、间隔及定时触发，独立选择总结模型，本地按需召回；旧部署默认关闭，首次开启只学习新消息，详见 [自动群记忆](docs/automatic-group-memory.md)。

### 2. 择机主动发言 (Proactive Speak)
- **群语境动态观察**：滑动窗口监听群聊消息，交由 AI 分析研判当前讨论焦点与接话价值。
- **严密多重门禁**：内置静默时段、发言 CD 冷却、单群/全局日配额与 QQ 官方主动消息频控，决策日志全面留痕可溯。
- **判定尺度可调**：提供克制、正常、主动三档研判准则，针对不同活跃度的群自适应介入。
- **按需联网核实**：判定阶段先看图并给出检索词，只有涉及时效事实时才进入第二阶段联网核实并润色；闲聊不额外调用，改写失败自动退回草稿。
- **决策模型先判（可选）**：可接入 JEV / System One 协议决策模型（胜算云 Decisions、阿里云百炼 SystemOne 等），先以极低成本量化判断“此刻是否适合插话”，达到阈值后再交给 LLM 写话；支持在面板开关决策模型图片输入（默认关闭，开启后按协议附带窗口图片）、失败退回 LLM、熔断、影子对照、群级通路/阈值覆盖与三段 Token 分账，详见 [AI 与消息运行时](docs/ai-runtime.md)。

### 3. 双运行模式宿主 (ConsoleHost)
- **TUI 终端交互模式**：基于 `Terminal.Gui`，在终端内提供可视化运行面板、连接状态看盘与实时日志滚动。
- **无头服务模式 (`--headless`)**：用于 Linux systemd 等后台服务守护，轻量高效。

### 4. 现代化 Web 管理面板
- **Vue 3 + Element Plus** 构建的单页管理后台（SPA）。
- **服务商连接库**：内置模板与自定义连接、模型目录获取和手动维护、模型搜索与收藏，以及可复用连接的 AI 配置预设，详见 [服务商连接与模型目录](docs/ai-provider-connections.md)。
- 提供系统监控、AI 与群配置的可视化编辑、会话记录查询、Token 用量统计与主动发言决策审计。
- **安全鉴权机制**：管理口令 PBKDF2 加盐哈希认证、初始口令首次登录强制修改、暴力破解频率限制、远程 Session 会话吊销。

---

## 技术栈与架构

```
┌────────────────────────────────────────────────────────┐
│                      Mutter 进程                        │
│                                                        │
│  ┌───────────────────┐        ┌─────────────────────┐  │
│  │   Terminal GUI    │  <-->  │  Mutter.ConsoleHost │  │
│  │  (Dashboard/Logs) │        │  (Service Manager)  │  │
│  └───────────────────┘        └──────────┬──────────┘  │
│                                          │             │
│  ┌───────────────────┐        ┌──────────┴──────────┐  │
│  │   Vue 3 Panel     │  HTTP  │      Mutter.Web     │  │
│  │    (SPA 前端)      │ <====> │   (API & SignalR)   │  │
│  └───────────────────┘        └──────────┬──────────┘  │
│                                          │             │
│                               ┌──────────┴──────────┐  │
│                               │     Mutter.Core     │  │
│                               │ (Proactive/Context) │  │
│                               └──────────┬──────────┘  │
│                                          │             │
│                               ┌──────────┴──────────┐  │
│                               │Mutter.Infrastructure│  │
│                               │(EF Core/QQ Gateway) │  │
│                               └─────────────────────┘  │
└────────────────────────────────────────────────────────┘
```

- **语言框架**：C# 14 / .NET 10 LTS
- **持久化层**：SQLite + Entity Framework Core（启动时自动幂等升级表结构，不走 EF 迁移）
- **通信接口**：QQ 官方机器人 WebSocket 网关 + OpenAPI Client
- **管理前端**：Vue 3 + Vite 6 + Element Plus + SignalR Client

---

## 目录结构

```
Mutter-Bot/
├── src/
│   ├── Mutter.ConsoleHost/    # 宿主进程：集成 TUI 终端界面、服务编排与无头模式
│   ├── Mutter.Web/            # ASP.NET Core API 服务层、静态站点映射与 SignalR Hub
│   ├── Mutter.Core/           # 核心领域层：Prompt 模板、择机判定、指令系统与上下文构建
│   └── Mutter.Infrastructure/ # 基础设施：EF Core、QQ 机器人网关与通信实现
├── web/                       # Web 管理面板前端工程（Vue 3 + Vite）
├── tools/
│   └── ProactiveCheck/        # 自动化回归自检工具（门禁与状态机自测）
├── deploy/                    # Linux 安装脚本 (install.sh) 与 systemd 服务模板
└── Directory.Build.props      # 全局强制构建规则（TreatWarningsAsErrors=true）
```

---

## 下载即用版本 (Releases)

不想从源码构建，可直接从 [GitHub Releases](https://github.com/TangKuku9/Mutter-Bot/releases) 下载对应平台的压缩包：

| 平台 | 推荐包（无需 .NET） | 已装 .NET 运行时 |
| --- | --- | --- |
| Windows x64 | `mutter-bot-vYYMMDD-win-x64-self-contained.zip` | `mutter-bot-vYYMMDD-win-x64-framework-dependent.zip` |
| Linux x64 | `mutter-bot-vYYMMDD-linux-x64-self-contained.tar.gz` | `mutter-bot-vYYMMDD-linux-x64-framework-dependent.tar.gz` |

- **self-contained**：内置 .NET 10 LTS 运行时，解压即用；**framework-dependent**：体积更小，需预装 [ASP.NET Core Runtime 10.0.16 或更新补丁](https://dotnet.microsoft.com/download/dotnet/10.0)。
- **Windows**：解压后编辑同目录的 `appsettings.json`（填入 `Mutter:AppId`、`Mutter:ClientSecret` 与面板口令），运行 `mutter-bot.exe` 进入 TUI；后台运行用 `mutter-bot.exe --headless`。
- **Linux**：解压后进入目录执行 `sudo ./install.sh .`（压缩包已内置 `install.sh` 与 systemd 模板），首次安装后编辑 `/opt/mutter-bot/appsettings.json` 并执行 `sudo systemctl restart mutter-bot`。
- Linux 自包含包仍依赖系统 ICU，精简发行版请先安装 `libicu`。
- 校验下载：`sha256sum -c SHA256SUMS.txt`（Windows 可用 `Get-FileHash` 对照文件中的 SHA256）。

> 版本号唯一来源是仓库根目录 [`Directory.Build.props`](Directory.Build.props) 的 `<Version>`。发布版本采用日期命名（`YYMMDD`，例如 `261109`）；同日再次发布可追加 `.1`。程序集、前端构建与 `/api/status` 都从这里取值；发布标签必须与之一致（例如 `261109` 对应 `v261109`），CI 会校验版本一致性。

### 面板内一键更新

Mutter 默认优先直连 GitHub，连接失败时自动尝试镜像，**无需填写更新地址或密钥**。从正式 Releases 解压安装并满足下列条件后，在「关于」页点击 **检查更新 → 立即更新** 即可下载并校验最新正式版。下载完成后，确认安装才会替换文件并重启。选择稍后则保留 **立即安装** 入口，下次点击仍会先弹窗确认。

「GitHub 优先」会在直连失败时依次尝试第三方镜像 [gh-proxy.com](https://gh-proxy.com/) 和 [ghproxy.net](https://ghproxy.net/)。镜像可看到请求方的 IP 地址和所请求的公开发布文件名。Mutter 用内置公钥验证镜像清单，下载中断时也会切换线路并尝试续传。可在「关于」页查看正在使用的镜像，或点击「更新设置 → 测试更新源」重新检测。各地网络和镜像可用性可能不同。

| 环境 | 一键更新 | 说明 |
| --- | --- | --- |
| Windows x64（TUI 或 `--headless`） | 支持 | 更新助手等待主进程退出后替换文件并重新拉起 |
| Linux x64（systemd 服务） | 支持 | 服务停止后替换文件，由 systemd 拉起新版本 |
| Linux 非 systemd、开发运行、非 x64 | 不支持 | 显示「手动更新」，跳转 GitHub Releases |

- 仅 **publish 产物**（压缩包解压后的安装目录）支持一键更新；从源码直接运行不会执行替换。包内的 `install.json` 是安装标记，请勿删除。
- **分层更新**：自包含包会把 .NET 运行时与程序文件分开。运行时版本一致时只下载约 **5–6MB** 的 `*-app.zip` 应用层包；运行时版本变化时才使用完整包。框架依赖包本身只有 5MB 左右，直接走完整包。
- 「关于 → 更新设置」可选 **自动**（优先应用层）、**仅完整包** 或 **仅检查**。手动选择「指定镜像」或「自定义」时，需要提供 HTTPS 清单地址和发布方的验签公钥，且只访问指定源。选择「GitHub 优先」并保存即可恢复自动切换。
- 更新清单是 Release 里的 `update.json`，签名文件是 `update.json.sig`。旧版本客户端仍按 `SHA256SUMS.txt` 下载完整包，不受影响。
- **首次日期版本升级**：2.4.0 及更早版本的更新器无法解析纯日期版本号（如 `261109`）。升级到首个日期版本时请手动下载安装一次；安装后即可继续在面板内一键更新后续版本。
- 更新偏好保存在安装目录的 `update-settings.json`，它和 `appsettings*.json`、数据库、日志一样不会被更新覆盖或删除。
- 下载完成后不会自动安装；只有确认安装时才写入待更新标记并触发重启。下载期间面板会显示实时进度条与已下载大小。
- **下载在后台进行**：切换面板页面、刷新或关闭浏览器都不会中断；回到「关于」页会恢复显示当前进度与暂存状态。
- **支持断点续传**：网络中断会从已下载位置自动重试；服务重启或进程异常退出后，进度保存在安装目录的 `.update/` 中，页面会显示「继续下载」。`.update/` 是更新工作目录，下载或暂存期间请勿手动删除。
- 下载不设总时长上限。首轮有备用线路时等待响应头 10 秒，后续最多 90 秒，读取时连续 60 秒无数据即重试。连续 5 次没有进展才会暂停，之后可手动继续。
- 下载完成后，Mutter 用清单中的 SHA-256 校验更新包。旧版 GitHub API 路径使用 `SHA256SUMS.txt`。校验失败会删除损坏文件并终止本次更新。
- `appsettings*.json`、`mutter-bot.db*`、`logs/`、`update-settings.json` 不会被覆盖或删除。
- 旧版本程序文件备份在安装目录的 `.backup/v<版本>-<时间戳>/`，仅保留最近一份。
- 更新完成后服务自动重启，面板会话失效，需要重新登录。
- 手动回滚：停止程序，将 `.backup/v<版本>-<时间戳>/` 内的文件复制回安装目录覆盖同名文件（**不要删除** `appsettings*.json` 与数据库），再重新启动。

> **发布者签名（镜像源必需）**。CI 从仓库 Secret `UPDATE_SIGNING_KEY` 读取 ECDSA P-256 私钥，对 `update.json` 的原始字节签名。官方公钥随客户端分发。未签名的旧发布仅支持 GitHub 直连，自动镜像和手动指定的源都要求有效签名。
>
> ```bash
> openssl ecparam -name prime256v1 -genkey -noout -out update-private.pem
> openssl ec -in update-private.pem -pubout -out update-public.pem
> # 把 update-private.pem 的内容写入 GitHub Secret：UPDATE_SIGNING_KEY
> ```

---

公网部署请先阅读 [安全审计与部署基线](docs/public-panel-security.md)：需要 HTTPS，首次改密只能在本机或 SSH 转发中完成；所有访问者均可从公网连接 HTTPS 入口。

## 快速起步 (Quick Start)

### 1. 准备环境与凭据

- 安装 **[.NET 10 LTS SDK](https://dotnet.microsoft.com/download/dotnet/10.0)** (`dotnet --version` 验证)。
- 安装受支持的 **[Node.js](https://nodejs.org/)** LTS（CI 使用 22.x）。
- 前往 [QQ 开放平台](https://bot.q.qq.com/) 创建机器人，取得 `AppId` 和 `ClientSecret`，并开通群全量消息、@ 机器人等相应权限。

### 2. 配置说明

配置分为两部分：QQ 机器人凭据与面板口令在 `appsettings.json` 中，AI 服务商配置在面板「AI 设置」里写入 SQLite。

仓库只保留占位符模板 [`src/Mutter.Web/appsettings.example.json`](src/Mutter.Web/appsettings.example.json)，**不再跟踪**本地 `appsettings.json`（已被 `.gitignore` 忽略）。首次开发先复制模板：

```bash
cp src/Mutter.Web/appsettings.example.json src/Mutter.Web/appsettings.json
```

然后可以直接编辑本地 `appsettings.json`；也可以继续用环境变量覆盖，避免把凭据落盘：

```bash
# Linux / macOS
export Mutter__AppId="YOUR_APP_ID"
export Mutter__ClientSecret="YOUR_CLIENT_SECRET"

# Windows PowerShell
$env:Mutter__AppId="YOUR_APP_ID"
$env:Mutter__ClientSecret="YOUR_CLIENT_SECRET"
```

也可以把真实值写进本地 `appsettings.Development.json`（已被 `.gitignore` 忽略），但 ConsoleHost 默认以 Production 环境启动，需要同时设置 `ASPNETCORE_ENVIRONMENT=Development` 才会加载它。

非敏感字段仍可在 `appsettings.json` 中配置，核心结构如下：

```jsonc
{
  "Mutter": {
    "AppId": "YOUR_APP_ID",
    "ClientSecret": "YOUR_CLIENT_SECRET",
    "ApiBaseUrl": "https://api.bot.qq.com"
  },
  "PanelAuth": {
    "Username": "admin",
    // 首次配置可填明文口令；首次成功登录后会自动升级为 PBKDF2 哈希
    "Password": "CHANGE_ME_STRONG_PASSWORD",
    "SessionTimeoutMinutes": 120
  }
}
```

- `Mutter:ApiBaseUrl` 默认 `https://api.bot.qq.com`，一般无需修改。
- `ApiAuth:Token` 可选，仅用于非浏览器客户端以 Bearer Token 调用面板 API。
- 修改 `appsettings.json` 后必须重启进程；运行中的进程不会热加载凭据。
- 面板只读展示打码后的 `AppId` 与连接状态，不提供凭据编辑入口。

> ⚠️ 严禁把真实凭据提交到仓库。`appsettings.json` 与 `appsettings.*.json` 都已被 `.gitignore` 忽略；仓库中的 `appsettings.example.json` 只允许保留占位符。发布前请确认本地凭据文件没有被带进发布目录，或按发布工作流从模板生成占位配置。

### 3. 构建与本地运行

#### 步骤 A：构建面板前端
> 构建产物输出至 `src/Mutter.Web/wwwroot`（产物不入库），首次运行前必须构建一次：

```bash
cd web
npm ci
npm run build
cd ..
```

#### 步骤 B：启动后端服务

```bash
# 1. 恢复与构建工程（全局开启 Warnings As Errors）
dotnet build Mutter.sln

# 2. 启动控制台宿主（默认进入 TUI 终端看板模式，同时启动 Web 服务）
dotnet run --project src/Mutter.ConsoleHost
```

- **TUI 交互**：终端将展示系统连接状态、实时日志流与热键操作导航。
- **Web 面板**：在浏览器中打开 `http://127.0.0.1:5188`，输入设置的口令即可登录管理。

---

控制台宿主默认在跨日或日志达到 16 MiB 后，于下一次写入时归档。启动和归档时清理超过 14 天的日志归档。可在 [配置示例](src/Mutter.Web/appsettings.example.json) 的 `Mutter.Logs` 下调整 `MaxFileMb` 和 `RetentionDays`。默认隐藏检索词、择机回复正文和部分模型原始输出片段。仅在排查问题时临时开启 `IncludeContent`，修改配置后重启。此开关不改变数据库中的聊天记录和决策记录。

## 管理面板开发 (Web Panel)

在对前端界面进行修改或调试时，可启动 Vite 开发服务器实现热更新（HMR）：

```bash
cd web
npm run dev
```

本地 Vite 开发服务运行在 `http://localhost:5199`，已配置代理自动将 `/api` 与 `/hub` 流量转发至后端的 `http://127.0.0.1:5188`。

---

## 生产部署 (Linux & systemd)

如果不想在本地编译，可直接使用 [Releases](#下载即用版本-releases) 中的 Linux 压缩包。以下为从源码发布的流程，项目提供了专为 Linux 设计的一键部署工具与服务模板：

```bash
# 1. 本地编译前端并发布 Linux 产物
cd web && npm ci && npm run build && cd ..
dotnet publish src/Mutter.ConsoleHost -c Release -r linux-x64 --self-contained false -o ./publish

# 2. 在服务器上通过 root 权限执行部署安装脚本
sudo ./deploy/install.sh ./publish
```

> `dotnet publish` 会优先使用本地 `appsettings.json`；本地没有该文件时自动用 `appsettings.example.json` 生成占位配置。从源码发布前请确认本地文件是占位符，否则真实凭据会进入发布目录；部署后再到服务器上填写真实值。
> 安装脚本会排除发布目录中的 `appsettings.Production.json` / `appsettings.Development.json` 等环境覆盖文件，并备份保留服务器上已有的全部 `appsettings*.json`，不会用开发机配置覆盖线上配置；面板口令请在服务器的 `appsettings.json` 中设置。
> 使用 `--self-contained false` 发布时，服务器需预先安装 **ASP.NET Core Runtime 10.0.16 或更新补丁**（不需要 SDK）。
> 首次部署后编辑 `/opt/mutter-bot/appsettings.json` 填入真实的 `Mutter:AppId`、`Mutter:ClientSecret` 与面板口令，再执行 `sudo systemctl restart mutter-bot`。首次改密所需的初始化码位于 `/opt/mutter-bot/logs/panel-bootstrap.token`（30 分钟有效，改密后失效）。

部署脚本会自动：
- 创建运行用户 `mutter-bot` 与安装目录 `/opt/mutter-bot`；
- 妥善备份已有的 SQLite 数据库（含 `-wal` 与 `-shm` 缓存日志防丢）；
- 注册并启动 systemd 守护服务（以 `--headless` 无头模式运行）。

> **升级到含服务商连接库的版本时**：首次启动会幂等迁移 AI 配置与预设（当前配置生成“现有连接”，含独立密钥的预设改为引用连接，无法判断归属的无密钥预设标记为“未绑定连接”）。升级前请务必备份 SQLite（含 `-wal`/`-shm`）；迁移不需要手工操作，重复启动不会重复建连接。详见 [服务商连接与模型目录](docs/ai-provider-connections.md)。

管理服务：
```bash
sudo systemctl status mutter-bot
sudo journalctl -u mutter-bot -f
```

> 💡 **Linux 运行提示**：若在最小化 Ubuntu 上运行报错，请安装 ICU：`apt-get install -y libicu-dev`。本项目发布的是 `linux-x64`（glibc）产物；Alpine 需要 glibc 兼容环境，并用 `apk add icu-libs` 安装 ICU。

### 面板安全部署建议

- **首次登录强制改密**：安装包自带的初始口令（`CHANGE_ME_STRONG_PASSWORD`）是公开信息。首次设置需通过本机或 SSH 端口转发登录，并填写服务器 `logs/panel-bootstrap.token` 中的初始化码（30 分钟有效，重启更换，改密后失效）完成改密；初始口令被修改前无法获得任何面板会话，公网请求也拿不到初始化码。
- **公网部署必须走 TLS**：程序默认只监听 `127.0.0.1:5188`，公网访问务必通过 Nginx/Caddy 等反向代理终止 TLS（Nginx 示例见 `deploy/nginx-mutter.conf.example`，含同机反代必须设置的 Host/转发头）。公网明文请求会被面板以 426 拒绝。
- **`PanelAuth:RequireSecureCookie`**：设为 `true` 后会话 Cookie 附加 `Secure` 标记（仅经 HTTPS 传输）。启用 TLS 反代后建议开启。
- 登录接口对同一 IP 连续 5 次失败锁定 15 分钟；面板口令以 PBKDF2（SHA-256、60 万次迭代、随机盐）哈希存储。

---

## 自检工具与质量保证

为了保证发版稳定性与择机发言逻辑的安全可靠，项目自带 `ProactiveCheck` 自动化自检工具：

```bash
# 执行逻辑与运行时回归自检（CI 流水线内置，仅使用合成临时库与假 HTTP）
dotnet run --project tools/ProactiveCheck -- --logic-only

# 只执行服务商连接自检（旧库补表/补列、迁移、掩码往返、引用保护、两种协议传输）
dotnet run --project tools/ProactiveCheck -- --connections-only

# 单独执行运行时回归（合成临时库与假 HTTP，不访问真实服务）
dotnet run --project tools/ProactiveCheck -- --runtime-only

# 全量自检（验证特定版本历史数据库升级与 DI 状态）
dotnet run --project tools/ProactiveCheck -- <sqlite-db-path>

# 前端查询、筛选与配置容量检查
cd web
npm test
npm run build
```

仓库根目录开启了 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` 强制约束，任何编译器警告均会导致构建失败。

---

## 贡献与安全

- **参与贡献**：请参阅 [CONTRIBUTING.md](CONTRIBUTING.md) 了解分支模型、提交规范、架构分层以及**不可协商的项目红线**。
- **安全报告**：发现安全隐患请参阅 [SECURITY.md](SECURITY.md) 使用 GitHub Security Advisory 私密通报。

---

## 品牌资产

标志、横版组合、应用图标、配色与使用规则见 [brand/README.md](brand/README.md)。矢量源文件与 PNG / ICO 导出均在 [`brand/`](brand/) 目录。

---

## 许可协议

本项目采用 [MIT 许可证](LICENSE) 开源。
