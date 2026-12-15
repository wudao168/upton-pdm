# 独立转图电脑部署（PDF / STEP）——按步骤操作

正式发布（非标件BOM+图纸、标准件/电气/非标件正式发布与增补）审批通过后，系统会把 2D 工程图转 PDF、零件与装配转 STEP。
转换位置由 **系统管理 → 设置 → 图纸转换** 决定：可以用 API 服务器本机，也可以交给多台独立的转图电脑。改完立即生效，不需要重启服务。

下文里的“服务器”指**运行 UPLM API 的那台机器**（本机部署时就是有这个仓库目录 `C:\codex file\pdm` 的电脑）；“转图电脑”指装着 SolidWorks、专门做转换的另一台电脑。

## 0. 原理（先看一遍再动手）

```
最终审批通过
  → API 服务器把引用树源文件打包 (zip: manifest.json + sources/**)
  → POST http://<转图电脑IP>:5199/convert   （请求头 X-Pdm-Agent-Token）
  → 转图代理解包 → 调本机 SolidWorks 转换程序（静默打开、另存）→ 生成 PDF(2D) / STEP(3D)
  → 打包回传 (zip: result.json + outputs/**)
  → API 落盘：D:\PDM\Vault\<项目>\.release-previews\<发布包Id>\、发布暂存 previews\、发布目录 <Release>\<发布包号>\
```

源文件和结果都走 HTTP，所以**转图电脑不需要映射 PDM 共享目录、不需要连数据库**，只要网络能通。

## 方式A（推荐）：一键安装程序

服务器上已生成安装程序 **`.local\UplmPreviewAgentSetup.exe`**（约 3.3 MB，内嵌代理与转换程序，双击即用）。

1. 把 `UplmPreviewAgentSetup.exe` 拷到**转图电脑**（U盘/共享/远程桌面均可，只有一个文件）。
2. 在转图电脑上双击运行（会自动请求管理员权限）。
3. 在窗口里填写：**PLM 服务器地址**、**管理员账号/密码**（需要有系统设置权限）、**本机代理端口**（默认 5199）、**访问令牌**（点"生成令牌"自动生成）、**转换超时**（默认 30）。

   > **PLM 服务器地址填什么**：填**浏览器里打开 PLM 的那个地址**。局域网一般是 `http://<服务器IP>:5173`（API 在服务器上同时监听 `0.0.0.0:5173`）；
   > `5080` 只绑定在服务器本机回环（`127.0.0.1`），**从别的电脑连不上 5080**。
   > 如果端口填错，安装程序会自动在 5173 / 5080 之间重试并提示实际使用的地址。
4. 点 **一键安装并登记**。程序会自动完成：

   | 步骤 | 自动执行的内容 |
   | --- | --- |
   | 1 | 把转图代理与 SolidWorks 转换程序释放到 `C:\Program Files\UPLM Preview Agent` |
   | 2 | 生成 `PdmPreviewAgent.json`（端口、访问令牌、超时） |
   | 3 | 添加防火墙入站规则 `UPLM Preview Agent`（TCP 端口） |
   | 4 | 注册开机自启计划任务 `UPLM Preview Agent`（以当前账号运行，最高权限） |
   | 5 | 启动代理并自检 `http://127.0.0.1:5199/health` |
   | 6 | 用管理员账号登录 PLM |
   | 7 | 把本机登记为 PLM 的转图服务器（自动填入地址/令牌/超时并切换为"远程转图服务器"），并做一次服务器侧连通性测试 |

   安装程序在动手之前会先探测 PLM 是否可达（不可达直接报错退出，不会在本机留下半成品）；第 7 步如果服务器无法回连本机代理，会自动把 PLM 切回"本机转换"并提示检查网络/防火墙，避免发布被卡住。

5. 看到"安装完成，本机已登记为PLM的转图服务器。"即完成；到 PLM 的 **系统管理 → 设置 → 图纸转换** 可直接看到已填好的地址与令牌。
6. 需要卸载/迁移时，再次运行同一安装程序，点 **卸载本机代理**（会停止代理、删除计划任务与防火墙规则、删除安装目录，并尝试把 PLM 切回"本机转换"）。

批量部署可用静默模式（IT 常用，返回值 0=成功）：

```powershell
UplmPreviewAgentSetup.exe /install /silent /server http://192.168.2.8:5080 /user admin /password 密码 /port 5199 /timeout 30
UplmPreviewAgentSetup.exe /uninstall /silent /server http://192.168.2.8:5080 /user admin /password 密码
```

静默模式日志：`%TEMP%\uplm-preview-agent-setup.log`。

## 方式B（备用）：手工部署

### 步骤 1：在 API 服务器上准备代理包

代理包已经在服务器上打好了：`C:\codex file\pdm\.local\preview-agent\`（12 个文件，约 3.2 MB）：

| 文件 | 作用 |
| --- | --- |
| `Upton.Pdm.PreviewAgent.exe` | 转图代理（net48，Windows 自带运行时） |
| `PdmPreviewAgent.json` | 代理配置（端口/令牌/超时等） |
| `preview-worker\` | SolidWorks 转换程序 + 互操作程序集（必须与 exe 保持相对位置） |
| `Run-PreviewAgent.ps1` | 前台启动（首次测试用） |
| `Install-PreviewAgentTask.ps1` | 注册开机自启计划任务 |

需要重新生成（改了代理代码后）：

```powershell
cd 'C:\codex file\pdm'
& .\.dotnet\dotnet.exe build src\Pdm.PreviewAgent\Pdm.PreviewAgent.csproj -c Release --no-restore
& .\.local\Build-PreviewAgentPackage-20260920.ps1
```

## 步骤 2：复制到转图电脑

在**服务器**上执行（把 `192.168.2.50` 换成转图电脑的 IP / 主机名；`D$` 表示该机的 D 盘共享，需有管理员权限）：

```powershell
robocopy 'C:\codex file\pdm\.local\preview-agent' '\\192.168.2.50\D$\UPLM\preview-agent' /E /R:1 /W:1
```

或者远程桌面到转图电脑，直接从服务器共享/移动硬盘复制整个 `preview-agent` 文件夹到 `D:\UPLM\preview-agent`。

复制完成后，转图电脑上应有：`D:\UPLM\preview-agent\Upton.Pdm.PreviewAgent.exe`、`PdmPreviewAgent.json`、`preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe` 等。

## 步骤 3：确认转图电脑的运行条件

- Windows（x64），已安装 **SolidWorks**（建议与设计端同版本），能正常打开图纸、无弹窗、许可可用。
- .NET Framework 4.8（Windows 10/11 自带）。
- 建议用一个**专用 Windows 账号**运行代理（SolidWorks 需要用户配置文件），不要用 SYSTEM。

## 步骤 4：配置代理（转图电脑上）

用记事本/VS Code 打开 `D:\UPLM\preview-agent\PdmPreviewAgent.json`：

```json
{
  "Port": 5199,
  "BindAddress": "0.0.0.0",
  "Token": "换成一段口令",
  "WorkerPath": "",
  "WorkRoot": "",
  "TimeoutMinutes": 30
}
```

| 字段 | 说明 |
| --- | --- |
| `Port` | 代理监听端口，默认 5199，与设置页里填的端口一致 |
| `BindAddress` | 默认 `0.0.0.0`（监听所有网卡）；只想本机测试可改 `127.0.0.1` |
| `Token` | 访问口令，需与 PLM 设置页的“访问令牌”一致；留空 = 不校验（不建议） |
| `WorkerPath` | 留空 = 用 `preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe` |
| `WorkRoot` | 留空 = 用系统临时目录；可改成磁盘空间充足的自定义目录 |
| `TimeoutMinutes` | 单批转换超时（分钟），与设置页保持一致 |

## 步骤 5：放通端口并启动

在**转图电脑**上用管理员 PowerShell：

```powershell
# 5.1 放通入站端口（只需一次）
New-NetFirewallRule -DisplayName 'UPLM Preview Agent' -Direction Inbound -Protocol TCP -LocalPort 5199 -Action Allow

# 5.2 先前台运行，确认没有报错（Ctrl+C 结束）
cd D:\UPLM\preview-agent
.\Run-PreviewAgent.ps1
```

前台运行时应看到：

```
转图代理已启动：http://0.0.0.0:5199/
工作目录：C:\Users\<账号>\AppData\Local\Temp\UPTON-PLM\preview-agent；转换程序：D:\UPLM\preview-agent\preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe；超时：30 分钟；访问令牌：已设置
```

## 步骤 6：验证代理可达（在服务器上做）

```powershell
Invoke-RestMethod -Uri 'http://192.168.2.50:5199/health' -TimeoutSec 10
```

应返回：

```json
{ "status": "ok", "machine": "SW-PC", "workerPath": "D:\\UPLM\\preview-agent\\preview-worker\\Upton.Pdm.SolidWorks.PreviewWorker.exe", "workerExists": true, "timeoutMinutes": 30 }
```

- 连不上：检查代理是否在运行、IP/端口、防火墙（步骤 5.1）。
- `workerExists=false`：`preview-worker` 目录被移动或缺失，请恢复目录结构或修改 `WorkerPath`。

## 步骤 7：注册开机自启（转图电脑上，可选但推荐）

```powershell
cd D:\UPLM\preview-agent
.\Install-PreviewAgentTask.ps1
```

它会注册名为 `UPLM Preview Agent` 的计划任务（开机启动、以当前账号运行、失败自动重试）并立即启动；查看状态：

```powershell
Get-ScheduledTask -TaskName 'UPLM Preview Agent' | Select-Object TaskName,State
Get-NetTCPConnection -LocalPort 5199 -State Listen
```

## 步骤 8：在 PLM 里选择这台转图服务器

1. 用管理员登录 PLM（网页或客户端）。
2. 打开 **系统管理 → 设置 → 图纸转换**。
3. 转换方式选 **远程转图服务器（推荐）**。
4. 转图服务器地址：`http://192.168.2.50:5199`（不要带结尾斜杠）。
5. 访问令牌：与步骤 4 的 `Token` 一致。
6. 转换超时（分钟）：建议 30（1–120）。
7. 点 **测试连接** —— 会**用你当前页面填写的内容**去探测（不需要先保存），成功提示：“已连接转图服务器 SW-PC，SolidWorks转换程序就绪。”
8. 点 **保存图纸转换设置**，立即生效，无需重启服务。

> 想改回服务器本机转换：转换方式选“本机（API服务器上的SolidWorks）”保存即可，此时 API 服务器必须装 SolidWorks，转换程序需位于 `<API目录>\preview-worker\`。

## 步骤 9：首次发布验证

1. 提交并走完一个“非标件BOM+图纸·正式发布”（最后一位主管点通过）。
2. 观察转图电脑的控制台/计划任务历史，应出现：
   ```
   [HH:mm:ss] 收到转换任务 N 项，来源 192.168.2.8:xxxxx
   [HH:mm:ss] 转换完成 N 项
   ```
3. 到服务器上检查三处产物：
   - `D:\PDM\Release\<项目号>\<发布包号>\previews\`（每个 Drawing 一个 `.pdf`、每个 Part/Assembly 一个 `.step`）
   - `D:\PDM\Vault\<项目号>\.release-previews\<发布包Id>\`（同内容）
   - 网页/客户端里图档版本的 PDF / STEP 下载可用

## 运行与失败处理

- 新发布包优先分配给所属公司已启用、空闲时间最长的可用主机。按发布包 ID 在 MySQL 独占登记。整包、PDF、STEP、逐张补转、批量补转都限定原机。同一项目的新包可以分开执行。原机停用或失联时保留等待，禁止把剩余图档改派给另一台。旧包只有派单日志时，按可唯一识别的历史主机名核对。没有历史记录的包从首次新派单起绑定。
- 忙碌或离线时由 PLM 等待，每 15 秒检查待办，等待不消耗转换重试次数。暂时失败后依次至少等 15、60、180 秒再试，已达上限、图纸需要修复、许可或授权不符须按提示处理。重试先核对冻结版本及审批状态。可续跑的发布包直接用“重试转图”，无需重走审批。
- 新代理的每次派单都有唯一回执号。启用访问令牌时，结果默认保留 60 分钟，回传中断会在原机取回一次。不能确认派单的结果禁止入库。安装目录、交互账号和本机数据目录中的 `agent-id` 需要保持稳定，不可把身份文件复制到第二台主机。已核验主机身份的包可以随原机地址迁移，旧包仅有原地址时保留原地址限制。
- 每次转换前会校验源文件大小与 SHA256；发布包创建后源图档被改会直接中止并提示重建发布包。
- 工作台、诊断和更新需要转图机能访问配置中的 PLM 地址。使用可信内网，优先使用 HTTPS，并为每台主机设置独立令牌。

## 在代理上直接修改地址

1. 打开 **本机设置 → 连接与登记**。填写 PLM 地址、代理名称、监听端口和本机独立令牌。可选“自动选择”或手动选择一块网卡。支持 10、172.16 至 172.31、192.168 开头的局域网 IPv4 地址。自动选择单一网卡或到 PLM 的实际出口。多网卡且 PLM 使用域名时，请手动选卡。
2. 点击“测试连接”并保存。变更 PLM 地址时先检查服务标识和健康状态。若失败则保留旧配置。已接收任务完成后才切换设置。修改端口前请确认 PLM 能访问新端口。切换 PLM 后需在新地址重新登录，原登录令牌不会复用。
3. 使用拥有对应公司存储设置管理权限的账号登录工作台。首次登记、主动改名称、超时或令牌后点击“重新登记”。建议每台主机使用独立随机令牌。首次升级旧代理应在原地址核验登记后再换 IP。没有历史主机标识的旧包继续使用原登记限制，不自动推断身份。
4. 登录有效时，代理每 30 秒核对本机 IP 和端口，地址不变时不重复发送登记请求。自动同步需要已有登记，PLM 会反向访问代理并核对随机挑战、主机标识及实际地址，保留原公司、启停、名称和超时。失败后间隔 2 分钟再试。原地址冲突、令牌错误或无法回连时，PLM 原登记不变，界面会提示处理。本机参数已保存但 PLM 登记失败时，可恢复原端口或修复连接后重新登记。未登录、权限不足、会话过期时无法自动同步，不能自动恢复已删除的登记。
5. 在 **本机设置 → 版本更新** 查看当前版本。默认跟随 PLM，取消勾选后可填独立更新服务的根地址，勿附加渠道路径。独立服务应提供相同的 `/updates/preview-agent/` 签名文件。保存后可用“检查更新”“立即更新”和“更新记录”。没有面向本机的生效清单时会显示暂无更新。渠道返回 404 只表示未拿到本机清单，不能证明镜像已同步。更新记录保留最近 100 条启动、版本检查发现、切换及异常记录，最终结果以启动版本及两端健康检查为准。

## 1.4.0 起的运行与自动更新

- 旧代理先使用受支持的升级流程引入自动更新能力。使用标准 Program Files 目录、开启登录任务、保留交互会话和原有配置。代理只回收自己启动的会话。Windows 登录任务在异常退出后每分钟重试，最多 3 次。请确认 Windows 用户登录、SolidWorks 许可和启动自检正常。主动退出不会触发故障重启。
- 自动更新开关及独立更新地址优先使用“本机设置”中保存的偏好。可在安装目录的 `PdmPreviewAgent.json` 设置 `AutomaticUpdates` 初始值（默认开启）、`UpdateCheckMinutes`（15）、`TransferIdleSeconds`（120）、`WorkerIdleMinutes`（30）、`MaxWorkerMemoryMb`（8192）、`ResultRetentionMinutes`（60）和 `MinimumFreeSpaceMb`（1024）。更改文件后在空闲时重启代理。低磁盘空间时停止接单并清理可过期回执。
- 仅在明确要求发布更新时使用下述流程。给代理、工作器和安装项目设置一致的四段文件版本，使用已核对的发布证书设置 `UPLM_UPDATE_SIGNING_CERTIFICATE`。执行 `deploy/New-PreviewAgentSetup.ps1 -PayloadOnly` 准备独立候选。核对内容和版本后，在本机仓库用 PowerShell 7.5 执行 `deploy/Publish-PreviewAgentUpdate.ps1 -PayloadRoot $payload -Version $version -Servers $servers` 预检。`$servers` 只传已核对、已启用的转图主机地址数组，首台为试点。单机需加 `-MaintenanceWindow`。预检不会发布，明确发布时再加 `-Activate`。
- 渠道位于本机 API 的 `wwwroot/updates/preview-agent`。每台主机只读取自己身份对应的短期清单。包哈希、版本、主机和到期时间受签名保护。主机空闲时下载并核对，使用随代理内置的升级脚本切换，备份程序及计划任务，自动执行 SolidWorks 启动自检和双版本检查。切换出错时尝试回滚。连续两次健康检查通过才通知下一台。默认每台等待 35 分钟，可用 `-TimeoutMinutes` 调整。长任务、掉线或检查失败导致超时时停止后续发布。未确认原因前保留备份和失败标记，排除故障后发布新版本。
- 自动检查不能替代真实 PDF 和 STEP 验收。首次上线或更换 SolidWorks 环境时，先在维护窗口单机验证代表性样本和回退，再向其余已启用主机发布。

## 本机缓存管理

适用于带有 **本机设置 → 缓存管理** 页的转图代理。该页仅操作当前代理的本机缓存，不能远程清理其他主机。每台代理使用独立工作目录，不要与图档工作区或正式发布目录混用。

1. 打开页面自动核对已识别文件，点击 **刷新** 可再次查看。容量包括本机任务临时文件、异常残留、失败诊断、回传包、历史记录与日志、升级文件和备份。容量按文件长度统计，可释放值为预估，文件占用、属性或时间变化会影响实际结果。
2. 点击 **清理规则** 可修改下表参数，再点 **保存设置**。历史天数在 **处理参数** 修改。设置等待在途任务结束才切换。修改清理参数后，当前实例保存的规则优先于安装目录 `PdmPreviewAgent.json` 的默认值。保存前可取消修改。
3. 点击 **立即安全清理** 直接执行已保存的到期规则。无需暂停接单。工作目录或规则尚未保存时请先保存或取消。界面显示本次释放量、跳过项和当前进程上次自动清理时间。
4. 若工作盘仍不足，请核对 **处理参数 → 工作目录** 和跳过项。工作目录默认为 `%TEMP%\UPTON-PLM\preview-agent`，实际以运行账号下的配置为准。切换工作目录后，原目录不会继续扫描。保留无法确认的目录并查验诊断，避免整目录删除。

| 清理规则 | 配置项 | 默认值 |
| --- | --- | --- |
| 异常任务残留、过期升级缓存的最短保护期 | `OrphanHours` | 24 小时 |
| 失败清单及结果诊断 | `FailureDays` | 7 天 |
| 回传重试包 | `ResultRetentionMinutes` | 60 分钟 |
| 历史批次、诊断日志 | `HistoryRetentionDays` | 30 天 |
| 保留已核对的升级备份 | `BackupCount` | 至少 2 份 |
| 正常清理间隔 | `CleanupMinutes` | 10 分钟 |
| 缓存软上限 | `CacheLimitGb` | 20 GB |
| 提前清理的工作盘剩余空间 | `CleanupFreeSpaceMb` | 10240 MB |
| 预警、暂停接单的工作盘剩余空间 | `WarningFreeSpaceMb`、`MinimumFreeSpaceMb` | 5120 MB、1024 MB |

代理启动约 10 秒后首次后台检查，后续达到软上限或低于空间触发值时可提前检查，两次自动执行间隔至少一分钟。空间恢复后解除磁盘接单限制，手动暂停仍有效。空间紧张也保留有效回传包和正在处理的文件。触发阈值不会强制缩短保留期，低于阈值时需关注缓存之外的磁盘占用。MB 和 GB 按 1024 进位。

新任务使用主机及批次标记。旧任务缺标记时，仅尝试核对本地旧转换清单和实际源文件、输出路径。目录链接、无法核实的旧任务、混入的清单外图档、回执标识错误、升级失败备份等保留。版本备份按升级成功记录、原位置、配置和两项程序文件核对，保留最新的指定份数，额外备份过保护期才回收。更新防重复尝试标记继续保留。此处不清理 SolidWorks PDM 文件库工作区、原始图档、PLM 正式发布文件或系统临时目录中的其他内容。

## 主机监控与提醒

在转图代理的工作台点击 **主机监控**。第一行是本机检测结果。登录 PLM 且拥有相应公司存储设置管理权限后，还会显示 PLM 视角下的已登记主机。本机也可能出现在中央登记列表，两个视角分别展示，不能累加。退出、会话失效、切换 PLM 或获取中央状态失败会清除远端统计。停用主机不参与此处轮询。

- 使用支持监控的代理，在原机完成主机标识登记并保持双方时间同步。核对令牌、版本、时钟和网络后再处理缺少统计的问题。旧代理可继续显示基础状态。普通健康检查不会返回统计内容。
- 最近 24 小时按结束时间统计。每次尝试计一批，文件成功和失败按本机处理记录计数，未回传批次含中断。平均和 P95 从收到请求算到代理结束处理，不含在 PLM 中等待的时间。核实正式交付时以 PLM 的发布回执为准。
- 在安装目录的 `PdmPreviewAgent.json` 可调整下表参数。参数随程序启动加载。计划停机时先暂停接单，等正在处理的批次完成，再正常重启代理。

| 参数 | 默认值 | 生效条件 |
| --- | --- | --- |
| `WarningFreeSpaceMb` | 5120 | 工作盘剩余空间低于该值时提醒，单位 MiB |
| `MinimumFreeSpaceMb` | 1024 | 保留已有接单保护。本地盘低于该值或读取失败时暂停接单。共享路径未测得容量时显示横线 |
| `OfflineWarningSeconds` | 120 | 持续观察到离线、响应异常或故障隔离后提醒。连续两轮间隔超过 60 秒重新计时 |
| `StallWarningMinutes` | 10 | 转换阶段长时间未收到新进度时提醒。实际超时仍按已有任务超时设置执行 |
| `FailureWarningCount` | 3 | 连续整批失败或未回传达到阈值后提醒 |

SolidWorks 启动异常时，在空闲主机检查桌面会话、许可及启动弹窗，再执行 **启动自检**。启动提醒来自转换程序返回的启动失败分类或本次会话的启动自检。单张图纸出错不会单独触发许可提醒。自检通过或后续批次正常启动并有成功文件后重新判定。提醒显示在工作台和系统托盘提示文字中。远端连续告警依赖已登录的工作台持续刷新，未设置短信或邮件通知。提醒不会改变发布包归属。

## 常见排查

| 现象 | 处理 |
| --- | --- |
| 安装程序提示"无法访问PLM服务器…连接超时/拒绝连接" | 地址填成了 `:5080`（只对本机开放）。改成浏览器里打开PLM的地址，局域网一般是 `http://<服务器IP>:5173`；确认服务器防火墙放通 5173 |
| 安装程序提示"PLM服务器无法访问本机代理" | 服务器到转图电脑的 5199 端口不通：检查转图电脑防火墙（安装程序会自动加规则）、网段/路由、代理是否在运行；处理后重新运行安装程序 |
| 测试连接提示无法连接 | 代理是否在运行、端口/防火墙、IP 是否正确（先用步骤 6 的 health 验证） |
| 提示 401 令牌不正确 | 设置页令牌与 `PdmPreviewAgent.json` 的 `Token` 不一致（或含空格） |
| 提示未找到转换程序 | `preview-worker\` 缺失，或 `WorkerPath` 配错 |
| 打开/另存失败或超时 | 在转图电脑上手工打开该图纸确认正常；确认无许可/弹窗/文件被占用；必要时调大超时 |
| 提示“发布引用树包含重名源文件” | 项目引用树里有同名文件，需先在设计端改名 |

## 相关文件

新版代理管理程序支持自定义服务器名称，填写内容会自动保存；密码和令牌使用当前 Windows 用户的 DPAPI 加密。关闭窗口会进入系统托盘，双击托盘图标恢复窗口，托盘菜单可退出管理窗口，代理仍继续运行。安装后代理和托盘管理程序在当前用户登录时自动启动，SolidWorks 需要该用户的桌面会话。

多台电脑各自运行安装程序并登记，PLM 保留全部服务器，按在线与忙闲状态选择空闲机器，全部忙碌时排队。相同地址重复登记更新名称和配置；卸载只移除本机，其他机器继续工作。管理窗口每秒检查本机记录是否变化，每 5 秒检查本机资源。登录后通常每 20 秒刷新 PLM 队列，有运行中发布包时每 5 秒刷新；这些信息表示执行阶段和任务数量，不代表单张图纸的百分比进度。

- 代理源码：`src/Pdm.PreviewAgent/`；转换程序：`src/Pdm.SolidWorks.PreviewWorker/`
- 一键安装程序源码：`src/Pdm.PreviewAgent.Setup/`（WinForms + 内嵌载荷）
- API 侧转换与协议：`src/Pdm.Infrastructure/SolidWorksServerPreviewConverter.cs`
- 设置项：`PreviewConversionSettings`（存于 `pdm_system_setting` 的 `preview_conversion` 键）
- 代理打包脚本：`deploy/New-PreviewAgentSetup.ps1`
- 安装程序打包脚本：`.local/Build-PreviewAgentSetup-20260920.ps1`（生成 `.local/UplmPreviewAgentSetup.exe`）
