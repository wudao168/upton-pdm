# UPLM 旧版 Windows 服务退役

用于在标准 UPLM Windows 服务器上处理 `UptonPdmApi` 和 `UptonPdmMySQL`。执行时会停止旧系统。请在可停机时段，用管理员 Windows PowerShell 在解压目录执行：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Retire-LegacyServerServices.ps1" -Apply
```

省略 `-Apply` 时只做核对。脚本识别旧服务的实际安装路径、运行账户、依赖、MySQL 监听和业务库。发现其他依赖、新服务、另外的库或仍连接旧数据库的程序时会停止。

旧 API 配置文件缺失时，脚本优先读取服务中的数据库连接配置。如果也缺少连接配置，会根据旧版默认值，通过本机实例 UUID、数据目录、唯一业务库、应用账号和迁移台账共同核实数据库，再停旧服务。

默认备份位置为 `C:\ProgramData\UPLM\LegacyRetirement`，每次建立独立目录。脚本保存服务注册表及权限、应用配置、可用密钥、业务库 SQL 和触发器 SQL。原安装目录、MySQL 数据目录和图档库保留在原位。这次备份不额外复制图档文件。整个备份目录包含机密，仅限服务器管理员和 SYSTEM 使用。

脚本先停 API 并导出数据库，核对 SQL 完成标记并记录文件 SHA256，再停 MySQL。只有两项服务都停止并释放 3308 后才注销。注销前发生错误时尝试恢复因此次操作停止的旧服务。脚本通过 Windows 服务状态复查注销结果。[Microsoft 服务注销说明](https://learn.microsoft.com/en-us/windows/win32/api/winsvc/nf-winsvc-deleteservice)

如果输出提示 Windows 正等待释放服务，请关闭打开的服务管理器窗口。使用同一条命令，并附上输出中的本次备份目录：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Retire-LegacyServerServices.ps1" -Apply -ResumeFrom "本次备份目录"
```

需要恢复旧系统时保留完整的原目录与备份。按快照重新注册服务后，先启动 MySQL，再启动 API。如需从逻辑备份恢复，应在隔离库中先导入业务库 SQL，再导入触发器 SQL，核对数据后再处理正式环境。[MySQL 备份说明](https://dev.mysql.com/doc/refman/8.4/en/mysqldump.html)
