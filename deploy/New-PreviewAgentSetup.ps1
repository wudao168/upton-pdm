[CmdletBinding()]
param(
    [switch]$PayloadOnly,
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+\z')][string]$TestVersion
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'LocalDotnetSdk.ps1')
$dotnet = Resolve-PdmDotnetSdk -ProjectRoot $root
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'src/Pdm.PreviewAgent/Pdm.PreviewAgent.csproj') -Raw)).Project.PropertyGroup.Version
if ($TestVersion) {
    if (!$PayloadOnly -or [version]$TestVersion -le [version]$version) { throw '测试版本仅用于构建更高版本的更新载荷。' }
    $version = $TestVersion
}
. (Join-Path $PSScriptRoot 'ClientUpdateSigning.ps1')
$stage = Join-Path $root ".artifacts\preview-agent-setup-$version"
$payload = Join-Path $stage 'payload'
$output = Join-Path $root "output\UPLM-PreviewAgent-$version"
foreach ($path in @($stage, $payload, $output)) {
    if (-not [IO.Path]::GetFullPath($path).StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw '安装包目录越界。' }
    New-Item -ItemType Directory -Path $path -Force | Out-Null
}
foreach ($component in @('agent','worker','setup')) { New-Item -ItemType Directory -Path (Join-Path $stage $component) -Force | Out-Null }
$publicKey = Join-Path $stage 'update-public.xml'
Export-UplmUpdatePublicKey (Get-UplmUpdateSigningCertificate) $publicKey
& $dotnet build (Join-Path $root 'src\Pdm.PreviewAgent\Pdm.PreviewAgent.csproj') "-p:UplmUpdatePublicKeyFile=$publicKey" "-p:Version=$version" -c Release --artifacts-path (Join-Path $stage "build") -p:NuGetAudit=false -p:UseSharedCompilation=false -o (Join-Path $stage 'agent') -v quiet
if ($LASTEXITCODE -ne 0) { throw '前台代理编译失败。' }
& $dotnet build (Join-Path $root 'src\Pdm.SolidWorks.PreviewWorker\Pdm.SolidWorks.PreviewWorker.csproj') "-p:Version=$version" -c Release --artifacts-path (Join-Path $stage "build") -p:NuGetAudit=false -p:UseSharedCompilation=false -o (Join-Path $stage 'worker') -v quiet
if ($LASTEXITCODE -ne 0) { throw '转换程序编译失败。' }
foreach ($component in @('agent','preview-worker','upgrade')) { New-Item -ItemType Directory -Path (Join-Path $payload $component) -Force | Out-Null }
$files = [Collections.Generic.List[object]]::new()
foreach ($name in @('Upton.Pdm.PreviewAgent.exe','Upton.Pdm.PreviewAgent.exe.config')) {
    Copy-Item -LiteralPath (Join-Path (Join-Path $stage 'agent') $name) -Destination (Join-Path $payload 'agent') -Force
    $files.Add([pscustomobject]@{Path=$name;Sha256=(Get-FileHash -LiteralPath (Join-Path (Join-Path $payload 'agent') $name)).Hash})
}
foreach ($name in @('Upton.Pdm.SolidWorks.PreviewWorker.exe','Upton.Pdm.SolidWorks.PreviewWorker.exe.config','QRCoder.dll','pdfium.dll')) {
    Copy-Item -LiteralPath (Join-Path (Join-Path $stage 'worker') $name) -Destination (Join-Path $payload 'preview-worker') -Force
}
foreach ($name in @('SolidWorks.Interop.sldworks.dll','SolidWorks.Interop.swconst.dll')) {
    Copy-Item -LiteralPath (Join-Path 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS' $name) -Destination (Join-Path $payload 'preview-worker') -Force
}
foreach ($file in Get-ChildItem (Join-Path $payload 'preview-worker') -File) { $files.Add([pscustomobject]@{Path=('preview-worker\'+$file.Name);Sha256=(Get-FileHash -LiteralPath $file.FullName).Hash}) }
$agentFiles=@(Get-ChildItem (Join-Path $payload 'agent') -File)
$workerFiles=@(Get-ChildItem (Join-Path $payload 'preview-worker') -File)
if ($agentFiles.Count -ne 2 -or $workerFiles.Count -ne 6) { throw '载荷包含预期之外的文件，未生成安装包。' }
foreach ($path in @((Join-Path $payload 'agent\Upton.Pdm.PreviewAgent.exe'),(Join-Path $payload 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe'))) {
    if ((Get-Item -LiteralPath $path).VersionInfo.FileVersion -ne "$version.0") { throw '代理与转换程序版本不一致。' }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Update-PreviewAgent.ps1') -Destination (Join-Path $payload 'upgrade\Update-PreviewAgent.ps1') -Force
@{Version="$version.0";Files=@($files)} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $payload 'upgrade\files.json') -Encoding UTF8
if ($PayloadOnly) {
    [pscustomobject]@{ Version="$version.0"; PayloadRoot=$payload; Files=$files.Count }
    return
}
& $dotnet build (Join-Path $root 'src\Pdm.PreviewAgent.Setup\Pdm.PreviewAgent.Setup.csproj') -c Release --artifacts-path (Join-Path $stage "build") -p:NuGetAudit=false -p:UseSharedCompilation=false `
    "-p:PreviewAgentPayloadRoot=$payload" -o (Join-Path $stage 'setup') -v quiet
if ($LASTEXITCODE -ne 0) { throw '完整安装程序编译失败。' }
$setup = Join-Path $output "UPLM-PreviewAgent-Setup-$version.exe"
Copy-Item -LiteralPath (Join-Path $stage 'setup\Upton.Pdm.PreviewAgent.Setup.exe') -Destination $setup -Force
$instructions = @'
UPLM 转图服务代理 {0} 完整安装程序

请将安装EXE复制到其他需要转图、且已安装SolidWorks的Windows服务器上运行。
本EXE已包含前台代理、转换程序、互操作程序集及全部应用依赖，不需要另行复制payload文件夹。

默认安装目录：C:\Program Files\UPLM Preview Agent
主程序：Upton.Pdm.PreviewAgent.exe

新服务器：从 PLM 的 PDF / STEP 转图服务器设置复制本公司接入地址，点击“安装并申请接入”。无需 PLM 账号、密码或手动令牌。也可仅安装，稍后在工作台保存接入地址。
审批：在同一公司的转图服务器设置中核对名称、地址与主机标识，再允许接入。未批准前不派单。网络中断后自动重试，驳回或移除后需在代理上手动重新申请。
1.5.3：更新前等待进程、端口和文件释放，回退时记录失败阶段。确认恢复后仅自动补试一次，仍失败可排查后手动重试。旧版无法切换时请使用本安装包升级。
1.5.2：支持直接粘贴 PLM 内网 HTTPS 公司接入地址，连接、申请、任务和自动更新统一验证证书，无需手工安装内网根证书。
1.5.1：发布包、主机监控和五个设置页签在顶部独立显示，返回发布包保留列表。顶部“连接与登记”首行粘贴“本公司接入地址”，请保留 # 后的公司标识。网络可达后仍需确认待审批或已批准状态。
1.5.0：支持免账号申请、集中审批、原机自动核对地址和保留配置升级。工作台查看中央业务数据或执行重试仍需相应授权。
已有服务器：选择原安装目录，点击“升级（保留配置）”，无需重复登录PLM；原地址、端口和令牌保留，失败自动回退。

1.4.1：安装后可从桌面或开始菜单启动。开始菜单 → UPLM 转图代理 → 修复或卸载，也可从 Windows 已安装的应用卸载。
修复程序文件、登录任务、防火墙规则和快捷方式，保留原配置。修复前请先等待队列完成。已自动更新至更新版本的主机请使用匹配的完整安装包，避免回退。
卸载保留配置、备份和历史记录，不删除源图。请在 PLM 中核对并停用该主机登记；再次使用原目录时选择修复即可恢复。
1.4.0：按发布包固定主机，支持故障重试、回执补传和空闲时签名升级。请保留原登录账号及主机标识。
1.3.0：单页查看发布包、逐张结果、多机状态和处理记录；登录后可重试选中图纸或单独重试PDF标识。
1.2.3 修复日志文件无法创建的启动弹窗：每次启动使用独立可写日志目录，启动完成恢复原设置；启动失败不再对同批每个文件重复启动。专用机升级时可恢复已卡住超过一分钟的1.2.2启动请求，正常转图任务仍须完成后升级。
安装器默认勾选“专用转图机”，适用于PC-07等不用于人工设计的电脑；普通设计电脑请取消勾选。
日志会自动脱敏、压缩上传到PLM“客户端日志→转图代理”，断网后补传；升级后会补传近7天处理历史。服务端需同时更新到支持转图代理日志的版本。

安装后直接显示转图工作台，可以收起到Windows右下角托盘，双击图标恢复。
安装窗口完成后退出，代理自己负责显示状态和托盘，不再另起独立管理窗口。
若有正在处理或排队的任务，请等任务完成后再升级；暂停接收但已空闲时可以升级。

图档原存档不会因代理界面更新被改写。目标转图服务器安装完成后，请重新发起一批转图并确认实际结果。
'@
($instructions -f $version) | Set-Content -LiteralPath (Join-Path $output '安装说明.txt') -Encoding UTF8
[pscustomobject]@{Version="$version.0";Setup=$setup;InstallDirectory='C:\Program Files\UPLM Preview Agent';PayloadFiles=$files.Count;SizeBytes=(Get-Item $setup).Length;Sha256=(Get-FileHash -LiteralPath $setup).Hash} |
    ConvertTo-Json | Tee-Object -FilePath (Join-Path $stage 'package.json')
