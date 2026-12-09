# UPLM Windows 服务器环境离线安装

本包适用于先准备一台新的独立 Windows x64 服务器，后续再部署 UPLM。安装 Microsoft Visual C++ v14 x64 和 MySQL Community Server 8.4.11 x64。MySQL 作为 `UptonPlmMySQL` Windows 服务自动启动，仅监听 `127.0.0.1:3308`。`plm` 业务库、业务账号和 API 服务由后续首装创建。此安装包用于空服务器，检测到旧 `UptonPdmMySQL` 实例时会停止并保留原环境。

## 适用环境

- Windows Server 2019 或 2022 x64，使用 64 位 Windows PowerShell 5.1 和管理员账户。仓库的首装方式是 Windows 服务及 Kestrel。
- 如果目标是 Windows Server 2025，脚本允许执行和复核。Oracle 当前 MySQL 8.4 支持清单列出 Server 2022 和 2019，尚未列出 2025。需要厂商明确支持的生产环境可选 Server 2022，并在目标机完成业务验收。[Oracle 支持平台](https://www.mysql.com/support/supportedplatforms/database.html)
- 使用本机固定 NTFS 磁盘，默认安装目录为 `C:\UPLM\plm`。安装前至少预留 2 GiB，图档库、数据库和备份容量按现场数据规模另行预留。安装目录须为专用空目录。若自定义路径，其各级父目录须由管理员控制。
- MySQL 固定使用仓库当前部署配套版本 8.4.11。Oracle 已发布更新的 8.4 LTS 补丁，生产补丁升级应与后续 UPLM 发布一起做数据库兼容性验证。[MySQL 8.4 发布说明](https://dev.mysql.com/doc/relnotes/mysql/8.4/en/)
- 将来安装 Windows x64 自包含 API 时，.NET 10 随应用交付。主服务器用 Kestrel 运行 API 和网页，无需安装 IIS、Node.js、Docker、WebView2 或 SolidWorks。若另选框架依赖型 API 包，再按该包要求安装 ASP.NET Core 10 x64 运行时。[Microsoft .NET 发布方式](https://learn.microsoft.com/dotnet/core/deploying/)
- 可选功能所需的环境随功能启用准备，包括独立 STEP/PDF 转图代理、Windows OCR 中文识别环境，以及 OPL 语音转写所需的 Whisper 程序和模型。

## 一条安装命令

把整个目录复制到目标服务器。在**管理员 Windows PowerShell** 中进入该目录，执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Install-ServerEnvironment.ps1"
```

脚本先校验两份介质，再检查 VC++、初始化 MySQL、注册服务并通过真实 SQL 登录复核版本、回环监听、目录和字符集。未安装适用的运行库时，脚本使用包内的 VC++ 安装器。若 VC++ 返回重启要求，重启后执行同一命令即可继续。重复运行已完成的环境会复核当前状态。发现端口或服务冲突时会停止并保留现场。

## 已有 UPLM 服务或应用文件

首装检测到新旧 API 服务、目标目录中的 API 文件或旧 MySQL 服务时，会列出具体触发项。只准备环境介质和 VC++ 时，在管理员 Windows PowerShell 中使用：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Install-ServerEnvironment.ps1" -PrerequisitesOnly
```

此模式校验离线介质并检查 VC++ x64 版本。MySQL 8.4.11 的构建记录标明使用 MSVC 编译器 19.29.30159.0。按此构建版本核定，脚本可复用 VC++ x64 14.29.30159.0 或更新的 v14 运行库，含 14.51.36247.0。仅当运行库版本不足或无法确认时，才使用包内安装器。检测到相关服务或端口正在使用时，运行库安装延后至维护时段。此模式保留已有 MySQL 和 UPLM 部署。[Microsoft 运行库兼容性](https://learn.microsoft.com/en-us/lifecycle/faq/visual-c-faq)

仅查看检测结果可运行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Install-ServerEnvironment.ps1" -Preflight
```

预检列出目标目录、发现的 API 文件、新旧服务及状态、端口监听和 VC++ 版本，供核对数据库是否已安装。只有应用文件残留、新旧服务均未注册且 3308 空闲时，可指定另一个专用空目录准备独立数据库，原目录保留。

## 复核与回执

安装回执 `C:\UPLM\plm\local\environment-status.json` 记录版本和各阶段耗时。MySQL 管理配置位于 `C:\UPLM\plm\local\secrets\mysql-root-client.ini`，由管理员和 SYSTEM 访问，勿转发其中的值。

单独复核安装结果或传输后的介质：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Install-ServerEnvironment.ps1" -VerifyOnly
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Install-ServerEnvironment.ps1" -VerifyMedia
```

## 文件清单

| 文件 | 用途 |
| --- | --- |
| `Install-ServerEnvironment.ps1` | 离线安装及复核 |
| `media.json` | 文件大小、精确版本和 SHA-256 |
| `payload\mysql-8.4.11-winx64.zip` | Oracle MySQL 社区版原始 ZIP |
| `payload\vc_redist.x64.exe` | Microsoft 已签名的 x64 离线安装器 14.52.37029.0 |

组件依据来自 [Oracle Windows 安装说明](https://dev.mysql.com/doc/refman/8.4/en/windows-installation.html) 和 [Microsoft VC++ 运行库说明](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist/)。离线脚本不下载依赖，目标系统需要正常的 Microsoft 代码签名证书信任。

## 后续接续 UPLM 首装

后续使用带 `-UsePreparedEnvironment` 选项的新首装脚本，并沿用本次 `InstallRoot`。届时由首装流程验证数据库、创建业务库和应用账号、安装 API 与网页。旧首装脚本会因已存在的数据库服务而停止。

在新服务器上执行后续升级、修复或发布脚本时，传入 `-InstallRoot 'C:\UPLM\plm'`，或传入本次实际选用的安装目录。
