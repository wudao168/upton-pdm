# UPLM

面向非标自动化设计团队的独立PLM。一期交付范围包括SolidWorks插件、Windows工程客户端和它们依赖的PLM API、MySQL数据模型与文件库。

## 端口与系统隔离

| 服务 | PLM默认端口 | CRM保留端口 |
| --- | ---: | ---: |
| MySQL | 3308 | 3306 |
| API | 5080 | 8080 |
| 客户端UI开发服务 | 5173 | 5174 |

新装 PLM 默认使用 `C:\UPLM\plm`、MySQL 数据库 `plm`、应用账号 `plm_app` 和 Windows 服务 `UptonPlmApi`、`UptonPlmMySQL`。原有部署继续按已配置的服务、数据库和存储目录运行。PLM 和 CRM 使用各自的数据库与文件库。

先准备 Windows 服务器环境时，参阅 [离线环境安装](deploy/server-environment/README.md)。

## 本地构建

```powershell
. .\deploy\LocalDotnetSdk.ps1
$dotnet = Resolve-PdmDotnetSdk -ProjectRoot $PWD.ProviderPath
& $dotnet restore Pdm.slnx
& $dotnet build Pdm.slnx --no-restore
pnpm.cmd install
pnpm.cmd ui:build
```

开发环境 API 默认监听 `http://127.0.0.1:5080`，客户端 UI 默认监听 `http://127.0.0.1:5173`。新装生产环境通过 `PLM_DB_PASSWORD`、`PLM_BOOTSTRAP_ADMIN_PASSWORD` 和 `PLM_JWT_SIGNING_KEY` 提供数据库密码、管理员初始密码和 JWT 签名密钥。

## 目录

- `src/Pdm.Api`：认证、项目、图档、BOM、审批、发包与审计API。
- `src/Pdm.Infrastructure`：MySQL持久化、迁移、文件存储与发布包生成。
- `src/Pdm.SolidWorks.Addin`：SolidWorks 2022–2025插件。
- `src/Pdm.SolidWorks.PreviewWorker`：最终审批通过后由API服务器调用的SolidWorks STEP/PDF转换进程；不在设计人员电脑或签入阶段运行。
- `src/Pdm.Desktop`：WPF + WebView2客户端壳层。
- `src/pdm-ui`：Vue 3客户端界面。
- `docs/acceptance`：一期验收说明。
